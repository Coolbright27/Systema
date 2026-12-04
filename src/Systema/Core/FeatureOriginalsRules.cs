// ════════════════════════════════════════════════════════════════════════════
// FeatureOriginalsRules.cs  ·  What's known about the values a feature replaced
// ════════════════════════════════════════════════════════════════════════════
//
// No Telemetry Pro and "Disable suggestions & nags" record each registry value's original (or that
// it wasn't there) the first time they write it, and turning them off puts exactly that back
// (SystemStabilityService.RecordOriginalIn / RestoreValueIn / PlanRestore). Turning them off used to
// delete every policy value, or write 1 into every suggestion value, whatever had been there.
//
// Two cases have no records: an older version applied the feature (before records existed), or
// Systema never applied it at all (uninstall runs the restore for everyone). This decides which.
//
// FIRST MATCH WINS, and the rule's name is the reason (logged). Pure, so every rule is unit-tested
// (FeatureOriginalsRulesTests).
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct FeatureOriginalsFacts(
    /// <summary>At least one of the feature's values has a record.</summary>
    bool AnyRecord,
    /// <summary>The feature was on before this apply or restore (its saved choice).</summary>
    bool WasOn,
    /// <summary>Every one of the feature's values already holds Systema's setting. On a PC Systema
    /// never touched that doesn't happen: Windows and people leave some of them on.</summary>
    bool AllAtSystemasSetting);

internal enum FeatureOriginalsState
{
    /// <summary>Records exist: each value goes back to its own.</summary>
    Recorded,
    /// <summary>An older version applied it without records: a value at Systema's setting is
    /// Systema's own, so Windows' default goes back for it (what every version did).</summary>
    OlderVersionSetIt,
    /// <summary>Systema hasn't changed these values: a restore leaves every one alone.</summary>
    NeverChanged,
}

internal readonly record struct FeatureOriginalsDecision(FeatureOriginalsState State, string Rule);

internal static class FeatureOriginalsRules
{
    private sealed record Rule(string Name, Func<FeatureOriginalsFacts, bool> Applies, FeatureOriginalsState State);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Its originals are recorded                → put back each one
    ///   2. An older version set it without records   → Windows' default where it's still Systema's
    ///   3. Systema hasn't changed it                 → leave every value alone
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Its originals are recorded",              f => f.AnyRecord,                         FeatureOriginalsState.Recorded),
        new("An older version set it without records", f => f.WasOn || f.AllAtSystemasSetting,  FeatureOriginalsState.OlderVersionSetIt),
        new("Systema hasn't changed it",               _ => true,                                FeatureOriginalsState.NeverChanged),
    };

    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static FeatureOriginalsDecision Decide(FeatureOriginalsFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.State, rule.Name);
        return new(FeatureOriginalsState.NeverChanged, "");   // unreachable: the last rule always applies
    }
}
