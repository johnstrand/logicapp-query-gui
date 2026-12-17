using System.Reflection;

namespace LogicAppQueryGui.Services;

/// <summary>Formats the application version for display in the main window title.</summary>
public static class AppVersion
{
    public static string WindowTitle => FormatWindowTitle(
        typeof(AppVersion).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        typeof(AppVersion).Assembly.GetName().Version);

    public static string FormatWindowTitle(string? informationalVersion, Version? assemblyVersion)
    {
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            var plusIndex = informationalVersion.IndexOf('+');
            var clean = (plusIndex >= 0 ? informationalVersion[..plusIndex] : informationalVersion).Trim();
            if (!string.IsNullOrEmpty(clean))
                return $"Logic App Query v{clean}";
        }

        if (assemblyVersion is not null)
            return $"Logic App Query v{assemblyVersion.Major}.{assemblyVersion.Minor}.{Math.Max(0, assemblyVersion.Build)}";

        return "Logic App Query";
    }
}
