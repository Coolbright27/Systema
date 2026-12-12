// ════════════════════════════════════════════════════════════════════════════
// PreviewBlockRules.cs  ·  "Block preview updates": when, what, and what's Systema's to remove
// ════════════════════════════════════════════════════════════════════════════
//
// Blocking preview updates has broken Windows before (an older version wrote Windows Update for
// Business deferral policies, and Windows Update failed with 0x80004002). The user, 2026-11-30:
// "make it actually stop preview updates (safely and create a restore point which it KEEPS and
// which can be undone since this has broken windows before)". And 2026-12-04: "research how to
// block preview updates so theres layers to stop it cause preview updates can cause issues".
// No one setting stops them on every PC, so the block works in layers (see the service's header):
//   1. "Enable optional updates": Enabled, "Don't receive optional updates" (Microsoft's value 0).
//      Disabled, what 0.7.393 to 0.7.401 wrote, is Windows' default on a PC nobody manages: on the
//      dev PC (Pro, 26H2) it still let "Get the latest updates as soon as they're available" be
//      turned on. Microsoft lists the policy for Pro and up only.
//   2. "Get the latest updates as soon as they're available" off, and kept off (rules 4 below).
//   3. Preview updates Windows Update has waiting are hidden, so they can't be installed by hand
//      either (rules 5); turning the block off shows exactly those again.
//   4. "Manage preview builds" Disabled (rules 2): no Insider builds, except on an Insider PC.
// A regular check puts back a missing layer and repeats the hiding (rules 6).
// Never a deferral or pause policy. Nothing is written until a restore point from before the
// change exists, and Systema keeps note of it; turning it off puts back each value exactly.
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (WindowsUpdateTweaksTests). Services/WindowsUpdateTweaksService.cs gathers the facts.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

// ── 1. A restore point first ─────────────────────────────────────────────────

internal readonly record struct PreviewRestorePointFacts(
    /// <summary>The restore point Systema kept from before blocking is still in Windows' list.</summary>
    bool KeptPointStillThere,
    /// <summary>What asking Windows for a new one gave; null when it wasn't asked (one is kept).</summary>
    RestorePointOutcome? Asked);

internal enum PreviewRestorePointAction { UseKept, KeepNewOne, KeepTodaysOne, DontBlock }

internal readonly record struct PreviewRestorePointDecision(PreviewRestorePointAction Action, string Rule);

// ── 2. Preview builds ────────────────────────────────────────────────────────

internal readonly record struct PreviewBuildsFacts(
    /// <summary>This PC is in the Windows Insider Program (or Windows wouldn't say).</summary>
    bool InsiderEnrolled);

internal readonly record struct PreviewBuildsDecision(bool Block, string Rule);

// ── 3. The old block's leftovers ─────────────────────────────────────────────

internal readonly record struct OldPreviewBlockFacts(
    /// <summary>ManagePreviewBuilds = 1, BranchReadinessLevel = 16 and AllowOptionalContent = 0 are
    /// all there: the three values only Systema's old block wrote together.</summary>
    bool AllThreeOldValuesThere);

internal readonly record struct OldPreviewBlockDecision(bool Remove, string Rule);

// ── 4. "Get the latest updates as soon as they're available", kept off ───────

internal readonly record struct LatestSwitchFacts(
    /// <summary>"Block preview updates" is on (the saved choice, and not being turned off).</summary>
    bool BlockOn,
    /// <summary>Windows' switch is on (IsContinuousInnovationOptedIn not 0).</summary>
    bool SwitchOn,
    /// <summary>How many times Systema turned it back off in the last ten minutes.</summary>
    int TurnedOffLately);

internal enum LatestSwitchAction { Leave, TurnOff, StopForNow }

internal readonly record struct LatestSwitchDecision(LatestSwitchAction Action, string Rule);

// ── 5. Which updates waiting in Windows Update get hidden ────────────────────

internal readonly record struct PreviewUpdateFacts(
    bool Installed,
    bool Hidden,
    /// <summary>A driver (Windows Update's update type 2).</summary>
    bool Driver,
    /// <summary>For Microsoft Defender Antivirus or the Windows Security platform. Some of these are
    /// named "Current Channel (Preview)", and one is filed under plain Updates (seen on the dev PC).</summary>
    bool DefenderOrSecurityApp,
    /// <summary>Filed as a security, critical or definition update, or carries a security rating.</summary>
    bool SecurityOrDefinition,
    /// <summary>A Windows Insider build ("Insider Preview").</summary>
    bool InsiderBuild,
    /// <summary>Filed under Updates, the non-security classification previews are filed under.</summary>
    bool UpdatesClassification,
    /// <summary>Offered to install by hand (Windows Update's BrowseOnly): an optional update.</summary>
    bool Optional,
    /// <summary>Its name says it's a preview (English names; Optional covers every language).</summary>
    bool NamedPreview);

internal readonly record struct PreviewHideDecision(bool Hide, string Rule);

// ── 6. The regular check ─────────────────────────────────────────────────────

internal readonly record struct PreviewGuardFacts(
    bool BlockOn,
    /// <summary>Updates Systema hid are still on its list (to show again once the block is off).</summary>
    bool HiddenStillListed,
    bool GameRunning,
    /// <summary>Every layer of the block is in place (WindowsUpdateTweaksService.IsPreviewUpdatesBlocked).</summary>
    bool LayersInPlace,
    /// <summary>Long enough since the last failed try at putting a layer back.</summary>
    bool RepairDue);

internal enum PreviewGuardAction { Nothing, WaitForGame, ShowHiddenAgain, PutLayersBack, LookForPreviews }

internal readonly record struct PreviewGuardDecision(PreviewGuardAction Action, string Rule);

internal static class PreviewBlockRules
{
    // ── 1 ────────────────────────────────────────────────────────────────────

    private sealed record PointRule(string Name, Func<PreviewRestorePointFacts, bool> Applies, PreviewRestorePointAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. A restore point from before it is kept        → go ahead (no new one)
    ///   2. Windows made a restore point just now          → go ahead, keep that one
    ///   3. Windows made one in the last 24 hours          → go ahead, keep that one (it's from before)
    ///   4. No restore point to go back to                 → don't block (System Protection is off,
    ///                                                       or Windows refused)
    /// </summary>
    private static readonly PointRule[] PointRules =
    {
        new("A restore point from before it is kept", f => f.KeptPointStillThere,                              PreviewRestorePointAction.UseKept),
        new("Windows made a restore point just now",  f => f.Asked == RestorePointOutcome.Created,              PreviewRestorePointAction.KeepNewOne),
        new("Windows made one in the last 24 hours",  f => f.Asked == RestorePointOutcome.AlreadyOneToday,      PreviewRestorePointAction.KeepTodaysOne),
        new("No restore point to go back to",         _ => true,                                               PreviewRestorePointAction.DontBlock),
    };

    public static IEnumerable<string> RestorePointRuleNames => PointRules.Select(r => r.Name);

    public static PreviewRestorePointDecision DecideRestorePoint(PreviewRestorePointFacts f)
    {
        foreach (var rule in PointRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(PreviewRestorePointAction.DontBlock, "");   // unreachable: the last rule always applies
    }

    // ── 2 ────────────────────────────────────────────────────────────────────

    private sealed record BuildsRule(string Name, Func<PreviewBuildsFacts, bool> Applies, bool Block);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. This PC is in the Windows Insider Program   → leave preview builds to it (blocking them
    ///                                                    would strand it with no builds at all)
    ///   2. Not in the Insider Program                  → block preview builds
    /// </summary>
    private static readonly BuildsRule[] BuildsRules =
    {
        new("This PC is in the Windows Insider Program", f => f.InsiderEnrolled, false),
        new("Not in the Insider Program",                _ => true,              true),
    };

    public static IEnumerable<string> PreviewBuildsRuleNames => BuildsRules.Select(r => r.Name);

    public static PreviewBuildsDecision DecidePreviewBuilds(PreviewBuildsFacts f)
    {
        foreach (var rule in BuildsRules)
            if (rule.Applies(f)) return new(rule.Block, rule.Name);
        return new(false, "");   // unreachable
    }

    // ── 3 ────────────────────────────────────────────────────────────────────

    private sealed record OldRule(string Name, Func<OldPreviewBlockFacts, bool> Applies, bool Remove);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Systema's old block is still there   → remove its three values (BranchReadinessLevel is
    ///                                             part of the deferral family that broke Windows
    ///                                             Update; the other two aren't settings Windows defines)
    ///   2. Not Systema's                        → leave them (an organization may have set any one)
    /// </summary>
    private static readonly OldRule[] OldRules =
    {
        new("Systema's old block is still there", f => f.AllThreeOldValuesThere, true),
        new("Not Systema's",                      _ => true,                      false),
    };

    public static IEnumerable<string> OldBlockRuleNames => OldRules.Select(r => r.Name);

    public static OldPreviewBlockDecision DecideOldBlock(OldPreviewBlockFacts f)
    {
        foreach (var rule in OldRules)
            if (rule.Applies(f)) return new(rule.Remove, rule.Name);
        return new(false, "");   // unreachable
    }

    // ── 4 ────────────────────────────────────────────────────────────────────

    private sealed record SwitchRule(string Name, Func<LatestSwitchFacts, bool> Applies, LatestSwitchAction Action);

    /// <summary>How many turn-offs in ten minutes mean something else is fighting over the switch.</summary>
    internal const int FightLimit = 5;

    /// <summary>
    /// FIRST MATCH WINS, checked whenever the switch's value changes and on every regular check:
    ///   1. Block preview updates is off            → leave it (it's the user's switch again)
    ///   2. The switch is off                       → nothing to do
    ///   3. Something keeps turning it back on      → leave it for now, said once (no endless
    ///                                                registry fight with another program)
    ///   4. The switch was turned on                → turn it back off, logged
    /// </summary>
    private static readonly SwitchRule[] SwitchRules =
    {
        new("Block preview updates is off",       f => !f.BlockOn,                        LatestSwitchAction.Leave),
        new("The switch is off",                  f => !f.SwitchOn,                       LatestSwitchAction.Leave),
        new("Something keeps turning it back on", f => f.TurnedOffLately >= FightLimit,   LatestSwitchAction.StopForNow),
        new("The switch was turned on",           _ => true,                              LatestSwitchAction.TurnOff),
    };

    public static IEnumerable<string> LatestSwitchRuleNames => SwitchRules.Select(r => r.Name);

    public static LatestSwitchDecision DecideLatestSwitch(LatestSwitchFacts f)
    {
        foreach (var rule in SwitchRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(LatestSwitchAction.Leave, "");   // unreachable
    }

    // ── 5 ────────────────────────────────────────────────────────────────────

    // Windows Update's own IDs, the same in every language (read on the dev PC, 2026-12-05, except
    // Security Updates and Critical Updates, which are the long-standing published ones).
    internal const string UpdatesClass          = "cd5ffd1e-e932-4e3a-bf74-18bf0b1bbd83";
    internal const string SecurityUpdatesClass  = "0fa1201d-4330-4fa8-8ae9-b877473b6441";
    internal const string CriticalUpdatesClass  = "e6cf1350-c01b-414d-a61f-263d14d133b4";
    internal const string DefinitionUpdatesClass = "e0789628-ce08-4437-be74-2495b842f43b";
    internal const string DefenderProduct       = "8c3fcc84-7410-4a95-8b89-a166a0190486";   // Microsoft Defender Antivirus
    internal const string SecurityAppProduct    = "2d2a68ab-50ca-4d80-b96c-757bc32024c7";   // Windows Security platform

    private static readonly HashSet<string> SecurityClasses =
        new(StringComparer.OrdinalIgnoreCase) { SecurityUpdatesClass, CriticalUpdatesClass, DefinitionUpdatesClass };
    private static readonly HashSet<string> DefenderProducts =
        new(StringComparer.OrdinalIgnoreCase) { DefenderProduct, SecurityAppProduct };

    private static readonly System.Text.RegularExpressions.Regex PreviewWord =
        new(@"\bpreview\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex NotAMonthlyPreview =
        new(@"insider preview|channel \(preview\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    private static readonly System.Text.RegularExpressions.Regex DefenderName =
        new(@"defender|windows security", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>Its name says it's a monthly preview: "2026-11 Preview Update (KB5132057)", ".NET Framework
    /// Preview Update", "Cumulative Update Preview". Not an Insider build, not a Defender channel name.</summary>
    internal static bool NamesPreview(string title) =>
        PreviewWord.IsMatch(title ?? "") && !NotAMonthlyPreview.IsMatch(title ?? "");

    internal static bool NamesInsiderBuild(string title) =>
        (title ?? "").Contains("Insider Preview", StringComparison.OrdinalIgnoreCase);

    /// <summary>The facts for one update, from what Windows Update's agent reports about it.</summary>
    internal static PreviewUpdateFacts FactsFor(string title, bool installed, bool hidden, int type,
                                                bool browseOnly, string? msrcSeverity, IEnumerable<string> categoryIds)
    {
        var ids = new HashSet<string>(categoryIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        return new PreviewUpdateFacts(
            Installed:             installed,
            Hidden:                hidden,
            Driver:                type == 2,
            DefenderOrSecurityApp: ids.Overlaps(DefenderProducts) || DefenderName.IsMatch(title ?? ""),
            SecurityOrDefinition:  ids.Overlaps(SecurityClasses) || !string.IsNullOrWhiteSpace(msrcSeverity),
            InsiderBuild:          NamesInsiderBuild(title ?? ""),
            UpdatesClassification: ids.Contains(UpdatesClass),
            Optional:              browseOnly,
            NamedPreview:          NamesPreview(title ?? ""));
    }

    private sealed record HideRule(string Name, Func<PreviewUpdateFacts, bool> Applies, bool Hide);

    /// <summary>
    /// FIRST MATCH WINS, for every update waiting in Windows Update's last results:
    ///   1. Already installed                                  → leave it (nothing to stop)
    ///   2. Already hidden                                     → leave it (Systema's, or the user's own)
    ///   3. A driver                                           → leave it (drivers aren't previews)
    ///   4. A Microsoft Defender or Windows Security update    → leave it (protection, whatever it's called)
    ///   5. A security, critical or definition update          → leave it
    ///   6. A Windows Insider build                            → leave it (the Insider rule and "Manage
    ///                                                           preview builds" decide those)
    ///   7. Not filed under Updates                            → leave it (feature updates, rollups, tools)
    ///   8. An optional non-security update                    → hide it (Microsoft's name for the monthly
    ///                                                           previews: "optional non-security preview
    ///                                                           release"; works in every language)
    ///   9. Named as a preview                                 → hide it (one offered automatically)
    ///  10. Anything else                                      → leave it
    /// </summary>
    private static readonly HideRule[] HideRules =
    {
        new("Already installed",                               f => f.Installed,              false),
        new("Already hidden",                                  f => f.Hidden,                 false),
        new("A driver",                                        f => f.Driver,                 false),
        new("A Microsoft Defender or Windows Security update", f => f.DefenderOrSecurityApp,  false),
        new("A security, critical or definition update",       f => f.SecurityOrDefinition,   false),
        new("A Windows Insider build",                         f => f.InsiderBuild,           false),
        new("Not filed under Updates",                         f => !f.UpdatesClassification, false),
        new("An optional non-security update",                 f => f.Optional,               true),
        new("Named as a preview",                              f => f.NamedPreview,           true),
        new("Anything else",                                   _ => true,                     false),
    };

    public static IEnumerable<string> HideRuleNames => HideRules.Select(r => r.Name);

    public static PreviewHideDecision DecideHide(PreviewUpdateFacts f)
    {
        foreach (var rule in HideRules)
            if (rule.Applies(f)) return new(rule.Hide, rule.Name);
        return new(false, "");   // unreachable
    }

    // ── 6 ────────────────────────────────────────────────────────────────────

    private sealed record GuardRule(string Name, Func<PreviewGuardFacts, bool> Applies, PreviewGuardAction Action);

    /// <summary>
    /// FIRST MATCH WINS, a few minutes after Systema starts, after the block is turned on, then every
    /// few hours:
    ///   1. Block preview updates is off and nothing it hid is left    → nothing to do
    ///   2. A game is running                                          → wait (no Windows Update work
    ///                                                                   mid-game)
    ///   3. Turned off, but updates it hid are still hidden            → show them again (the first try,
    ///                                                                   when it was turned off, failed)
    ///   4. A layer is missing                                         → put the block back (a Windows
    ///                                                                   update or another program reset
    ///                                                                   something, or an older version's
    ///                                                                   block is being brought up to date)
    ///   5. Every layer is in place                                    → look for preview updates to hide
    /// </summary>
    private static readonly GuardRule[] GuardRules =
    {
        new("Block preview updates is off and nothing it hid is left", f => !f.BlockOn && !f.HiddenStillListed, PreviewGuardAction.Nothing),
        new("A game is running",                                       f => f.GameRunning,                      PreviewGuardAction.WaitForGame),
        new("Turned off, but updates it hid are still hidden",         f => !f.BlockOn,                         PreviewGuardAction.ShowHiddenAgain),
        new("A layer is missing",                                      f => !f.LayersInPlace && f.RepairDue,    PreviewGuardAction.PutLayersBack),
        new("Look for preview updates to hide",                        _ => true,                               PreviewGuardAction.LookForPreviews),
    };

    public static IEnumerable<string> GuardRuleNames => GuardRules.Select(r => r.Name);

    public static PreviewGuardDecision DecideGuardPass(PreviewGuardFacts f)
    {
        foreach (var rule in GuardRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(PreviewGuardAction.Nothing, "");   // unreachable
    }

    /// <summary>How long to wait before trying again after putting a layer back failed this many times
    /// in a row (no restore point possible, Windows Update policies locked by an organization).</summary>
    internal static TimeSpan RepairRetryDelay(int failures) => failures switch
    {
        <= 0 => TimeSpan.Zero,
        1    => TimeSpan.FromHours(1),
        2    => TimeSpan.FromHours(3),
        3    => TimeSpan.FromHours(6),
        _    => TimeSpan.FromHours(24),
    };
}
