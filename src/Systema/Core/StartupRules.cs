// ════════════════════════════════════════════════════════════════════════════
// StartupRules.cs  ·  What "Turn them all off" does with each startup app, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// "Speed up your startup" on Memory & startup turns off every startup app tagged High impact in
// one click. OneDrive, Dropbox, Google Drive and iCloud are tagged High too (they do slow the
// start), so the button used to stop them starting with Windows, and files quietly stopped
// syncing and backing up (audit #34). Now apps that keep your files synced or backed up are left
// on. They keep their High tag, and you can still turn any of them off yourself.
//
// The card's "N apps are slowing down your startup" count and names ask the same rules, so the
// card never lists an app the button won't touch. FIRST MATCH WINS, and the rule's name is the
// reason. Pure, so every rule is unit-tested (StartupRulesTests).
//
// RELATED FILES
//   Services/StartupService.cs        — the startup list and the impact tags
//   ViewModels/MemoryViewModel.cs     — the card and the button
// ════════════════════════════════════════════════════════════════════════════

using Systema.Models;

namespace Systema.Core;

/// <summary>What the rules know about one startup app.</summary>
internal readonly record struct StartupFacts(string Command, bool IsEnabled, StartupImpact Impact);

internal enum StartupTurnOffAction
{
    /// <summary>"Turn them all off" turns it off.</summary>
    TurnOff,
    /// <summary>Would be turned off for its impact, but it keeps files synced: left on, and the card says so.</summary>
    LeaveOn,
    /// <summary>Not the button's business (already off, or not a heavy app).</summary>
    Nothing,
}

internal readonly record struct StartupTurnOffDecision(StartupTurnOffAction Action, string Rule);

internal static class StartupRules
{
    /// <summary>
    /// Apps that keep files synced or backed up, matched in the startup command (lowercase). A
    /// stopped one doesn't say so: files just stop syncing until it's opened again.
    /// </summary>
    internal static readonly string[] SyncAndBackupApps =
    {
        "onedrive.exe",                                          // Microsoft OneDrive
        "dropbox",                                               // Dropbox
        "googledrivefs", "googledrivesync", "googledrive.exe",  // Google Drive (and the old Backup and Sync)
        "icloud",                                                // iCloud for Windows
        "megasync",                                              // MEGA
        @"\box\box.exe", "boxsync",                             // Box Drive, Box Sync
        "pcloud",                                                // pCloud
        "nextcloud", "owncloud", "seafile",                      // self-hosted sync
        "synologydrive", "synology drive", "cloud-drive-ui",     // Synology Drive Client
        "syncthing", "resilio", "tresorit", "insync",            // other sync apps
        "protondrive", "proton drive",                           // Proton Drive
        "backblaze", "bzbui", "carbonite", "idrivewindows",      // online backup
        "acronis", "veeam", "macrium",                           // backup tools
    };

    /// <summary>True when the startup command runs an app that keeps files synced or backed up.</summary>
    public static bool KeepsFilesInSync(string? command)
    {
        if (string.IsNullOrEmpty(command)) return false;
        string lower = command.ToLowerInvariant();
        return SyncAndBackupApps.Any(lower.Contains);
    }

    private sealed record Rule(string Name, Func<StartupFacts, bool> Applies, StartupTurnOffAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Already off                            → nothing
    ///   2. Keeps your files synced or backed up   → left on (heavy, but it's doing a job)
    ///   3. Slows your startup                     → turned off
    ///   4. Anything else                          → nothing
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Already off",                          f => !f.IsEnabled,                                                     StartupTurnOffAction.Nothing),
        new("Keeps your files synced or backed up", f => f.Impact == StartupImpact.High && KeepsFilesInSync(f.Command),   StartupTurnOffAction.LeaveOn),
        new("Slows your startup",                   f => f.Impact == StartupImpact.High,                                   StartupTurnOffAction.TurnOff),
        new("Anything else",                        _ => true,                                                             StartupTurnOffAction.Nothing),
    };

    /// <summary>The rule names, in order (pinned by StartupRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static StartupTurnOffDecision ForTurnAllOff(StartupFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(StartupTurnOffAction.Nothing, "");   // unreachable: the last rule always applies
    }

    /// <summary>The same, for an item on the startup list.</summary>
    public static StartupTurnOffDecision ForTurnAllOff(StartupItem item) =>
        ForTurnAllOff(new StartupFacts(item.Command, item.IsEnabled, item.Impact));
}
