// ════════════════════════════════════════════════════════════════════════════
// TweakRepairRules.cs  ·  System tweaks: keeping a switch the way you chose
// ════════════════════════════════════════════════════════════════════════════
//
// "Block preview updates", "Disable suggestions & nags" and "Disable web search in Start" are put back when
// something outside Systema changes them (a Windows update, a settings page). If that repair
// failed once, the page used to save "off" as your choice, so it never tried again and the switch
// just read off (audit #59). Now your saved choice changes only when you flip the switch, or when
// something else turns the setting on (the switch follows it then). A failed repair waits out
// Auto Pilot's spacing (DashboardViewModel.HealRetryDelay: 30 min, 2 h, 8 h) and the card says why.
//
// FIRST MATCH WINS, and the rule's name is the reason (logged). Pure, so every rule is unit-tested
// (TweakRepairRulesTests). ViewModels/ToolsViewModel.cs gathers the facts and does what they say.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct TweakRepairFacts(
    /// <summary>Your saved choice: the switch on.</summary>
    bool ChosenOn,
    /// <summary>The setting is in effect right now.</summary>
    bool LiveOn,
    /// <summary>The switch is being applied right now.</summary>
    bool Busy,
    /// <summary>No failed repair yet, or the wait after the last one is over.</summary>
    bool RepairDue);

internal enum TweakRepairAction { Nothing, FollowWindows, Wait, Repair }

internal readonly record struct TweakRepairDecision(TweakRepairAction Action, string Rule);

internal static class TweakRepairRules
{
    private sealed record Rule(string Name, Func<TweakRepairFacts, bool> Applies, TweakRepairAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Being changed right now          → nothing (the switch's own apply is running)
    ///   2. As you chose                      → nothing
    ///   3. Something else turned it on       → the switch, and your saved choice, follow it
    ///   4. Putting it back failed recently   → wait, and say why on the card
    ///   5. Changed outside Systema           → put it back
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Being changed right now",         f => f.Busy,                               TweakRepairAction.Nothing),
        new("As you chose",                    f => f.ChosenOn == f.LiveOn,               TweakRepairAction.Nothing),
        new("Something else turned it on",     f => !f.ChosenOn && f.LiveOn,              TweakRepairAction.FollowWindows),
        new("Putting it back failed recently", f => !f.RepairDue,                         TweakRepairAction.Wait),
        new("Changed outside Systema",         _ => true,                                 TweakRepairAction.Repair),
    };

    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static TweakRepairDecision Decide(TweakRepairFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(TweakRepairAction.Nothing, "");   // unreachable: the last rule always applies
    }
}
