// ════════════════════════════════════════════════════════════════════════════
// InstallPlaceRules.cs  ·  Is this Systema.exe an installed copy, or a fresh download?
// ════════════════════════════════════════════════════════════════════════════
//
// A copy that isn't installed asks "Install Systema on this PC?" when it starts, so someone who
// downloaded just the exe can install it. But only a copy in Program Files counted as installed,
// so a copy the installer had put somewhere else asked on every launch: "Install for me only"
// (your user folder) or a custom folder. Saying Yes made a second copy with its own shortcuts and
// uninstall entry (audit #44).
//
// Now a copy the installer put anywhere counts as installed. FIRST MATCH WINS, and the rule's
// name is the reason. Pure, so every rule is unit-tested (InstallPlaceRulesTests).
//
// RELATED FILES
//   Services/SelfInstallService.cs   — gathers the facts (the installer's record, the uninstaller)
//   App.xaml.cs                      — asks only when the rules say it's a fresh download
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct InstallPlaceFacts(
    /// <summary>The running Systema.exe.</summary>
    string? ExePath,
    /// <summary>C:\Program Files\Systema\Systema.exe.</summary>
    string ProgramFilesExe,
    /// <summary>Where the installer says it installed Systema (its uninstall record, for
    /// everyone and for you).</summary>
    IReadOnlyList<string> InstallerFolders,
    /// <summary>The installer's uninstaller (unins000.exe) is next to the running exe.</summary>
    bool UninstallerBeside);

internal enum InstallPlace { Installed, JustDownloaded }

internal readonly record struct InstallPlaceDecision(InstallPlace Place, string Rule);

internal static class InstallPlaceRules
{
    private sealed record Rule(string Name, Func<InstallPlaceFacts, bool> Applies, InstallPlace Place);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. The Program Files copy            → installed
    ///   2. Where the installer put it        → installed ("for me only", a custom folder)
    ///   3. Next to its uninstaller           → installed
    ///   4. A copy that was just downloaded   → offer to install it
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("The Program Files copy",          f => SamePath(f.ExePath, f.ProgramFilesExe),                     InstallPlace.Installed),
        new("Where the installer put it",      f => f.InstallerFolders.Any(d => SamePath(Folder(f.ExePath), d)), InstallPlace.Installed),
        new("Next to its uninstaller",         f => f.UninstallerBeside,                                         InstallPlace.Installed),
        new("A copy that was just downloaded", _ => true,                                                        InstallPlace.JustDownloaded),
    };

    /// <summary>The rule names, in order (pinned by InstallPlaceRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static InstallPlaceDecision Decide(InstallPlaceFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Place, rule.Name);
        return new(InstallPlace.JustDownloaded, "");   // unreachable: the last rule always applies
    }

    private static string? Folder(string? path)
    {
        try { return string.IsNullOrEmpty(path) ? null : System.IO.Path.GetDirectoryName(path); }
        catch { return null; }
    }

    /// <summary>The same file or folder, whatever the case or a trailing backslash.</summary>
    internal static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            return string.Equals(System.IO.Path.GetFullPath(a).TrimEnd('\\'),
                                 System.IO.Path.GetFullPath(b).TrimEnd('\\'),
                                 StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
