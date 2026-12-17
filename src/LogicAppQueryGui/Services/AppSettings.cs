using System.Text.Json;

namespace LogicAppQueryGui.Services;

/// <summary>Remembers the user's last selections between sessions.</summary>
public sealed class AppSettings
{
    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LogicAppQueryGui");

    static string FilePath => Path.Combine(DataDirectory, "settings.json");

    public AuthMode AuthMode { get; set; } = AuthMode.Auto;
    public string? TenantId { get; set; }
    public string? SubscriptionId { get; set; }
    public string? AppName { get; set; }
    public string? WorkflowName { get; set; }
    public bool UseCache { get; set; } = true;
    public List<string> HiddenTenantIds { get; set; } = [];

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch
        {
            // Corrupt settings should never prevent the app from starting.
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // Best effort.
        }
    }
}
