// ════════════════════════════════════════════════════════════════════════════
// WindowsVersion.cs  ·  "Windows 11 Pro 25H2 (Build 26300)", the same in every report
// ════════════════════════════════════════════════════════════════════════════
//
// Windows 11 still stores "Windows 10" as its ProductName in the registry, so anything that read
// it said "Windows 10" on Windows 11. The diagnostic report already named it from the build
// number; the crash window and CrashGuard's previous-session report read ProductName as it is
// and got it wrong. All three use this one now, so they always agree.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal static class WindowsVersion
{
    /// <summary>The first Windows 11 build.</summary>
    internal const int FirstWindows11Build = 22000;

    /// <summary>This PC's Windows, the way Settings > About names it, e.g. "Windows 11 Pro 25H2 (Build 26300)".</summary>
    public static string Describe()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key != null)
                return Describe(key.GetValue("ProductName")        as string,
                                key.GetValue("DisplayVersion")     as string,
                                key.GetValue("CurrentBuildNumber") as string);
        }
        catch { /* the runtime's own string below */ }
        return Environment.OSVersion.VersionString;
    }

    /// <summary>
    /// Windows' own name for itself, corrected: from build 22000 on, the "Windows 10" that Windows 11
    /// keeps in ProductName is "Windows 11". Editions and Server names are left as they are.
    /// </summary>
    internal static string Describe(string? productName, string? displayVersion, string? build)
    {
        bool eleven = int.TryParse(build?.Trim(), out int number) && number >= FirstWindows11Build;

        string name = string.IsNullOrWhiteSpace(productName) ? (eleven ? "Windows 11" : "Windows") : productName.Trim();
        if (eleven && name.StartsWith("Windows 10", StringComparison.OrdinalIgnoreCase))
            name = "Windows 11" + name["Windows 10".Length..];

        var parts = new List<string> { name };
        if (!string.IsNullOrWhiteSpace(displayVersion)) parts.Add(displayVersion.Trim());
        if (!string.IsNullOrWhiteSpace(build))          parts.Add($"(Build {build.Trim()})");
        return string.Join(" ", parts);
    }
}
