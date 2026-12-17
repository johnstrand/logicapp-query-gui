using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;

namespace LogicAppQueryGui.Services;

public enum AuthMode
{
    /// <summary>Azure CLI, then Azure PowerShell, then Visual Studio, then an interactive browser login.</summary>
    Auto,
    AzureCli,
    InteractiveBrowser
}

/// <summary>
/// Tries each credential in turn. Unlike <see cref="ChainedTokenCredential"/> it also falls through on
/// authentication failures (e.g. an Azure CLI session that needs re-login for a tenant), and remembers which
/// credential worked so subsequent token requests go straight to it.
/// </summary>
public sealed class FallbackTokenCredential(params TokenCredential[] credentials) : TokenCredential
{
    private volatile int _preferred = -1;

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        => GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        var errors = new List<Exception>();
        var preferred = _preferred;
        var order = preferred >= 0
            ? new[] { preferred }.Concat(Enumerable.Range(0, credentials.Length).Where(i => i != preferred))
            : Enumerable.Range(0, credentials.Length);

        foreach (var i in order)
        {
            try
            {
                var token = await credentials[i].GetTokenAsync(requestContext, cancellationToken);
                _preferred = i;
                return token;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                errors.Add(ex);
            }
        }

        throw new AuthenticationFailedException(
            "Could not sign in with any available method:" + Environment.NewLine +
            string.Join(Environment.NewLine, errors.Select(e => " - " + FirstLine(e.Message))),
            new AggregateException(errors));
    }

    private static string FirstLine(string message)
    {
        var idx = message.IndexOfAny(['\r', '\n']);
        return idx < 0 ? message : message[..idx];
    }
}

/// <summary>Persists the interactive browser account so the user is not prompted on every start or tenant switch.</summary>
public sealed class AuthenticationRecordStore(string filePath)
{
    private readonly object _lock = new();
    private AuthenticationRecord? _record;
    private bool _loaded;

    public static string DefaultPath => Path.Combine(AppSettings.DataDirectory, "auth-record.json");

    public AuthenticationRecord? Record
    {
        get
        {
            lock (_lock)
            {
                if (!_loaded)
                {
                    _loaded = true;
                    try
                    {
                        if (File.Exists(filePath))
                        {
                            using var stream = File.OpenRead(filePath);
                            _record = AuthenticationRecord.Deserialize(stream);
                        }
                    }
                    catch
                    {
                        _record = null;
                    }
                }
                return _record;
            }
        }
    }

    public void Save(AuthenticationRecord record)
    {
        lock (_lock)
        {
            _record = record;
            _loaded = true;
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            using var stream = File.Create(filePath);
            record.Serialize(stream);
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _record = null;
            _loaded = true;
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }
}

/// <summary>Interactive browser login that reuses the persisted account (silent when the token cache allows it).</summary>
public sealed class InteractiveUserCredential(string? tenantId, AuthenticationRecordStore store) : TokenCredential
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private InteractiveBrowserCredential? _inner;
    private AuthenticationRecord? _innerRecord;

    public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken)
        => GetTokenAsync(requestContext, cancellationToken).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var record = store.Record;
            if (_inner is null || !ReferenceEquals(record, _innerRecord))
            {
                _inner = new InteractiveBrowserCredential(new InteractiveBrowserCredentialOptions
                {
                    TenantId = tenantId,
                    AuthenticationRecord = record,
                    TokenCachePersistenceOptions = new TokenCachePersistenceOptions { Name = "LogicAppQueryGui" },
                    LoginHint = record?.Username
                });
                _innerRecord = record;
            }

            if (record is null)
            {
                var newRecord = await _inner.AuthenticateAsync(requestContext, cancellationToken);
                store.Save(newRecord);
                _innerRecord = newRecord;
            }

            return await _inner.GetTokenAsync(requestContext, cancellationToken);
        }
        finally
        {
            _lock.Release();
        }
    }
}

/// <summary>Holds the signed-in user's credentials and an <see cref="ArmClient"/> per tenant.</summary>
public sealed class AzureSession : IDisposable
{
    public const string ArmScope = "https://management.azure.com/.default";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private readonly ConcurrentDictionary<string, TokenCredential> _credentials = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ArmClient> _clients = new(StringComparer.OrdinalIgnoreCase);
    private readonly AuthenticationRecordStore _recordStore;

    public AzureSession(AuthMode mode, AuthenticationRecordStore recordStore)
    {
        Mode = mode;
        _recordStore = recordStore;
    }

    public AuthMode Mode { get; }

    public TokenCredential GetCredential(string? tenantId) =>
        _credentials.GetOrAdd(tenantId ?? string.Empty, key => CreateCredential(string.IsNullOrEmpty(key) ? null : key));

    public ArmClient GetArmClient(string? tenantId) =>
        _clients.GetOrAdd(tenantId ?? string.Empty, key => new ArmClient(GetCredential(string.IsNullOrEmpty(key) ? null : key), _http));

    /// <summary>Acquires an ARM token for the user's home tenant and returns a friendly name for the signed-in identity.</summary>
    public async Task<string> SignInAsync(CancellationToken ct)
    {
        var token = await GetCredential(null).GetTokenAsync(new TokenRequestContext([ArmScope]), ct);
        return JwtClaims.GetDisplayName(token.Token) ?? "Signed in";
    }

    private TokenCredential CreateCredential(string? tenantId)
    {
        var cli = new AzureCliCredential(new AzureCliCredentialOptions { TenantId = tenantId });
        var browser = new InteractiveUserCredential(tenantId, _recordStore);

        return Mode switch
        {
            AuthMode.AzureCli => cli,
            AuthMode.InteractiveBrowser => browser,
            _ => new FallbackTokenCredential(
                cli,
                new AzurePowerShellCredential(new AzurePowerShellCredentialOptions { TenantId = tenantId }),
                new VisualStudioCredential(new VisualStudioCredentialOptions { TenantId = tenantId }),
                browser)
        };
    }

    public void Dispose() => _http.Dispose();
}

public static class JwtClaims
{
    public static string? GetDisplayName(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2)
                return null;

            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(payload)));

            foreach (var claim in new[] { "upn", "unique_name", "preferred_username", "email", "name", "appid" })
            {
                if (doc.RootElement.TryGetProperty(claim, out var value) &&
                    value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    return value.GetString();
                }
            }
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
        }

        return null;
    }
}
