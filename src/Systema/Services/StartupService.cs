// ════════════════════════════════════════════════════════════════════════════
// StartupService.cs  ·  Enumerates and toggles registry + Task Scheduler startup items
// ════════════════════════════════════════════════════════════════════════════
//
// Collects startup entries from the HKCU/HKLM Run registry keys as well as Task
// Scheduler tasks marked to run at logon. Exposes Enable/Disable per entry. Used
// both by MemoryViewModel (display) and HealthScoreService (startup count sub-score).
//
// ON / OFF IS WINDOWS' OWN SWITCH
//   A Run entry is turned off the way Task Manager and Settings > Apps > Startup do
//   it: a StartupApproved value next to it, and the entry itself stays where the
//   app put it. Versions before 0.7.374 moved the entry into a private
//   "Run-Disabled" key instead, which nothing ever read back, so a turned-off app
//   vanished from the list after a restart and could only be recovered in regedit;
//   and Task Manager's own off switch was ignored. Those old entries are moved back
//   (still off) the first time the list is read, and again at uninstall.
//   RunOnce entries are not listed: they are one-time installer steps, Windows has
//   no on/off switch for them, and Task Manager doesn't show them either.
//
// THE SAME PLACES TASK MANAGER LISTS (0.7.378, audit #34)
//   The Run keys (yours, and the machine's in both its 64-bit and 32-bit views) and
//   the Startup folders (yours, and everyone's). Each has its own StartupApproved
//   record: Run, Run32 for the 32-bit key, and StartupFolder (named after the file)
//   for a Startup-folder shortcut. The 32-bit key and the folders used to be missing
//   from the list, so apps started from there couldn't be seen or turned off.
//
// IMPACT CLASSIFICATION
//   Each item is classified Low / Medium / High based on substring patterns
//   in its Command string. Unknown means we don't recognise the executable.
//   This is a best-effort hint — not a precise measurement.
//
// RELATED FILES
//   Models/StartupItem.cs   — startup entry data shape
//   MemoryViewModel.cs      — displays startup list with enable/disable commands
//   HealthScoreService.cs   — counts enabled startup items for the Startup sub-score
// ════════════════════════════════════════════════════════════════════════════

using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Systema.Core;
using Systema.Models;
using Microsoft.Win32.TaskScheduler;

namespace Systema.Services;

public class StartupService
{
    private static readonly LoggerService Log = LoggerService.Instance;

    internal const string RunPath            = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    internal const string ApprovedRunPath    = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    internal const string LegacyDisabledPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run-Disabled";

    /// <summary>The machine's 32-bit Run key as Windows shows it (RunPath in the 32-bit view).</summary>
    internal const string Run32Path          = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    /// <summary>Windows' on/off records for the 32-bit Run key's entries.</summary>
    internal const string ApprovedRun32Path  = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    /// <summary>Windows' on/off records for Startup-folder files, one value per file name.</summary>
    internal const string ApprovedFolderPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    // ── Windows' startup on/off record (StartupApproved) ──────────────────────
    // One REG_BINARY value per Run entry, with the same name, 12 bytes: byte 0 even (02, 06) means
    // on, odd (03, 07) means off, and bytes 4-11 hold when it was turned off (a FILETIME). No value
    // means on. This is exactly what Task Manager writes.

    /// <summary>True when a StartupApproved value (or the lack of one) means the entry runs.</summary>
    internal static bool IsApprovedEnabled(byte[]? data) => data == null || data.Length == 0 || (data[0] & 1) == 0;

    /// <summary>The StartupApproved value Task Manager writes for on / off.</summary>
    internal static byte[] ApprovedValue(bool enabled, DateTime nowUtc)
    {
        var data = new byte[12];
        data[0] = enabled ? (byte)0x02 : (byte)0x03;
        if (!enabled) BitConverter.GetBytes(nowUtc.ToFileTimeUtc()).CopyTo(data, 4);
        return data;
    }

    private static int _legacyMigrated;

    /// <summary>
    /// Moves entries that versions before 0.7.374 hid in "Run-Disabled" back into Run, turned off
    /// the Windows way, so they show up again (in Systema, Task Manager and Settings) and can be
    /// turned back on. An entry the app has since re-added to Run itself is left as it is.
    /// Writes the new copy before deleting the old one, so nothing is lost if it's interrupted.
    /// Safe to call more than once; runs at most once per process unless <paramref name="force"/>.
    /// </summary>
    public static void MigrateLegacyDisabledEntries(bool force = false)
    {
        if (!force && Interlocked.Exchange(ref _legacyMigrated, 1) == 1) return;

        foreach (var (hive, hiveName) in new[] { (Registry.CurrentUser, "HKCU"), (Registry.LocalMachine, "HKLM") })
        {
            try
            {
                bool empty;
                using (var legacy = hive.OpenSubKey(LegacyDisabledPath, writable: true))
                {
                    if (legacy == null) continue;
                    using var run      = hive.CreateSubKey(RunPath, writable: true);
                    using var approved = hive.CreateSubKey(ApprovedRunPath, writable: true);

                    foreach (var name in legacy.GetValueNames())
                    {
                        object? data = legacy.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                        if (data != null && run.GetValue(name) == null)
                        {
                            run.SetValue(name, data, legacy.GetValueKind(name));
                            approved.SetValue(name, ApprovedValue(false, DateTime.UtcNow), RegistryValueKind.Binary);
                            Log.Info("StartupService", $"'{name}' ({hiveName}) is back in the startup list, still turned off");
                        }
                        else if (data != null)
                        {
                            Log.Info("StartupService", $"'{name}' ({hiveName}) was re-added by the app itself; left as it is");
                        }
                        legacy.DeleteValue(name, throwOnMissingValue: false);
                    }
                    empty = legacy.ValueCount == 0 && legacy.SubKeyCount == 0;
                }
                if (empty) hive.DeleteSubKey(LegacyDisabledPath, throwOnMissingSubKey: false);
            }
            catch (Exception ex)
            {
                Log.Warn("StartupService", $"Moving old turned-off startup entries back ({hiveName}) failed: {ex.Message}");
            }
        }
    }

    // ── Impact classification tables ──────────────────────────────────────────
    // Checked in order: first match wins.

    /// <summary>Executables / paths that cause a noticeable delay on boot.</summary>
    private static readonly string[] _highImpact =
    {
        "steam", "epicgameslauncher", "eadesktop", "eaapp", "origin.exe",
        "battlenet", "battle.net", "gog galaxy", "ubisoft connect", "riotclient",
        "discord", "spotify", "zoom", "msteams", "teams.exe",
        "googledrivefs", "googledrive.exe", "dropbox",
        "icloudservices", "icloud.exe",
        "adobeupdatedaemon", "creativecloud", "acrord32",
        "onedrive.exe",   // OneDrive can be heavy on older machines
    };

    /// <summary>Executables with a moderate boot cost.</summary>
    private static readonly string[] _mediumImpact =
    {
        "nvdisplay", "nvbackend", "shadowplay", "nvshare", "geforce",
        "amdnotification", "radeon", "ccc.exe",
        "realtekHD", "rtkhd", "rkastray",
        "lghub", "logitech",
        "razercentralservice", "razer synapse", "rzsd.exe",
        "virtualbox", "vmware",
        "megasync", "boxsync", "onedriveupdater",
        "1password", "bitwarden", "dashlane", "lastpass", "nordpass",
        "greenshot", "snagit",
        "malwarebytes", "mbam",
    };

    /// <summary>Executables with a small / negligible boot cost.</summary>
    private static readonly string[] _lowImpact =
    {
        "securityhealthsystray", "windowsdefender", "sgrmbroker",
        "inteldriverassist", "inteldcu",
        "igfxtray", "igfxsrvc",
        "nvtray", "amdtray",
        "mousocoreworker",
        "sniptool", "snippingtool",
        "dellsupportassistremediationservice",
        "hpsusd", "lenovo",
    };

    // ── Public API ────────────────────────────────────────────────────────────

    public List<StartupItem> GetStartupItems()
    {
        MigrateLegacyDisabledEntries();   // once per process: brings back entries older versions hid

        var items = new List<StartupItem>();
        items.AddRange(GetRegistryStartupItems(RegistryHive.CurrentUser,  RegistryView.Default));
        items.AddRange(GetRegistryStartupItems(RegistryHive.LocalMachine, RegistryView.Default));
        items.AddRange(GetRegistryStartupItems(RegistryHive.LocalMachine, RegistryView.Registry32));
        items.AddRange(GetStartupFolderItems(Environment.SpecialFolder.Startup,       Registry.CurrentUser));
        items.AddRange(GetStartupFolderItems(Environment.SpecialFolder.CommonStartup, Registry.LocalMachine));
        items.AddRange(GetTaskSchedulerStartupItems());
        return items;
    }

    // ── Private helpers ───────────────────────────────────────────────────────

    // Paths that indicate a built-in Windows OS component rather than a user app.
    // Entries whose command expands to one of these directories are skipped when
    // reading the HKLM (machine-wide) Run key so the list stays user-relevant.
    private static readonly string[] _systemDirFragments =
    {
        @"\windows\system32\",
        @"\windows\syswow64\",
        @"\windows\systemapps\",
        @"\windowsapps\",
        @"\windows\immersivecontrolpanel\",
    };

    /// <summary>
    /// One Run key: yours, the machine's, or the machine's 32-bit one (<paramref name="view"/>
    /// Registry32). Windows keeps every key's on/off records in the native view: Run, or Run32
    /// for the 32-bit key. Your own key has no separate 32-bit copy, so it's read once.
    /// </summary>
    internal static IEnumerable<StartupItem> GetRegistryStartupItems(RegistryHive hiveId, RegistryView view)
    {
        bool isMachine = hiveId == RegistryHive.LocalMachine;
        bool is32      = view == RegistryView.Registry32;
        string hiveName = isMachine ? "HKLM" : "HKCU";

        using var runRoot = RegistryKey.OpenBaseKey(hiveId, view);
        using var key = runRoot.OpenSubKey(RunPath, false);
        if (key == null) yield break;
        using var hive = RegistryKey.OpenBaseKey(hiveId, RegistryView.Default);
        using var approved = hive.OpenSubKey(is32 ? ApprovedRun32Path : ApprovedRunPath, false);

        foreach (var name in key.GetValueNames())
        {
            var cmd = key.GetValue(name)?.ToString() ?? "";

            // For machine-wide entries, skip anything that lives inside
            // core Windows directories — those are OS components, not user apps.
            if (isMachine)
            {
                var lower = cmd.ToLowerInvariant();
                bool isSystem = false;
                foreach (var frag in _systemDirFragments)
                    if (lower.Contains(frag)) { isSystem = true; break; }
                if (isSystem) continue;
            }

            yield return new StartupItem
            {
                Name        = name,
                Command     = cmd,
                // Windows' own switch, so an app turned off in Task Manager reads as off here too.
                IsEnabled   = IsApprovedEnabled(approved?.GetValue(name) as byte[]),
                Source      = StartupItemSource.Registry,
                RegistryKey = $"{hiveName}\\{(is32 ? Run32Path : RunPath)}",
                Impact      = ClassifyImpact(cmd),
            };
        }
    }

    /// <summary>
    /// The files in one Startup folder: yours (<see cref="Environment.SpecialFolder.Startup"/>, records
    /// in HKCU) or everyone's (<see cref="Environment.SpecialFolder.CommonStartup"/>, records in
    /// HKLM). Windows' on/off record for each is a StartupApproved\StartupFolder value named after
    /// the file. Hidden system files (desktop.ini) aren't startup apps.
    /// </summary>
    internal static List<StartupItem> GetStartupFolderItems(Environment.SpecialFolder folder, RegistryKey hive)
    {
        var items = new List<StartupItem>();
        try
        {
            string dir = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return items;
            using var approved = hive.OpenSubKey(ApprovedFolderPath, false);

            foreach (var path in Directory.EnumerateFiles(dir))
            {
                try
                {
                    var info = new FileInfo(path);
                    if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                    string cmd = ShortcutCommand(path) ?? path;
                    items.Add(new StartupItem
                    {
                        Name        = Path.GetFileNameWithoutExtension(info.Name),
                        Command     = cmd,
                        IsEnabled   = IsApprovedEnabled(approved?.GetValue(info.Name) as byte[]),
                        Source      = StartupItemSource.StartupFolder,
                        RegistryKey = path,
                        Impact      = ClassifyImpact(cmd),
                    });
                }
                catch (Exception ex) { Log.Warn("StartupService", $"Reading startup file '{path}' failed: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Warn("StartupService", $"Reading the {folder} folder failed: {ex.Message}"); }
        return items;
    }

    /// <summary>True when <paramref name="path"/> is in everyone's Startup folder (records in HKLM).</summary>
    internal static bool IsInCommonStartup(string path)
    {
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
        return common.Length > 0 &&
               string.Equals(Path.GetDirectoryName(path)?.TrimEnd('\\'), common.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What a Startup-folder shortcut runs (target and arguments), for the impact tag and the
    /// tooltip. Null when the file isn't a shortcut or can't be read. Reads it through the
    /// WScript.Shell object, the same way SelfInstallService writes shortcuts.
    /// </summary>
    private static string? ShortcutCommand(string path)
    {
        if (!path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return null;
        object? shell = null, sc = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            shell = Activator.CreateInstance(shellType);
            if (shell == null) return null;
            sc = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { path });
            if (sc == null) return null;
            var t = sc.GetType();
            string target = t.InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null) as string ?? "";
            string args   = t.InvokeMember("Arguments",  BindingFlags.GetProperty, null, sc, null) as string ?? "";
            if (target.Length == 0) return null;
            return args.Length > 0 ? $"\"{target}\" {args}" : target;
        }
        catch { return null; }
        finally
        {
            if (sc    != null && Marshal.IsComObject(sc))    Marshal.ReleaseComObject(sc);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }

    private IEnumerable<StartupItem> GetTaskSchedulerStartupItems()
    {
        var items = new List<StartupItem>();
        try
        {
            using var ts = new TaskService();
            foreach (var task in ts.RootFolder.AllTasks)
            {
                try
                {
                    // Skip all built-in Windows / Microsoft system tasks — they are not
                    // user-managed startup programs and would flood the list.
                    if (task.Path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool hasLogonTrigger = false;
                    foreach (var trigger in task.Definition.Triggers)
                    {
                        if (trigger is LogonTrigger) { hasLogonTrigger = true; break; }
                    }
                    if (!hasLogonTrigger) continue;

                    var cmd = task.Definition.Actions.Count > 0
                        ? task.Definition.Actions[0].ToString() ?? ""
                        : "";

                    items.Add(new StartupItem
                    {
                        Name        = task.Name,
                        Command     = cmd,
                        IsEnabled   = task.Enabled,
                        Source      = StartupItemSource.TaskScheduler,
                        RegistryKey = task.Path,
                        Impact      = ClassifyImpact(cmd),
                    });
                }
                catch { }
            }
        }
        catch { }
        return items;
    }

    /// <summary>Classifies a startup command's boot impact from known exe name patterns.</summary>
    private static StartupImpact ClassifyImpact(string command)
    {
        if (string.IsNullOrWhiteSpace(command)) return StartupImpact.Unknown;
        var lower = command.ToLowerInvariant();

        foreach (var h in _highImpact)
            if (lower.Contains(h)) return StartupImpact.High;

        foreach (var m in _mediumImpact)
            if (lower.Contains(m)) return StartupImpact.Medium;

        foreach (var l in _lowImpact)
            if (lower.Contains(l)) return StartupImpact.Low;

        return StartupImpact.Unknown;
    }

    // ── Enable / Disable ──────────────────────────────────────────────────────

    public TweakResult SetStartupItemEnabled(StartupItem item, bool enabled)
    {
        try
        {
            if (item.Source == StartupItemSource.Registry)
            {
                // Registry items: Windows' own switch (StartupApproved), exactly as Task Manager
                // flips it. The Run entry itself stays where the app put it. The machine's 32-bit
                // key is read in the 32-bit view, and its records are Run32.
                var  hiveId = item.RegistryKey.StartsWith("HKCU") ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
                bool is32   = item.RegistryKey.Contains("WOW6432Node", StringComparison.OrdinalIgnoreCase);
                using (var runRoot = RegistryKey.OpenBaseKey(hiveId, is32 ? RegistryView.Registry32 : RegistryView.Default))
                using (var run = runRoot.OpenSubKey(RunPath, false))
                {
                    if (run?.GetValue(item.Name) == null)
                        return TweakResult.Fail($"{item.Name} is no longer in the startup list.");
                }

                using var hive     = RegistryKey.OpenBaseKey(hiveId, RegistryView.Default);
                using var approved = hive.CreateSubKey(is32 ? ApprovedRun32Path : ApprovedRunPath, writable: true);
                approved.SetValue(item.Name, ApprovedValue(enabled, DateTime.UtcNow), RegistryValueKind.Binary);
                if (IsApprovedEnabled(approved.GetValue(item.Name) as byte[]) != enabled)
                    return TweakResult.Fail($"Windows didn't keep the change for {item.Name}.");
            }
            else if (item.Source == StartupItemSource.StartupFolder)
            {
                // A Startup-folder file: Windows' switch is a StartupApproved\StartupFolder value
                // named after the file, in HKLM for everyone's folder and HKCU for yours. The file
                // itself stays where it is, as with Task Manager.
                if (!File.Exists(item.RegistryKey))
                    return TweakResult.Fail($"{item.Name} is no longer in the startup list.");
                string file = Path.GetFileName(item.RegistryKey);
                var hive = IsInCommonStartup(item.RegistryKey) ? Registry.LocalMachine : Registry.CurrentUser;
                using var approved = hive.CreateSubKey(ApprovedFolderPath, writable: true);
                approved.SetValue(file, ApprovedValue(enabled, DateTime.UtcNow), RegistryValueKind.Binary);
                if (IsApprovedEnabled(approved.GetValue(file) as byte[]) != enabled)
                    return TweakResult.Fail($"Windows didn't keep the change for {item.Name}.");
            }
            else
            {
                using var ts   = new TaskService();
                var task       = ts.GetTask(item.RegistryKey);
                if (task != null) task.Enabled = enabled;
            }

            return TweakResult.Ok($"{item.Name} {(enabled ? "enabled" : "disabled")}.");
        }
        catch (Exception ex)
        {
            return TweakResult.FromException(ex);
        }
    }
}
