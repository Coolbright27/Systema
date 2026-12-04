// ════════════════════════════════════════════════════════════════════════════
// PreviewBlockRules.cs  ·  "Block preview updates": when, what, and what's Systema's to remove
// ════════════════════════════════════════════════════════════════════════════
//
// Blocking preview updates has broken Windows before (an older version wrote Windows Update for
// Business deferral policies, and Windows Update failed with 0x80004002). The user, 2026-11-30:
// "make it actually stop preview updates (safely and create a restore point which it KEEPS and
// which can be undone since this has broken windows before)". So, per Windows' own policy files
// (WindowsUpdate.admx) and Microsoft's Policy CSP:
//   * "Enable optional updates" Disabled: SetAllowOptionalContent = 0, "Don't receive optional
//     updates". This is what stops the monthly preview updates and early feature rollouts. The
//     old block wrote a bare AllowOptionalContent = 0 (the policy's drop-down, without its
//     switch), which isn't a setting Windows defines.
//   * "Manage preview builds" Disabled: ManagePreviewBuildsPolicyValue = 1, what the Group Policy
//     editor writes. "Windows Update will not offer you any pre-release updates."
//   * "Get the latest updates as soon as they're available" off (IsContinuousInnovationOptedIn 0).
// Never a deferral or pause policy. Nothing is written until a restore point from before the
// change exists, and Systema keeps note of it; turning it off puts back each value exactly.
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (PreviewBlockRulesTests). Services/WindowsUpdateTweaksService.cs gathers the facts.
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
}
