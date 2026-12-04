// ════════════════════════════════════════════════════════════════════════════
// PowerSourceRules.cs  ·  Which power plan a battery mode wants, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// With a battery mode on (Power tab: Balanced no turbo, Max life, Performance), Systema switches
// the plan when you unplug and puts your own plan back when you plug in. VisualViewModel asks
// these rules what to do whenever that could need doing: Windows reporting a power change, waking
// from sleep, Systema starting, a game boost ending, and a battery mode being picked or turned
// off. FIRST MATCH WINS, and the rule's name is the reason. They're pure, so every rule is
// unit-tested (PowerSourceRulesTests).
//
// What the rules compare is the power source against whether the battery mode's plan is the one
// in effect (recorded in settings), not one power report against the last. Windows reports a power
// change for every charge level tick and for a charging pause too, and the handler used to act on
// every one of them. It also stood aside for any game boost, even one that never touched the plan,
// and a Manual Boost runs for hours: plugging in left Power Saver on all that time. A boost that did
// switch the plan put back the plan from before the boost when it ended, which was Power Saver too.
// Now only a boost that holds the plan is waited for, only when plugging in, and when it ends
// VisualViewModel takes "the battery plan is in effect" back to what it was when the boost took the
// plan (that's what the boost puts back) and decides again.
//
// RELATED FILES
//   ViewModels/VisualViewModel.cs  — gathers the facts and does what the rules decide
//   Core/BoostedGameRegistry.cs    — whether a game boost holds the plan, and when its session ends

namespace Systema.Core;

/// <summary>What the power source rules know.</summary>
internal readonly record struct PowerSourceFacts(
    /// <summary>"" when no battery mode is on, else "balanced", "max" or "performance".</summary>
    string BatteryMode,
    bool OnBattery,
    /// <summary>The plan in effect is the battery mode's: Systema switched to it on battery and
    /// hasn't put the plugged-in plan back yet.</summary>
    bool BatteryPlanInEffect,
    /// <summary>Performance Mode is on: High Performance whenever plugged in.</summary>
    bool PerformanceMode,
    /// <summary>A game boost switched the plan for its session (Game Boost's High Performance
    /// power plan option). It puts back the plan it found when the session ends.</summary>
    bool BoostHoldsThePlan);

internal enum PowerSourceAction
{
    /// <summary>Nothing to do.</summary>
    Nothing,
    /// <summary>Plugged in while a game boost holds the plan: decide again when its session ends.</summary>
    WaitForBoost,
    /// <summary>The battery mode's plan (and its CPU cap).</summary>
    BatteryPlan,
    /// <summary>High Performance (Performance Mode, plugged in).</summary>
    HighPerformance,
    /// <summary>The plan from before the battery mode took over.</summary>
    PlanBefore,
}

internal readonly record struct PowerSourceDecision(PowerSourceAction Action, string Rule);

internal static class PowerSourceRules
{
    private sealed record Rule(string Name, Func<PowerSourceFacts, bool> Applies, PowerSourceAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. No battery mode                    → nothing (none of its plan is in effect)
    ///   2. The plan already fits              → nothing (battery plan on battery, yours plugged in)
    ///   3. A game boost holds the plan        → plugged in: decide again when the boost ends
    ///   4. Unplugged                          → the battery mode's plan
    ///   5. Plugged in with Performance Mode   → High Performance
    ///   6. Back to your own plan              → the plan from before (plugged in, or the mode was turned off)
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("No battery mode",                  f => f.BatteryMode.Length == 0 && !f.BatteryPlanInEffect, PowerSourceAction.Nothing),
        new("The plan already fits",            f => f.BatteryMode.Length > 0 && f.BatteryPlanInEffect == f.OnBattery, PowerSourceAction.Nothing),
        // Only a boost that switched the plan itself. One that didn't (the option is off, or it's a
        // Manual Boost without it) has nothing to protect, and standing aside for it left Power
        // Saver on. Only plugged in: High Performance is fine on AC until the boost ends, but
        // unplugging puts the battery mode on straight away, as it always has, or a Manual Boost
        // would run High Performance on battery for hours.
        new("A game boost holds the plan",      f => f.BoostHoldsThePlan && !f.OnBattery,                PowerSourceAction.WaitForBoost),
        new("Unplugged",                        f => f.BatteryMode.Length > 0 && f.OnBattery,            PowerSourceAction.BatteryPlan),
        new("Plugged in with Performance Mode", f => !f.OnBattery && f.PerformanceMode,                  PowerSourceAction.HighPerformance),
        // Plugged in; or the battery mode was turned off (or reset) while its plan was in effect.
        new("Back to your own plan",            _ => true,                                               PowerSourceAction.PlanBefore),
    };

    /// <summary>The rule names, in order (pinned by PowerSourceRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static PowerSourceDecision Decide(PowerSourceFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(PowerSourceAction.Nothing, "");   // unreachable: the last rule always applies
    }

    /// <summary>Windows' Power Saver, as PowerPlanService.GetActivePlan names it in every language.</summary>
    public const string PowerSaverPlan = "Power Saver";

    /// <summary>
    /// The plan to put back on plug-in, recorded when a battery mode is picked. Plugged in with none
    /// of Systema's battery plan in effect, the plan running is yours. Otherwise what's running is
    /// the battery plan, so the one recorded before is kept; with none, it's never Power Saver,
    /// which picking or re-picking Max life on battery used to record as your plugged-in plan.
    /// </summary>
    public static string PlanToRecord(bool onBattery, bool batteryPlanInEffect, string activePlan, string recorded)
    {
        if (!onBattery && !batteryPlanInEffect) return activePlan;
        if (!string.IsNullOrEmpty(recorded))    return recorded;
        return activePlan.Equals(PowerSaverPlan, StringComparison.OrdinalIgnoreCase) ? "Balanced" : activePlan;
    }

    /// <summary>
    /// The first start after upgrading, before anything recorded whether the battery plan is in
    /// effect: is Max life's Power Saver still on while plugged in? Older versions left it on when you
    /// plugged in during a game boost, or while Systema wasn't running. Only Max life is clear-cut:
    /// its plan is Power Saver, which isn't your plugged-in plan unless that's the plan recorded for
    /// plug-in. Anything else is left as it is.
    /// </summary>
    public static bool LeftOnByAnOlderVersion(string batteryMode, bool onBattery, string activePlan, string recorded) =>
        batteryMode == "max" && !onBattery
        && activePlan.Equals(PowerSaverPlan, StringComparison.OrdinalIgnoreCase)
        && !recorded.Equals(PowerSaverPlan, StringComparison.OrdinalIgnoreCase);
}
