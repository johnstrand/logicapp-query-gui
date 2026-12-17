using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace LogicAppQueryGui.Services;

public record CachedRun(string Status, DateTimeOffset StartTime, string Content);

/// <summary>
/// SQLite-backed cache of run content for runs in a terminal state.
/// Uses the same database, schema and encryption as the LogicAppQuery CLI so both tools share cached runs.
/// </summary>
public sealed class RunCache : IAsyncDisposable
{
    static readonly HashSet<string> TerminalStates =
        new(StringComparer.OrdinalIgnoreCase) { "Succeeded", "Failed", "Cancelled", "Skipped", "TimedOut", "Aborted" };

    readonly SqliteConnection _connection;
    readonly string _appName;
    readonly string _workflowName;
    readonly SemaphoreSlim _dbLock = new(1, 1);

    private RunCache(SqliteConnection connection, string appName, string workflowName)
    {
        _connection = connection;
        _appName = appName;
        _workflowName = workflowName;
    }

    public static bool IsTerminal(string status) => TerminalStates.Contains(status);

    public static string GetDefaultDataDirectory() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LogicAppQuery");

    public static async Task<RunCache> LoadAsync(string appName, string workflowName, string? directory = null, CancellationToken ct = default)
    {
        var dir = directory ?? GetDefaultDataDirectory();
        Directory.CreateDirectory(dir);

        var dbPath = Path.Combine(dir, "LogicAppQuery.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath, DefaultTimeout = 30 }.ToString();
        var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct);

        using (var command = connection.CreateCommand())
        {
            command.CommandText = @"
                CREATE TABLE IF NOT EXISTS Runs (
                    AppName TEXT,
                    WorkflowName TEXT,
                    RunName TEXT,
                    Status TEXT,
                    StartTime TEXT,
                    Content TEXT,
                    PRIMARY KEY (AppName, WorkflowName, RunName)
                );
            ";
            await command.ExecuteNonQueryAsync(ct);
        }

        return new RunCache(connection, appName, workflowName);
    }

    private void AddScopeParameters(SqliteCommand command)
    {
        command.Parameters.AddWithValue("$AppName", _appName);
        command.Parameters.AddWithValue("$WorkflowName", _workflowName);
    }

    public async Task<CachedRun?> TryGetAsync(string runName, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = @"
                SELECT Status, StartTime, Content
                FROM Runs
                WHERE AppName = $AppName AND WorkflowName = $WorkflowName AND RunName = $RunName;
            ";
            AddScopeParameters(command);
            command.Parameters.AddWithValue("$RunName", runName);

            using var reader = await command.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct) &&
                DateTimeOffset.TryParse(reader.GetString(1), out var startTime))
            {
                try
                {
                    return new CachedRun(reader.GetString(0), startTime, UnprotectContent(reader.GetString(2)));
                }
                catch (CryptographicException)
                {
                    return null; // Entry written by another user/machine; treat as a miss and refetch.
                }
            }

            return null;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task SetAsync(string runName, CachedRun run, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = @"
                INSERT OR REPLACE INTO Runs (AppName, WorkflowName, RunName, Status, StartTime, Content)
                VALUES ($AppName, $WorkflowName, $RunName, $Status, $StartTime, $Content);
            ";
            AddScopeParameters(command);
            command.Parameters.AddWithValue("$RunName", runName);
            command.Parameters.AddWithValue("$Status", run.Status);
            command.Parameters.AddWithValue("$StartTime", run.StartTime.ToString("o"));
            command.Parameters.AddWithValue("$Content", ProtectContent(run.Content));
            await command.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM Runs WHERE AppName = $AppName AND WorkflowName = $WorkflowName;";
            AddScopeParameters(command);
            return Convert.ToInt32(await command.ExecuteScalarAsync(ct));
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<int> ClearAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct);
        try
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "DELETE FROM Runs WHERE AppName = $AppName AND WorkflowName = $WorkflowName;";
            AddScopeParameters(command);
            return await command.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    internal static string ProtectContent(string content)
    {
        if (string.IsNullOrEmpty(content)) return content;
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(content), null, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(protectedBytes);
    }

    internal static string UnprotectContent(string content)
    {
        if (string.IsNullOrEmpty(content)) return content;
        try
        {
            var plainBytes = ProtectedData.Unprotect(Convert.FromBase64String(content), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Failed to unprotect content due to invalid format.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
        _dbLock.Dispose();
    }
}
