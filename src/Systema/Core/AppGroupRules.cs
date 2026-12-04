// ════════════════════════════════════════════════════════════════════════════
// AppGroupRules.cs  ·  Where one app ends and another begins, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// The Systema Engine naps an app as a unit: every process it runs, or none of them (0.7.397).
// To find an app's processes it climbs from the process a nap rule picked up to the app's top
// process (TaskSleepService.ResolveAppRootPid), then takes everything under it. The climb has to
// stop where a different app begins: a browser you open from a link in Discord runs as Discord's
// child, and climbing into Discord from the browser would nap Discord along with it.
//
//   SameAppRules — is this parent still the same app as its child? FIRST MATCH WINS:
//     1. The same program            firefox under firefox, a renderer under its app
//     2. The same app family         steamwebhelper under steam (TaskSleepService's family names)
//     3. Installed in the same place crashhelper beside firefox, a helper in its app's subfolder
//     4. A different app             → the climb stops here
//
// Pure: the engine looks the names, family and paths up and passes them in; the paths are only
// read when the first two rules didn't decide.
//
// RELATED FILES
//   Services/TaskSleepService.cs          — ResolveAppRootPid climbs with these rules
//   Services/TaskSleepService.NapTriggers.cs — every nap rule naps the whole app it finds
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>What the rules know about a process and its parent.</summary>
internal sealed record SameAppFacts(
    string ChildName,
    string ParentName,
    /// <summary>The engine's app-family names put them together (steamwebhelper and steam).</summary>
    bool SameFamily,
    /// <summary>Executable paths, read only when the names didn't decide. Null when unreadable.</summary>
    Lazy<string?> ChildPath,
    Lazy<string?> ParentPath);

internal readonly record struct SameAppDecision(bool SameApp, string Rule);

internal static class SameAppRules
{
    private sealed record Rule(string Name, Func<SameAppFacts, bool> Applies, bool SameApp);

    private static readonly Rule[] Rules =
    {
        new("The same program",            f => f.ChildName.Equals(f.ParentName, StringComparison.OrdinalIgnoreCase), true),
        new("The same app family",         f => f.SameFamily,                                                         true),
        new("Installed in the same place", f => SameInstall(f.ChildPath.Value, f.ParentPath.Value),                  true),
        new("A different app",             _ => true,                                                                 false),
    };

    /// <summary>The rule names, in order (pinned by AppGroupRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static SameAppDecision Decide(SameAppFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.SameApp, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }

    /// <summary>
    /// True when the child's executable sits in its parent's folder or a folder below it, and that
    /// folder belongs to one app rather than being somewhere many apps share (a drive's root,
    /// Program Files, Windows, AppData, your user folder, Desktop or Downloads).
    /// </summary>
    internal static bool SameInstall(string? childPath, string? parentPath)
    {
        string? childDir  = FolderOf(childPath);
        string? parentDir = FolderOf(parentPath);
        if (childDir == null || parentDir == null) return false;
        if (!childDir.StartsWith(parentDir, StringComparison.OrdinalIgnoreCase)) return false;
        if (childDir.Length != parentDir.Length && childDir[parentDir.Length] != '\\') return false;   // "Foo" isn't "Foobar"
        return !IsSharedFolder(parentDir);
    }

    private static string? FolderOf(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try { return Path.GetDirectoryName(path)?.TrimEnd('\\'); }
        catch { return null; }
    }

    private static readonly HashSet<string> SharedFolders = BuildSharedFolders();

    private static HashSet<string> BuildSharedFolders()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? p) { if (!string.IsNullOrEmpty(p)) set.Add(p.TrimEnd('\\')); }
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (local.Length > 0) Add(Path.Combine(local, "Programs"));
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (profile.Length > 0) Add(Path.Combine(profile, "Downloads"));
        return set;
    }

    /// <summary>A drive's root, or a folder many apps install into or run from.</summary>
    private static bool IsSharedFolder(string dir) =>
        dir.Length <= 3 || SharedFolders.Contains(dir);   // "C:" or "C:\" is a drive root
}
