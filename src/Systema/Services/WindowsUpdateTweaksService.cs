// ════════════════════════════════════════════════════════════════════════════
// WindowsUpdateTweaksService.cs  ·  "Block preview updates", safely and undoably
// ════════════════════════════════════════════════════════════════════════════
//
// Stops Windows receiving preview updates (the optional monthly previews and early feature
// rollouts) and Windows Insider builds, using only what Windows itself defines for it
// (C:\Windows\PolicyDefinitions\WindowsUpdate.admx, Microsoft's Policy CSP):
//
//   SetAllowOptionalContent        = 0   "Enable optional updates": Disabled.
//                                          CSP value 0: "Don't receive optional updates."
//   ManagePreviewBuildsPolicyValue = 1   "Manage preview builds": Disabled (what the Group Policy
//                                          editor writes). "Windows Update will not offer you any
//                                          pre-release updates." Not on a PC in the Insider
//                                          Program: that would strand it (Core/PreviewBlockRules.cs).
//   IsContinuousInnovationOptedIn  = 0   "Get the latest updates as soon as they're available" off.
//
// It has broken Windows before. An older version wrote Windows Update for Business deferral and
// pause policies (DeferQualityUpdates...), and Windows Update failed with 0x80004002. Those are
// never written. The block before 0.7.393 wrote a bare AllowOptionalContent = 0 (only the
// policy's drop-down, which Windows doesn't define without its switch, so it never stopped the
// monthly previews), BranchReadinessLevel = 16 (the deferral family) and ManagePreviewBuilds = 1.
// Those three go when they're found together (Systema's own); any one alone may be an
// organization's and is left alone. So are any deferral or pause policies: they're not Systema's.
//
// SAFELY: nothing is written until a restore point from before the change exists. Systema makes
// one (or uses the one Windows made in the last 24 hours) and keeps note of it
// (SettingsService.PreviewBlockRestorePoint); the card names it. Systema never deletes restore points.
// UNDOABLY: each value's original is recorded the first time it's written
// (SystemStabilityService.RecordOriginalIn, PolicyDefaults) and turning it off puts exactly that
// back; a value someone changed since is left alone.
//
// While it's on, Windows Update says some settings are managed by your organization: any Windows
// Update policy makes it say that. The card says so.
//
// RELATED FILES
//   Core/PreviewBlockRules.cs   — restore point first, Insider PCs, the old block's leftovers
//   ToolsViewModel.cs           — the "Block preview updates" card (and its repair)
//   DashboardViewModel.cs       — Auto Pilot's "Preview updates" item
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.Globalization;
using Microsoft.Win32;
using Systema.Core;
using static Systema.Services.SystemStabilityService;

namespace Systema.Services;

public class WindowsUpdateTweaksService
{
    private static readonly LoggerService Log = LoggerService.Instance;

    private const string WuPolicyKey     = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
    private const string WuUxSettingsKey = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";

    internal const string RestorePointDescription = "Systema: before blocking preview updates";

    // ── What the block writes: each recorded first, put back exactly ─────────

    internal static readonly TweakValue OptionalUpdatesOff =
        new(Hive.LocalMachine, WuPolicyKey, "SetAllowOptionalContent", 0, RegistryValueKind.DWord, WindowsDefault: null);

    internal static readonly TweakValue PreviewBuildsOff =
        new(Hive.LocalMachine, WuPolicyKey, "ManagePreviewBuildsPolicyValue", 1, RegistryValueKind.DWord, WindowsDefault: null)
        {
            PreviousValues = new object[] { 0 },   // the old block wrote 0 ("Disable Preview builds")
        };

    internal static readonly TweakValue LatestUpdatesOff =
        new(Hive.LocalMachine, WuUxSettingsKey, "IsContinuousInnovationOptedIn", 0, RegistryValueKind.DWord, WindowsDefault: null);

    internal static readonly TweakValue[] AllValues = { OptionalUpdatesOff, PreviewBuildsOff, LatestUpdatesOff };

    /// <summary>What the old block wrote alongside, and only it wrote together.</summary>
    internal static readonly (string Name, int Value)[] OldBlockValues =
    {
        ("ManagePreviewBuilds", 1), ("BranchReadinessLevel", 16), ("AllowOptionalContent", 0),
    };

    /// <summary>Why the last try didn't block (no restore point), for Home's line; null otherwise.</summary>
    public static string? WhyNotBlocked { get; private set; }

    private readonly RestorePointService _restore = new();

    // ── Reading ──────────────────────────────────────────────────────────────

    /// <summary>
    /// True when the block is in effect: optional updates off, "Get the latest updates" off, and
    /// preview builds off (unless this PC is in the Insider Program, where they're left to it).
    /// </summary>
    public bool IsPreviewUpdatesBlocked()
    {
        try
        {
            bool builds = PreviewBlockRules.DecidePreviewBuilds(new PreviewBuildsFacts(IsInsiderEnrolled())).Block;
            return Holds(OptionalUpdatesOff) && Holds(LatestUpdatesOff) && (!builds || Holds(PreviewBuildsOff));
        }
        catch (Exception ex)
        {
            Log.Warn("WUTweaks", "Could not read preview block state", ex);
            return false;
        }
    }

    private static bool Holds(TweakValue v) => SameValue(ReadLive(v), v.Value);

    /// <summary>
    /// True when this PC is in the Windows Insider Program, or Windows won't say (then preview
    /// builds are left alone, the safe direction). Read on the dev PC: not enrolled shows
    /// UI\Selection UIBranch "Not configured" and no Applicability BranchName.
    /// </summary>
    internal static bool IsInsiderEnrolled()
    {
        try
        {
            using (var a = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsSelfHost\Applicability"))
            {
                if (a?.GetValue("BranchName") is string branch && branch.Trim().Length > 0) return true;
                if (a?.GetValue("EnablePreviewBuilds") is int enabled && enabled != 0) return true;
            }
            using var s = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\WindowsSelfHost\UI\Selection");
            return s?.GetValue("UIBranch") is string ui && ui.Trim().Length > 0
                && !ui.Trim().Equals("Not configured", StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    private static bool OldBlockThere()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(WuPolicyKey);
            return key != null && OldBlockValues.All(o => key.GetValue(o.Name) is int v && v == o.Value);
        }
        catch { return false; }
    }

    private static bool SavedChoice()
    {
        try { return new SettingsService().BlockPreviewUpdatesEnabled; }
        catch { return false; }
    }

    // ── The restore point Systema keeps ──────────────────────────────────────

    /// <summary>The restore point kept from before the block, or null.</summary>
    internal static RestorePointStamp? KeptRestorePoint() => ParseKept(SafeRead(() => new SettingsService().PreviewBlockRestorePoint));

    /// <summary>"sequence|creation time (ISO)", as SettingsService.PreviewBlockRestorePoint holds it. Pure.</summary>
    internal static RestorePointStamp? ParseKept(string? saved)
    {
        var parts = (saved ?? "").Split('|');
        return parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int seq)
            && DateTime.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            ? new RestorePointStamp(seq, at) : null;
    }

    internal static string FormatKept(RestorePointStamp p) =>
        $"{p.Sequence}|{p.CreatedAt.ToString("o", CultureInfo.InvariantCulture)}";

    /// <summary>The card's line naming the kept restore point, or "" when there isn't one.</summary>
    public static string KeptRestorePointText() =>
        KeptRestorePoint() is { } p
            ? $"Restore point kept from before this change: {p.CreatedAt:d} at {p.CreatedAt:t}. System Restore can take Windows back to it."
            : string.Empty;

    private static string SafeRead(Func<string> read)
    {
        try { return read(); }
        catch { return string.Empty; }
    }

    // ── Blocking ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Blocks preview updates (see the file header): a restore point first, then the documented
    /// values, each recorded before it's written, then Windows is asked to refresh. Read back.
    /// </summary>
    public async Task<TweakResult> BlockPreviewUpdatesAsync()
    {
        try
        {
            // 1. A restore point from before the change (Core/PreviewBlockRules.cs).
            var kept      = KeptRestorePoint();
            bool keptThere = kept is { } k && (await _restore.GetRestorePointsAsync()).Any(p => p.SequenceNumber == k.Sequence);
            RestorePointService.Made? made = keptThere ? null : await _restore.CreateForChangeAsync(RestorePointDescription);
            var point = PreviewBlockRules.DecideRestorePoint(new PreviewRestorePointFacts(keptThere, made?.Outcome));

            if (point.Action == PreviewRestorePointAction.DontBlock)
            {
                WhyNotBlocked = "Needs a restore point first: turn on System Protection for your system drive";
                Log.Warn("WUTweaks", $"Preview updates not blocked ({point.Rule}): {made?.Result.Message}");
                return TweakResult.Fail(
                    "Systema won't change Windows Update without a restore point to go back to, and Windows couldn't make one. " +
                    "Turn on System Protection for your system drive (the restore point manager has a button for it), then try again." +
                    (made?.Result.Message is { Length: > 0 } said ? $" Windows said: {said}" : ""));
            }
            if (point.Action != PreviewRestorePointAction.UseKept && made?.Point is { } newPoint)
                new SettingsService().PreviewBlockRestorePoint = FormatKept(newPoint);
            WhyNotBlocked = null;
            Log.Info("WUTweaks", $"Preview updates: restore point ready ({point.Rule})");

            // 2. The values, recorded first.
            return await Task.Run(WriteBlock);
        }
        catch (Exception ex)
        {
            Log.Error("WUTweaks", "Failed to apply preview update block", ex);
            return TweakResult.FromException(ex);
        }
    }

    private TweakResult WriteBlock()
    {
        bool oldBlock = OldBlockThere();
        var  builds   = PreviewBlockRules.DecidePreviewBuilds(new PreviewBuildsFacts(IsInsiderEnrolled()));

        // A value already at Systema's setting is the old block's own when it's still there, or the
        // block was already on (Core/FeatureOriginalsRules.cs): recorded as unknown, so turning it
        // off removes it, as every version did.
        var  known     = FeatureOriginals(PolicyOriginalsKey, AllValues, wasOn: SavedChoice() || oldBlock);
        bool upgrading = known.State == FeatureOriginalsState.OlderVersionSetIt;

        foreach (var v in builds.Block ? AllValues : new[] { OptionalUpdatesOff, LatestUpdatesOff })
        {
            RecordOriginalIn(PolicyOriginalsKey, v, upgrading);
            WriteValue(v, v.Value, v.Kind);
        }

        var old = PreviewBlockRules.DecideOldBlock(new OldPreviewBlockFacts(oldBlock));
        if (old.Remove) RemoveOldBlock();

        RunGpUpdateAndScan();

        bool held = IsPreviewUpdatesBlocked();
        Log.Info("WUTweaks", $"Preview block {(held ? "applied" : "NOT holding")}: optional updates off, latest-updates switch off, " +
                             $"preview builds {(builds.Block ? "off" : "left alone")} ({builds.Rule}); old block: {old.Rule}");
        if (!held)
            return TweakResult.Fail("Windows didn't keep the preview update block. Something else may be managing Windows Update on this PC.");
        return TweakResult.Ok(builds.Block
            ? "Preview updates and Windows Insider builds are blocked. Security, quality and feature updates still install as normal."
            : "Preview updates are blocked. This PC is in the Windows Insider Program, so its preview builds are left as you chose.");
    }

    private static void RemoveOldBlock()
    {
        using var key = Registry.LocalMachine.OpenSubKey(WuPolicyKey, writable: true);
        if (key == null) return;
        foreach (var (name, _) in OldBlockValues) key.DeleteValue(name, throwOnMissingValue: false);
        Log.Info("WUTweaks", "Removed the old block's BranchReadinessLevel, ManagePreviewBuilds and AllowOptionalContent");
    }

    // ── Putting it back ──────────────────────────────────────────────────────

    /// <summary>
    /// Turns the block off: each value goes back to what it was before Systema (or is removed if it
    /// wasn't there); a value changed since is left alone; the old block's leftovers go. Nothing
    /// that isn't Systema's is touched. The restore point stays, and so does Systema's note of it.
    /// </summary>
    public async Task<TweakResult> AllowPreviewUpdatesAsync()
    {
        return await Task.Run(() =>
        {
            try
            {
                bool oldBlock = OldBlockThere();
                var  known    = FeatureOriginals(PolicyOriginalsKey, AllValues, wasOn: SavedChoice() || oldBlock);
                if (known.State == FeatureOriginalsState.NeverChanged)
                {
                    // Uninstall runs this for everyone: where Systema never blocked, nothing is touched.
                    Log.Info("WUTweaks", $"Preview updates: nothing of Systema's to put back ({known.Rule})");
                    return TweakResult.Ok("Windows Update is as it was: Systema hadn't changed it.");
                }

                var outcomes = AllValues.Select(v => RestoreValueIn(PolicyOriginalsKey, v)).ToList();
                var old = PreviewBlockRules.DecideOldBlock(new OldPreviewBlockFacts(oldBlock));
                if (old.Remove) RemoveOldBlock();
                DeletePolicyKeyIfEmpty();
                RunGpUpdateAndScan();

                Log.Info("WUTweaks", "Preview block removed: " +
                    string.Join(", ", outcomes.GroupBy(o => o).Select(g => $"{g.Count()} {Describe(g.Key)}")) + $"; old block: {old.Rule}");
                return TweakResult.Ok(
                    "Preview updates are back to how they were before Systema blocked them. The restore point from before is still there if you need it.");
            }
            catch (Exception ex)
            {
                Log.Error("WUTweaks", "Failed to remove preview update block", ex);
                return TweakResult.FromException(ex);
            }
        });
    }

    /// <summary>An empty Windows Update policy key still reads as "managed" on some Windows builds.</summary>
    private static void DeletePolicyKeyIfEmpty()
    {
        try
        {
            bool empty;
            using (var key = Registry.LocalMachine.OpenSubKey(WuPolicyKey))
            {
                if (key == null) return;
                empty = key.ValueCount == 0 && key.SubKeyCount == 0;
            }
            if (empty) Registry.LocalMachine.DeleteSubKey(WuPolicyKey, throwOnMissingSubKey: false);
        }
        catch (Exception ex) { Log.Warn("WUTweaks", $"Removing the empty Windows Update policy key failed: {ex.Message}"); }
    }

    /// <summary>
    /// Fires <c>gpupdate /force</c> and <c>UsoClient.exe StartScan</c> as fire-and-forget
    /// background processes so the Windows Update UI reflects the policy change promptly —
    /// without this the preview update offer can linger for hours until the next WU scan.
    ///
    /// Both operations are best-effort (exceptions swallowed). Neither blocks the caller:
    /// the registry writes take effect immediately; the GP refresh and WU scan just
    /// accelerate how quickly the WU UI stops showing the blocked update offer.
    /// </summary>
    private static void RunGpUpdateAndScan()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName        = "gpupdate.exe",
                Arguments       = "/force",
                UseShellExecute = false,
                CreateNoWindow  = true,
            });
        }
        catch { /* best-effort */ }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName        = "UsoClient.exe",
                Arguments       = "StartScan",
                UseShellExecute = false,
                CreateNoWindow  = true,
            });
        }
        catch { /* best-effort — UsoClient is present on all Win10/11 builds */ }
    }
}
