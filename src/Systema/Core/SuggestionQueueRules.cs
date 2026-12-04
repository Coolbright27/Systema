// ════════════════════════════════════════════════════════════════════════════
// SuggestionQueueRules.cs  ·  Which suggestions Home shows, and what it says when there are none
// ════════════════════════════════════════════════════════════════════════════
//
// Turning Auto Pilot on used to empty Home's suggestions, including the ones Auto Pilot never
// applies (Windows' suggestions and nags, web search in Start, Game Bar capture, the NVIDIA and
// Intel GPU settings, the FPS cap), so with Auto Pilot on those were never seen (audit #21). And
// with nothing to show, Home said "Auto Pilot is keeping your PC tuned" even with Auto Pilot off
// (audit #46). FIRST MATCH WINS, and the rule's name is the reason. Pure, so the rules are
// unit-tested (SuggestionQueueRulesTests).
//
// RELATED FILES
//   ViewModels/DashboardViewModel.cs — RebuildRecommendationsFromChecklist asks for every item
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct SuggestionQueueFacts(
    /// <summary>Its check says it's already set.</summary>
    bool IsDone,
    /// <summary>You dismissed it (the Dismissed list on Home brings it back).</summary>
    bool Dismissed,
    /// <summary>One of Auto Pilot's own checklist items, not a suggestion-only extra.</summary>
    bool IsAutoPilotItem,
    /// <summary>Auto Pilot Mode is on.</summary>
    bool AutoPilotOn);

internal readonly record struct SuggestionQueueDecision(bool Show, string Rule);

internal static class SuggestionQueueRules
{
    private sealed record Rule(string Name, Func<SuggestionQueueFacts, bool> Applies, bool Show);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Already done            → hide
    ///   2. You dismissed it        → hide
    ///   3. Auto Pilot handles it   → hide (its own items, while it's on)
    ///   4. Worth suggesting        → show (the extras, with Auto Pilot on or off)
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Already done",          f => f.IsDone,                           false),
        new("You dismissed it",      f => f.Dismissed,                        false),
        new("Auto Pilot handles it", f => f.IsAutoPilotItem && f.AutoPilotOn, false),
        new("Worth suggesting",      _ => true,                               true),
    };

    /// <summary>The rule names, in order (pinned by SuggestionQueueRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static SuggestionQueueDecision Decide(SuggestionQueueFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Show, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }

    /// <summary>What Home says under "You're all set": Auto Pilot only gets the credit when it's on.</summary>
    public static string AllSetText(bool autoPilotOn) => autoPilotOn
        ? "Auto Pilot is keeping your PC tuned. We'll add a suggestion here if something new comes up."
        : "Nothing to suggest right now. We'll add a suggestion here if something new comes up.";
}
