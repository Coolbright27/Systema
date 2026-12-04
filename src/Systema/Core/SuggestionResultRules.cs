// ════════════════════════════════════════════════════════════════════════════
// SuggestionResultRules.cs  ·  What Home says after you apply a suggestion
// ════════════════════════════════════════════════════════════════════════════
//
// Home said "Applied: ..." after every click, even when the change failed or didn't stick, and a
// failure only went to the log (audit #20). Now the suggestion's own check runs again after the
// apply (the same check that put it in the list), and these rules decide what Home says. One that
// didn't stick comes back into the list by itself, because that check still reads "not done".
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (SuggestionResultRulesTests).
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct SuggestionFacts(
    /// <summary>The apply threw, with this message (null when it didn't).</summary>
    string? Error,
    /// <summary>The suggestion's own check after the apply: done, not done, or null when it
    /// couldn't be checked.</summary>
    bool? DoneNow);

internal enum SuggestionOutcome { Applied, NotApplied, Unconfirmed }

internal readonly record struct SuggestionDecision(SuggestionOutcome Outcome, string Rule);

internal static class SuggestionResultRules
{
    private sealed record Rule(string Name, Func<SuggestionFacts, bool> Applies, SuggestionOutcome Outcome);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. The change failed       → not applied (the error is shown)
    ///   2. It's in place now       → applied
    ///   3. It didn't stick         → not applied (it stays in the suggestions)
    ///   4. Couldn't check it       → applied, but unconfirmed
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("The change failed", f => f.Error != null,   SuggestionOutcome.NotApplied),
        new("It's in place now", f => f.DoneNow == true,  SuggestionOutcome.Applied),
        new("It didn't stick",   f => f.DoneNow == false, SuggestionOutcome.NotApplied),
        new("Couldn't check it", _ => true,               SuggestionOutcome.Unconfirmed),
    };

    /// <summary>The rule names, in order (pinned by SuggestionResultRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static SuggestionDecision Decide(SuggestionFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Outcome, rule.Name);
        return new(SuggestionOutcome.Unconfirmed, "");   // unreachable: the last rule always applies
    }

    /// <summary>The status line Home shows for a decision, and how long it stays (StatusLineRules).</summary>
    public static (string Text, StatusKind Kind) Message(SuggestionDecision d, string title, string? error) => d.Outcome switch
    {
        SuggestionOutcome.Applied     => ($"Applied: {title}", StatusKind.Done),
        SuggestionOutcome.Unconfirmed => ($"Applied: {title}. Systema couldn't check that it worked.", StatusKind.Done),
        _ when error != null          => ($"Couldn't apply \"{title}\": {error}", StatusKind.Problem),
        _                             => ($"Couldn't apply \"{title}\". It's still not set, so it stays in your suggestions.", StatusKind.Problem),
    };
}
