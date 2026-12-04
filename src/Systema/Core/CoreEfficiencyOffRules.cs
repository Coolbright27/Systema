// ════════════════════════════════════════════════════════════════════════════
// CoreEfficiencyOffRules.cs  ·  What turning Core Efficiency off puts back, plan by plan
// ════════════════════════════════════════════════════════════════════════════
//
// While Core Efficiency is on, its values land in every plan that becomes active (the plan watch
// re-applies on a switch): Balanced, Power Saver when Max life picks it, a PC maker's plan. Off
// used to reset only the plan you were on, so the others kept parked cores, a 0% clock floor and
// the efficient boost. The code meant to reach them wrote straight to the registry, which Windows
// refuses even elevated (and a typo meant it never even tried).
//
// Now every plan on the PC goes through PlanRules, and every setting of a plan being put back
// goes through SettingRules. FIRST MATCH WINS in both, and the rule's name is the reason. Pure,
// so every rule is unit-tested (CoreEfficiencyOffRulesTests).
//
// Where the plan's own values come from: the first time Core Efficiency writes to a plan, it
// keeps that plan's values first (PlanOriginals, saved as SettingsService.CoreEfficiencyOriginals).
// A value already equal to Core Efficiency's own is kept as "unknown", because it can't be told
// apart from an older version's write; unknown goes back to Windows' default.
//
// When a value Core Efficiency writes changes (energy preference 50/70 became 25/58 in 0.7.401),
// plans that haven't been active since still hold the old one. CoreParkingService.EarlierValues
// lists those, and all three places treat them as Core Efficiency's: recording, "does this plan
// still have Core Efficiency's values", and "changed since Core Efficiency set it".
//
// RELATED FILES
//   Services/CoreParkingService.cs  — records before writing, gathers the facts, writes via powercfg
// ════════════════════════════════════════════════════════════════════════════

using System.Text.Json;

namespace Systema.Core;

// ── Each plan ────────────────────────────────────────────────────────────────

internal readonly record struct PlanOffFacts(
    /// <summary>High Performance or Ultimate (the template or an untouched copy).</summary>
    bool IsPerformancePlan,
    /// <summary>Core Efficiency wrote here and kept the plan's own values first.</summary>
    bool HasRecordedValues,
    /// <summary>The plan still holds Core Efficiency's values. Lazy: only read when needed.</summary>
    Lazy<bool> HasCoreEfficiencyValues);

internal enum PlanOffAction { LeaveAlone, PutBack }

internal readonly record struct PlanOffDecision(PlanOffAction Action, string Rule);

// ── Each setting of a plan being put back (AC and DC are decided separately) ──

internal readonly record struct SettingOffFacts(
    /// <summary>The plan's value now, or null when the plan doesn't set it.</summary>
    int? Live,
    /// <summary>What Core Efficiency writes for this setting.</summary>
    int CoreEfficiencyValue,
    /// <summary>The plan's own value from before, or null when unknown or never recorded.</summary>
    int? Recorded,
    /// <summary>The deliberate off value (min cores 5, efficiency class 0 only), else null.</summary>
    int? OffValue,
    /// <summary>Windows' own default for this setting on this plan, or null when there is none.</summary>
    int? WindowsDefault,
    /// <summary>The live value is one an older version of Core Efficiency wrote here (its value
    /// has since changed), so it's still Core Efficiency's, not a choice of yours.</summary>
    bool LiveIsAnOlderValue = false);

internal readonly record struct SettingOffDecision(int? Write, string Rule);

internal static class CoreEfficiencyOffRules
{
    private sealed record PlanRule(string Name, Func<PlanOffFacts, bool> Applies, PlanOffAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. High Performance or Ultimate                → leave it (it stays at full speed)
    ///   2. Systema kept this plan's own values          → put back
    ///   3. The plan still has Core Efficiency's values  → put back (from before this was recorded)
    ///   4. Anything else                                → leave it alone
    /// </summary>
    private static readonly PlanRule[] PlanRules =
    {
        new("High Performance or Ultimate stays at full speed", f => f.IsPerformancePlan,             PlanOffAction.LeaveAlone),
        new("Systema kept this plan's own values",               f => f.HasRecordedValues,             PlanOffAction.PutBack),
        new("The plan still has Core Efficiency's values",       f => f.HasCoreEfficiencyValues.Value, PlanOffAction.PutBack),
        new("Not changed by Core Efficiency",                    _ => true,                            PlanOffAction.LeaveAlone),
    };

    /// <summary>The plan rule names, in order (pinned by CoreEfficiencyOffRulesTests).</summary>
    public static IEnumerable<string> PlanRuleNames => PlanRules.Select(r => r.Name);

    public static PlanOffDecision DecidePlan(PlanOffFacts f)
    {
        foreach (var rule in PlanRules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(PlanOffAction.LeaveAlone, "");   // unreachable: the last rule always applies
    }

    private sealed record SettingRule(string Name, Func<SettingOffFacts, bool> Applies, Func<SettingOffFacts, int?> Write);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Nothing of Core Efficiency's here     → leave it
    ///   2. Changed since Core Efficiency set it  → leave it (someone chose that; a value an older
    ///                                             version of Core Efficiency wrote doesn't count)
    ///   3. The plan's own value from before      → write it
    ///   4. Min cores goes back to 5              → write 5 (class 0 only, see CoreParkingService)
    ///   5. Windows' default for this plan        → write it
    ///   6. No default to go back to              → leave it (Systema doesn't invent one)
    /// </summary>
    private static readonly SettingRule[] SettingRules =
    {
        new("Nothing of Core Efficiency's here",    f => f.Live == null,                         _ => null),
        new("Changed since Core Efficiency set it", f => f.Live != f.CoreEfficiencyValue && !f.LiveIsAnOlderValue, _ => null),
        new("The plan's own value from before",     f => f.Recorded.HasValue,                    f => f.Recorded),
        new("Min cores goes back to 5",             f => f.OffValue.HasValue,                    f => f.OffValue),
        new("Windows' default for this plan",       f => f.WindowsDefault.HasValue,              f => f.WindowsDefault),
        new("No default to go back to",             _ => true,                                   _ => null),
    };

    /// <summary>The setting rule names, in order (pinned by CoreEfficiencyOffRulesTests).</summary>
    public static IEnumerable<string> SettingRuleNames => SettingRules.Select(r => r.Name);

    public static SettingOffDecision DecideSetting(SettingOffFacts f)
    {
        foreach (var rule in SettingRules)
            if (rule.Applies(f)) return new(rule.Write(f), rule.Name);
        return new(null, "");   // unreachable: the last rule always applies
    }

    /// <summary>
    /// True when a plan still holds Core Efficiency's values: the markers, settings only Core
    /// Efficiency sets this way (energy preference 25/58 and efficient aggressive boost), are
    /// there on both AC and DC. A marker an older version wrote differently (energy preference
    /// 50/70 before 0.7.401, listed in <paramref name="earlier"/>) counts too, since a plan that
    /// hasn't been active since the update still holds it. An untouched plan sets nothing of its
    /// own, so it never matches.
    /// </summary>
    public static bool HasCoreEfficiencyValues(
        IEnumerable<(string Guid, int Ac, int Dc)> values,
        IReadOnlyCollection<string> markers,
        Func<string, bool, int?> read,
        IEnumerable<(string Guid, int Ac, int Dc)>? earlier = null)
    {
        int found = 0;
        foreach (var (guid, ac, dc) in values)
        {
            if (!markers.Contains(guid)) continue;
            int? liveAc = read(guid, true), liveDc = read(guid, false);
            bool now   = liveAc == ac && liveDc == dc;
            bool older = earlier?.Any(e => string.Equals(e.Guid, guid, StringComparison.OrdinalIgnoreCase)
                                           && liveAc == e.Ac && liveDc == e.Dc) == true;
            if (!now && !older) return false;
            found++;
        }
        return found > 0 && found == markers.Count;
    }
}

/// <summary>
/// Each plan's own values from before Core Efficiency first wrote to it, by plan and setting.
/// Saved as JSON: { "plan": { "setting": [ac, dc] } }, null meaning unknown (use Windows' default).
/// </summary>
internal static class PlanOriginals
{
    public static Dictionary<string, Dictionary<string, int?[]>> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return New();
        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int?[]>>>(json);
            if (parsed == null) return New();
            var all = New();
            foreach (var (plan, settings) in parsed)
            {
                var copy = new Dictionary<string, int?[]>(StringComparer.OrdinalIgnoreCase);
                foreach (var (setting, pair) in settings ?? new())
                    if (pair is { Length: 2 }) copy[setting] = pair;
                all[plan] = copy;
            }
            return all;
        }
        catch (JsonException) { return New(); }   // unreadable records: treat as none
    }

    public static string Format(Dictionary<string, Dictionary<string, int?[]>> all) =>
        all.Count == 0 ? "" : JsonSerializer.Serialize(all);

    /// <summary>
    /// Reads a plan's values before Core Efficiency's first write. A value already equal to Core
    /// Efficiency's own is kept as unknown (null): an older version may have written it. So is a
    /// value an older version is known to have written (<paramref name="earlier"/>).
    /// </summary>
    public static Dictionary<string, int?[]> Capture(
        IEnumerable<(string Guid, int Ac, int Dc)> values, Func<string, bool, int?> read,
        IEnumerable<(string Guid, int Ac, int Dc)>? earlier = null)
    {
        var older = (earlier ?? Array.Empty<(string Guid, int Ac, int Dc)>()).ToArray();
        var plan  = new Dictionary<string, int?[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (guid, ac, dc) in values)
        {
            int? liveAc = read(guid, true), liveDc = read(guid, false);
            bool olderAc = older.Any(e => string.Equals(e.Guid, guid, StringComparison.OrdinalIgnoreCase) && liveAc == e.Ac);
            bool olderDc = older.Any(e => string.Equals(e.Guid, guid, StringComparison.OrdinalIgnoreCase) && liveDc == e.Dc);
            plan[guid] = new[] { liveAc == ac || olderAc ? null : liveAc, liveDc == dc || olderDc ? null : liveDc };
        }
        return plan;
    }

    private static Dictionary<string, Dictionary<string, int?[]>> New() => new(StringComparer.OrdinalIgnoreCase);
}
