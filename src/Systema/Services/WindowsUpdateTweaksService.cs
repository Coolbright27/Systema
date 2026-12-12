// ════════════════════════════════════════════════════════════════════════════
// WindowsUpdateTweaksService.cs  ·  "Block preview updates", in layers, safely and undoably
// ════════════════════════════════════════════════════════════════════════════
//
// Stops Windows installing preview updates (the optional monthly previews and early feature
// rollouts, which Microsoft calls optional non-security preview releases) and Windows Insider
// builds. The user, 2026-12-04: "research how to block preview updates so theres layers to stop it
// cause preview updates can cause issues". No one setting does it on every PC: on the dev PC
// (Windows 11 Pro 26H2) "Enable optional updates" set to Disabled still let "Get the latest updates
// as soon as they're available" be turned on, Microsoft documents that switch as locked only in
// states that install previews automatically, and lists the policy for Pro and up only. So:
//
//   1. "Enable optional updates": Enabled, "Don't receive optional updates"
//        AllowOptionalContent = 0 with its switch, SetAllowOptionalContent = 1. Microsoft's value 0
//        (Policy CSP: "Don't receive optional updates"); Windows ships the label (WindowsUpdate.adml,
//        DonotReceiveOptionalContent) though the Group Policy editor doesn't list it. Disabled
//        (SetAllowOptionalContent = 0, 0.7.393 to 0.7.401) is Windows' own default on a PC nobody
//        manages, so it changed nothing there.
//   2. "Get the latest updates as soon as they're available" off (IsContinuousInnovationOptedIn = 0),
//        and KEPT off: Windows signals Systema when that value changes, and while the block is on it
//        goes straight back off (Core/PreviewBlockRules.cs, rules 4). Works on every edition.
//   3. Preview updates waiting in Windows Update are hidden, with the Windows Update Agent's own hide
//        flag (what the "Show or hide updates" troubleshooter sets), so they can't be installed by
//        hand either. Read from Windows Update's last results, an offline search: nothing downloaded,
//        nothing sent. Which ones: rules 5 (never a security, definition, Defender, driver or Insider
//        update). Each is noted before it's hidden (SettingsService.PreviewUpdatesHidden), and
//        turning the block off shows exactly those again; one hidden by anyone else stays hidden.
//   4. "Manage preview builds": Disabled (ManagePreviewBuildsPolicyValue = 1, what the Group Policy
//        editor writes). Not on a PC in the Insider Program: that would strand it (rules 2).
//
// A guard keeps it that way (StartGuard): layer 2 the moment the switch changes, and a few minutes
// after start, after blocking, then every few hours, a check that puts back a missing layer and
// repeats layer 3 (rules 6). Never during a game.
//
// It has broken Windows before. An older version wrote Windows Update for Business deferral and
// pause policies (DeferQualityUpdates...), and Windows Update failed with 0x80004002. Those are
// never written. The block before 0.7.393 wrote a bare AllowOptionalContent = 0 (only the
// policy's drop-down, without its switch), BranchReadinessLevel = 16 (the deferral family) and
// ManagePreviewBuilds = 1. Those three go when they're found together without the switch (Systema's
// own); any one alone may be an organization's and is left alone. So are any deferral or pause
// policies: they're not Systema's.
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
//   Core/PreviewBlockRules.cs   — restore point first, Insider PCs, the old block's leftovers, the
//                                 switch guard, which updates are hidden, the regular check
//   ToolsViewModel.cs           — the "Block preview updates" card (and its repair)
//   DashboardViewModel.cs       — Auto Pilot's "Preview updates" item
//   App.xaml.cs                 — starts the guard
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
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

    /// <summary>Layer 1, the choice: "Don't receive optional updates".</summary>
    internal static readonly TweakValue OptionalUpdatesNone =
        new(Hive.LocalMachine, WuPolicyKey, "AllowOptionalContent", 0, RegistryValueKind.DWord, WindowsDefault: null);

    /// <summary>Layer 1, the policy's switch: Enabled. 0.7.393 to 0.7.401 wrote 0 (Disabled).</summary>
    internal static readonly TweakValue OptionalUpdatesSwitch =
        new(Hive.LocalMachine, WuPolicyKey, "SetAllowOptionalContent", 1, RegistryValueKind.DWord, WindowsDefault: null)
        {
            PreviousValues = new object[] { 0 },   // 0.7.393 to 0.7.401 wrote "Disabled"
        };

    /// <summary>Layer 4: "Manage preview builds" Disabled.</summary>
    internal static readonly TweakValue PreviewBuildsOff =
        new(Hive.LocalMachine, WuPolicyKey, "ManagePreviewBuildsPolicyValue", 1, RegistryValueKind.DWord, WindowsDefault: null)
        {
            PreviousValues = new object[] { 0 },   // the old block wrote 0 ("Disable Preview builds")
        };

    /// <summary>Layer 2: "Get the latest updates as soon as they're available" off (the guard keeps it off).</summary>
    internal static readonly TweakValue LatestUpdatesOff =
        new(Hive.LocalMachine, WuUxSettingsKey, "IsContinuousInnovationOptedIn", 0, RegistryValueKind.DWord, WindowsDefault: null);

    /// <summary>The choice is written before its switch, so the switch never points at nothing.</summary>
    internal static readonly TweakValue[] AllValues = { OptionalUpdatesNone, OptionalUpdatesSwitch, PreviewBuildsOff, LatestUpdatesOff };

    /// <summary>What the old block wrote alongside, and only it wrote together.</summary>
    internal static readonly (string Name, int Value)[] OldBlockValues =
    {
        ("ManagePreviewBuilds", 1), ("BranchReadinessLevel", 16), ("AllowOptionalContent", 0),
    };

    /// <summary>Why the last try didn't block (no restore point), for Home's line; null otherwise.</summary>
    public static string? WhyNotBlocked { get; private set; }

    private readonly RestorePointService _restore = new();

    /// <summary>One change to Windows Update at a time: the card, Auto Pilot, the guard and uninstall.</summary>
    private static readonly SemaphoreSlim Gate = new(1, 1);

    /// <summary>
    /// Set once turning the block off succeeded, cleared once it's blocked again. The saved choice
    /// only follows a moment later (the card saves it after this returns), and in that moment the
    /// guard must not turn "Get the latest updates" back off as it's being put back.
    /// </summary>
    private static volatile bool _turnedOff;

    // ── Reading ──────────────────────────────────────────────────────────────

    /// <summary>
    /// True when the block is in effect: optional updates off with the policy's switch on, "Get the
    /// latest updates" off, and preview builds off (unless this PC is in the Insider Program, where
    /// they're left to it).
    /// </summary>
    public bool IsPreviewUpdatesBlocked()
    {
        try
        {
            bool builds = PreviewBlockRules.DecidePreviewBuilds(new PreviewBuildsFacts(IsInsiderEnrolled())).Block;
            return Holds(OptionalUpdatesNone) && Holds(OptionalUpdatesSwitch) && Holds(LatestUpdatesOff)
                && (!builds || Holds(PreviewBuildsOff));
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

    /// <summary>
    /// The old block's three values, all there, and the policy's switch not there: the old block
    /// never wrote the switch and every block since 0.7.393 does, so with the switch present
    /// AllowOptionalContent = 0 is today's block, not the old one.
    /// </summary>
    private static bool OldBlockThere()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(WuPolicyKey);
            return key != null
                && OldBlockValues.All(o => key.GetValue(o.Name) is int v && v == o.Value)
                && key.GetValue(OptionalUpdatesSwitch.Name) == null;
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
    /// Then the guard looks for preview updates to hide, now and again once Windows has rescanned.
    /// </summary>
    public async Task<TweakResult> BlockPreviewUpdatesAsync()
    {
        await Gate.WaitAsync();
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
            var result = await Task.Run(WriteBlock);
            if (result.Success)
            {
                _turnedOff = false;
                RequestPassSoon();   // layer 3: hide what's waiting now, and again after Windows rescans
            }
            return result;
        }
        catch (Exception ex)
        {
            Log.Error("WUTweaks", "Failed to apply preview update block", ex);
            return TweakResult.FromException(ex);
        }
        finally { Gate.Release(); }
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

        // The old block's leftovers go first: its AllowOptionalContent = 0 is written again just
        // below, with its switch, as today's block, and recorded as absent (it was Systema's).
        var old = PreviewBlockRules.DecideOldBlock(new OldPreviewBlockFacts(oldBlock));
        if (old.Remove) RemoveOldBlock();

        foreach (var v in builds.Block ? AllValues : AllValues.Where(v => !ReferenceEquals(v, PreviewBuildsOff)))
        {
            RecordOriginalIn(PolicyOriginalsKey, v, upgrading);
            WriteValue(v, v.Value, v.Kind);
        }

        RunGpUpdateAndScan();

        bool held = IsPreviewUpdatesBlocked();
        Log.Info("WUTweaks", $"Preview block {(held ? "applied" : "NOT holding")}: optional updates off (enabled, don't receive), " +
                             $"latest-updates switch off and kept off, preview builds {(builds.Block ? "off" : "left alone")} ({builds.Rule}); old block: {old.Rule}");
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
    /// Turns the block off: the updates Systema hid are shown again (only those), each value goes
    /// back to what it was before Systema (or is removed if it wasn't there); a value changed since
    /// is left alone; the old block's leftovers go. Nothing that isn't Systema's is touched. The
    /// restore point stays, and so does Systema's note of it.
    /// </summary>
    public async Task<TweakResult> AllowPreviewUpdatesAsync()
    {
        await Gate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                try
                {
                    // Layer 3 first: never throws; a failure keeps the list for the guard to retry.
                    int shown = ShowHiddenPreviewUpdatesCore();

                    bool oldBlock = OldBlockThere();
                    var  known    = FeatureOriginals(PolicyOriginalsKey, AllValues, wasOn: SavedChoice() || oldBlock);
                    if (known.State == FeatureOriginalsState.NeverChanged)
                    {
                        // Uninstall runs this for everyone: where Systema never blocked, nothing is touched.
                        Log.Info("WUTweaks", $"Preview updates: nothing of Systema's to put back ({known.Rule})");
                        _turnedOff = true;
                        return TweakResult.Ok("Windows Update is as it was: Systema hadn't changed it.");
                    }

                    var outcomes = AllValues.Select(v => RestoreValueIn(PolicyOriginalsKey, v)).ToList();
                    var old = PreviewBlockRules.DecideOldBlock(new OldPreviewBlockFacts(oldBlock));
                    if (old.Remove) RemoveOldBlock();
                    DeletePolicyKeyIfEmpty();
                    RunGpUpdateAndScan();
                    _turnedOff = true;

                    Log.Info("WUTweaks", "Preview block removed: " +
                        string.Join(", ", outcomes.GroupBy(o => o).Select(g => $"{g.Count()} {Describe(g.Key)}")) +
                        $"; {shown} hidden update(s) shown again; old block: {old.Rule}");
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
        finally { Gate.Release(); }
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

    // ── Layer 3: preview updates waiting in Windows Update are hidden ────────

    /// <summary>One update as Windows Update's last results describe it.</summary>
    internal sealed record WaitingUpdate(string Id, string Title, string Kb, bool Installed, bool Hidden, int Type,
                                         bool BrowseOnly, string MsrcSeverity, IReadOnlyList<string> CategoryIds);

    /// <summary>An update Systema hid, noted so turning the block off shows exactly it again.</summary>
    internal sealed record HiddenPreview(string Id, string Kb, string Title);

    internal static List<HiddenPreview> ReadHiddenList() => ParseHiddenList(SafeRead(() => new SettingsService().PreviewUpdatesHidden));

    /// <summary>SettingsService.PreviewUpdatesHidden as a list; anything unreadable reads as empty. Pure.</summary>
    internal static List<HiddenPreview> ParseHiddenList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new List<HiddenPreview>();
        try { return (JsonSerializer.Deserialize<List<HiddenPreview>>(json) ?? new()).Where(h => !string.IsNullOrEmpty(h?.Id)).ToList(); }
        catch { return new List<HiddenPreview>(); }
    }

    internal static string FormatHiddenList(IReadOnlyCollection<HiddenPreview> list) =>
        list.Count == 0 ? "" : JsonSerializer.Serialize(list);

    private static void SaveHiddenList(IReadOnlyCollection<HiddenPreview> list)
    {
        try { new SettingsService().PreviewUpdatesHidden = FormatHiddenList(list); }
        catch (Exception ex) { Log.Warn("WUTweaks", $"Saving the list of hidden preview updates failed: {ex.Message}"); }
    }

    /// <summary>The card's line naming what's hidden, or "" when nothing is. Pure over the list.</summary>
    internal static string HiddenPreviewsText(IReadOnlyList<HiddenPreview> list) => list.Count switch
    {
        0 => "",
        1 => $"Hidden so it can't install: {list[0].Title}.",
        2 => $"Hidden so they can't install: {list[0].Title} and {list[1].Title}.",
        _ => $"Hidden so they can't install: {list[0].Title}, {list[1].Title} and {list.Count - 2} more.",
    };

    public static string HiddenPreviewsText() => HiddenPreviewsText(ReadHiddenList());

    // Windows Update's agent, late-bound like the shell shortcuts in StartupService.
    private static object? Get(object o, string name, params object[] args) =>
        o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, args);

    private static void Put(object o, string name, object value) =>
        o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new[] { value });

    private static object? Call(object o, string name, params object[] args) =>
        o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args);

    /// <summary>
    /// Runs <paramref name="each"/> over Windows Update's last results matching
    /// <paramref name="criteria"/>. Offline: it reads what Windows Update already found, so nothing
    /// is downloaded or sent and it takes a few seconds.
    /// </summary>
    private static void ForEachInLastResults(string criteria, Action<object, WaitingUpdate> each)
    {
        var agent = Type.GetTypeFromProgID("Microsoft.Update.Session")
                    ?? throw new InvalidOperationException("the Windows Update Agent isn't available");
        object session = Activator.CreateInstance(agent)!;
        try
        {
            object searcher = Call(session, "CreateUpdateSearcher")!;
            Put(searcher, "Online", false);
            object found   = Call(searcher, "Search", criteria)!;
            object updates = Get(found, "Updates")!;
            int count = Convert.ToInt32(Get(updates, "Count"), CultureInfo.InvariantCulture);
            for (int i = 0; i < count; i++)
            {
                object u = Get(updates, "Item", i)!;
                each(u, ReadUpdate(u));
            }
        }
        finally
        {
            try { Marshal.FinalReleaseComObject(session); } catch { }
        }
    }

    private static WaitingUpdate ReadUpdate(object u)
    {
        static string Text(object? o) => Convert.ToString(o, CultureInfo.InvariantCulture) ?? "";
        static int Count(object list) => Convert.ToInt32(Get(list, "Count"), CultureInfo.InvariantCulture);

        object categories = Get(u, "Categories")!;
        var ids = new List<string>();
        for (int i = 0, n = Count(categories); i < n; i++)
            ids.Add(Text(Get(Get(categories, "Item", i)!, "CategoryID")));

        object kbs = Get(u, "KBArticleIDs")!;
        string kb  = Count(kbs) > 0 ? "KB" + Text(Get(kbs, "Item", 0)) : "";

        return new WaitingUpdate(
            Id:           Text(Get(Get(u, "Identity")!, "UpdateID")),
            Title:        Text(Get(u, "Title")),
            Kb:           kb,
            Installed:    Convert.ToBoolean(Get(u, "IsInstalled"), CultureInfo.InvariantCulture),
            Hidden:       Convert.ToBoolean(Get(u, "IsHidden"), CultureInfo.InvariantCulture),
            Type:         Convert.ToInt32(Get(u, "Type"), CultureInfo.InvariantCulture),
            BrowseOnly:   Convert.ToBoolean(Get(u, "BrowseOnly"), CultureInfo.InvariantCulture),
            MsrcSeverity: Text(Get(u, "MsrcSeverity")),
            CategoryIds:  ids);
    }

    /// <summary>
    /// Layer 3: hides the preview updates waiting in Windows Update's last results
    /// (Core/PreviewBlockRules.cs, rules 5). Each is noted BEFORE it's hidden, so even a crash in
    /// between can't leave one hidden that turning the block off wouldn't show again. Caller holds
    /// the gate. Returns how many it hid.
    /// </summary>
    private static int HidePreviewUpdatesCore()
    {
        var noted = ReadHiddenList();
        int hid = 0;
        ForEachInLastResults("IsInstalled=0 and IsHidden=0", (u, w) =>
        {
            var d = PreviewBlockRules.DecideHide(PreviewBlockRules.FactsFor(
                w.Title, w.Installed, w.Hidden, w.Type, w.BrowseOnly, w.MsrcSeverity, w.CategoryIds));
            if (!d.Hide || string.IsNullOrEmpty(w.Id)) return;

            noted.RemoveAll(h => string.Equals(h.Id, w.Id, StringComparison.OrdinalIgnoreCase));
            noted.Add(new HiddenPreview(w.Id, w.Kb, w.Title));
            SaveHiddenList(noted);          // noted first...
            Put(u, "IsHidden", true);       // ...then hidden
            hid++;
            Log.Info("WUTweaks", $"Preview update hidden so it can't install: {w.Title} ({d.Rule})");
        });
        return hid;
    }

    /// <summary>
    /// Shows again exactly the updates Systema hid; one hidden by anyone else stays hidden. Ones no
    /// longer in Windows Update's results (replaced by a newer update, or withdrawn) are dropped
    /// from the list. Never throws: on failure the list stays, and the guard tries again. Caller
    /// holds the gate. Returns how many it showed.
    /// </summary>
    private static int ShowHiddenPreviewUpdatesCore()
    {
        var noted = ReadHiddenList();
        if (noted.Count == 0) return 0;
        try
        {
            var ids = new HashSet<string>(noted.Select(h => h.Id), StringComparer.OrdinalIgnoreCase);
            int shown = 0;
            ForEachInLastResults("IsHidden=1", (u, w) =>
            {
                if (!ids.Contains(w.Id)) return;   // hidden by someone else: theirs
                Put(u, "IsHidden", false);
                shown++;
                Log.Info("WUTweaks", $"Preview update shown again: {w.Title}");
            });
            SaveHiddenList(Array.Empty<HiddenPreview>());
            return shown;
        }
        catch (Exception ex)
        {
            Log.Warn("WUTweaks", $"Showing the hidden preview updates again failed, will try again later: {ex.Message}");
            return 0;
        }
    }

    // ── The guard: layer 2 kept, a missing layer put back, layer 3 repeated ──

    internal static readonly TimeSpan FirstPassDelay = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan PassInterval   = TimeSpan.FromHours(3);
    internal static readonly TimeSpan FollowUpDelay  = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan GameRetryDelay = TimeSpan.FromMinutes(10);
    private  static readonly TimeSpan FightWindow    = TimeSpan.FromMinutes(10);

    private Func<bool>? _blockChosen;
    private Func<bool>? _gameRunning;
    private readonly AutoResetEvent _wake = new(false);
    private readonly object _schedule = new();
    private DateTime _nextPassUtc   = DateTime.MaxValue;
    private DateTime _followUpUtc   = DateTime.MaxValue;
    private DateTime _nextRepairUtc = DateTime.MinValue;
    private int      _repairFailures;
    private readonly Queue<DateTime> _switchTurnOffs = new();
    private bool     _fightSaid;

    /// <summary>
    /// Starts the guard (once). It reads the saved choice live, so it costs nothing while the block
    /// is off and needs no restart when it's turned on. <paramref name="gameRunning"/> keeps Windows
    /// Update work out of games.
    /// </summary>
    public void StartGuard(Func<bool> blockChosen, Func<bool> gameRunning)
    {
        if (_blockChosen != null) return;
        _blockChosen = blockChosen;
        _gameRunning = gameRunning;
        lock (_schedule) _nextPassUtc = DateTime.UtcNow + FirstPassDelay;   // off the startup path
        new Thread(GuardLoop) { IsBackground = true, Name = "Systema preview block guard", Priority = ThreadPriority.BelowNormal }.Start();
    }

    private bool BlockOn() => _blockChosen != null && SafeChoice(_blockChosen) && !_turnedOff;

    private static bool SafeChoice(Func<bool> read)
    {
        try { return read(); }
        catch { return false; }
    }

    /// <summary>A check now, and a follow-up once Windows has rescanned. No guard in this process (uninstall): nothing.</summary>
    private void RequestPassSoon()
    {
        if (_blockChosen == null) return;
        lock (_schedule)
        {
            _nextPassUtc = DateTime.UtcNow;
            _followUpUtc = DateTime.UtcNow + FollowUpDelay;
        }
        _wake.Set();
    }

    private void GuardLoop()
    {
        using var switchChanged = new AutoResetEvent(false);
        RegistryKey? watched = null;
        while (true)
        {
            try
            {
                watched ??= WatchLatestUpdatesSwitch(switchChanged);

                TimeSpan wait;
                lock (_schedule) wait = _nextPassUtc - DateTime.UtcNow;
                if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
                if (wait > TimeSpan.FromMinutes(30)) wait = TimeSpan.FromMinutes(30);   // and try the watch again now and then

                if (WaitHandle.WaitAny(new WaitHandle[] { switchChanged, _wake }, wait) == 0)
                {
                    // Asked again first, so a change made while this one is handled isn't missed
                    // (Systema's own write back to off signals once more, and reads as off).
                    if (watched != null && !ArmWatch(watched, switchChanged)) { watched.Dispose(); watched = null; }
                    KeepLatestUpdatesSwitchOff();
                    continue;
                }

                bool due;
                lock (_schedule) due = DateTime.UtcNow >= _nextPassUtc;
                if (due) RegularPass();
            }
            catch (Exception ex)
            {
                Log.Warn("WUTweaks", $"Preview block guard: {ex.Message}");
                lock (_schedule) _nextPassUtc = DateTime.UtcNow + GameRetryDelay;
                Thread.Sleep(TimeSpan.FromMinutes(1));
            }
        }
    }

    [DllImport("advapi32.dll")]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool watchSubtree, int filter,
                                                      SafeWaitHandle signal, bool asynchronous);

    private const int ValueChanges = 0x00000004;   // a value in the key is set or removed

    /// <summary>
    /// Opens Windows Update's settings key and asks Windows to signal <paramref name="changed"/>
    /// when one of its values changes. Null when the key isn't there yet; the regular check reads
    /// the switch too.
    /// </summary>
    private static RegistryKey? WatchLatestUpdatesSwitch(EventWaitHandle changed)
    {
        try
        {
            var key = Registry.LocalMachine.OpenSubKey(WuUxSettingsKey, RegistryKeyPermissionCheck.ReadSubTree, RegistryRights.ReadKey);
            if (key == null) return null;
            if (ArmWatch(key, changed)) return key;
            key.Dispose();
        }
        catch (Exception ex) { Log.InfoWhenChanged("WUTweaks", "latest-switch-watch", $"Watching the latest-updates switch isn't possible right now: {ex.Message}"); }
        return null;
    }

    /// <summary>One signal per call (Windows' design), so it's asked again after each change.</summary>
    private static bool ArmWatch(RegistryKey key, EventWaitHandle changed) =>
        RegNotifyChangeKeyValue(key.Handle, false, ValueChanges, changed.SafeWaitHandle, true) == 0;

    /// <summary>
    /// Layer 2 (Core/PreviewBlockRules.cs, rules 4): while the block is on, "Get the latest updates as
    /// soon as they're available" goes back off whenever something turns it on. Waits for any change
    /// in progress (turning the block off puts the switch back to how it was, and mustn't be undone).
    /// </summary>
    private void KeepLatestUpdatesSwitchOff()
    {
        if (!Gate.Wait(TimeSpan.FromMinutes(2))) return;
        try
        {
            bool on  = ReadLive(LatestUpdatesOff) is int v && v != 0;
            var  now = DateTime.UtcNow;
            while (_switchTurnOffs.Count > 0 && now - _switchTurnOffs.Peek() > FightWindow) _switchTurnOffs.Dequeue();

            var d = PreviewBlockRules.DecideLatestSwitch(new LatestSwitchFacts(BlockOn(), on, _switchTurnOffs.Count));
            switch (d.Action)
            {
                case LatestSwitchAction.TurnOff:
                    WriteValue(LatestUpdatesOff, LatestUpdatesOff.Value, LatestUpdatesOff.Kind);
                    _switchTurnOffs.Enqueue(now);
                    _fightSaid = false;
                    Log.Info("WUTweaks", $"\"Get the latest updates as soon as they're available\" was turned on; Block preview updates turned it back off ({d.Rule})");
                    break;
                case LatestSwitchAction.StopForNow:
                    if (!_fightSaid)
                    {
                        _fightSaid = true;
                        Log.Warn("WUTweaks", $"\"Get the latest updates as soon as they're available\" keeps being turned back on by something else; leaving it for a few minutes ({d.Rule})");
                    }
                    break;
            }
        }
        catch (Exception ex) { Log.Warn("WUTweaks", $"Keeping the latest-updates switch off failed: {ex.Message}"); }
        finally { Gate.Release(); }
    }

    /// <summary>The regular check (Core/PreviewBlockRules.cs, rules 6), on the guard's thread.</summary>
    private void RegularPass()
    {
        KeepLatestUpdatesSwitchOff();

        bool blockOn = BlockOn();
        var  now     = DateTime.UtcNow;
        var  d = PreviewBlockRules.DecideGuardPass(new PreviewGuardFacts(
            BlockOn:           blockOn,
            HiddenStillListed: ReadHiddenList().Count > 0,
            GameRunning:       _gameRunning != null && SafeChoice(_gameRunning),
            LayersInPlace:     !blockOn || IsPreviewUpdatesBlocked(),
            RepairDue:         now >= _nextRepairUtc));

        TimeSpan next = PassInterval;
        switch (d.Action)
        {
            case PreviewGuardAction.WaitForGame:
                next = GameRetryDelay;
                break;

            case PreviewGuardAction.ShowHiddenAgain:
                Gate.Wait();
                try { ShowHiddenPreviewUpdatesCore(); }
                finally { Gate.Release(); }
                break;

            case PreviewGuardAction.PutLayersBack:
                Log.Info("WUTweaks", $"Preview block: putting it back ({d.Rule})");
                var put = BlockPreviewUpdatesAsync().GetAwaiter().GetResult();   // takes the gate; asks for a follow-up itself
                if (put.Success) _repairFailures = 0;
                else
                {
                    _repairFailures++;
                    _nextRepairUtc = DateTime.UtcNow + PreviewBlockRules.RepairRetryDelay(_repairFailures);
                    Log.Warn("WUTweaks", $"Putting the preview block back didn't work ({put.Message}); trying again in {PreviewBlockRules.RepairRetryDelay(_repairFailures)}");
                }
                break;

            case PreviewGuardAction.LookForPreviews:
                Gate.Wait();
                try
                {
                    int hid = HidePreviewUpdatesCore();
                    Log.InfoWhenChanged("WUTweaks", "preview-hide-pass", hid > 0
                        ? $"Preview updates: hid {hid} waiting in Windows Update"
                        : "Preview updates: none waiting in Windows Update");
                }
                catch (Exception ex)
                {
                    Log.InfoWhenChanged("WUTweaks", "preview-hide-pass", $"Preview updates: couldn't read Windows Update's results this time ({ex.Message})");
                }
                finally { Gate.Release(); }
                break;
        }

        lock (_schedule)
        {
            now = DateTime.UtcNow;
            if (_followUpUtc <= now) _followUpUtc = DateTime.MaxValue;   // this pass was it
            var at = now + next;
            _nextPassUtc = _followUpUtc < at ? _followUpUtc : at;
        }
    }
}
