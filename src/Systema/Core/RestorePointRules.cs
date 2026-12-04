// ════════════════════════════════════════════════════════════════════════════
// RestorePointRules.cs  ·  What really happened when Systema asked for a restore point
// ════════════════════════════════════════════════════════════════════════════
//
// Windows makes at most one restore point a day. When one already exists from the last 24
// hours, asking for another still returns "success", but nothing new is made. Systema took
// that success at its word, so App cleanup, Services and the restore point manager said
// "created" when nothing was (audit #42). Now the list is read before and after asking, and
// these rules say what happened.
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (RestorePointRulesTests).
//
// RELATED FILES
//   Services/RestorePointService.cs   — asks Windows, reads the list, and words the result
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>A restore point as the list shows it: its number and when it was made.</summary>
internal readonly record struct RestorePointStamp(int Sequence, DateTime CreatedAt);

internal readonly record struct RestorePointFacts(
    /// <summary>What Windows answered when asked to make one (0 = yes).</summary>
    int ReturnValue,
    /// <summary>The newest restore point before asking, null when there was none (or the list
    /// couldn't be read).</summary>
    RestorePointStamp? NewestBefore,
    /// <summary>The newest restore point after asking.</summary>
    RestorePointStamp? NewestAfter,
    DateTime Now);

internal enum RestorePointOutcome
{
    /// <summary>A new restore point is there.</summary>
    Created,
    /// <summary>Windows skipped it because it made one in the last 24 hours.</summary>
    AlreadyOneToday,
    /// <summary>Windows said yes, but nothing new is there.</summary>
    NotMade,
    /// <summary>Windows said no (System Protection off, no disk space...).</summary>
    Refused,
}

internal readonly record struct RestorePointDecision(RestorePointOutcome Outcome, string Rule);

internal static class RestorePointRules
{
    /// <summary>Windows' own limit: one restore point per 24 hours (SystemRestorePointCreationFrequency).</summary>
    public static readonly TimeSpan WindowsDailyLimit = TimeSpan.FromHours(24);

    private sealed record Rule(string Name, Func<RestorePointFacts, bool> Applies, RestorePointOutcome Outcome);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Windows refused                          → refused (its reason is shown)
    ///   2. A new one is there                       → created
    ///   3. Windows made one in the last 24 hours    → not made again (that one still works)
    ///   4. Nothing new was made                     → not made
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Windows refused",                       f => f.ReturnValue != 0,  RestorePointOutcome.Refused),
        new("A new one is there",                    IsNew,                    RestorePointOutcome.Created),
        new("Windows made one in the last 24 hours", MadeOneToday,             RestorePointOutcome.AlreadyOneToday),
        new("Nothing new was made",                  _ => true,                RestorePointOutcome.NotMade),
    };

    private static bool IsNew(RestorePointFacts f) =>
        f.NewestAfter is { } after && (f.NewestBefore is not { } before || after.Sequence > before.Sequence);

    private static bool MadeOneToday(RestorePointFacts f) =>
        f.NewestAfter is { } after && f.Now - after.CreatedAt < WindowsDailyLimit;

    /// <summary>The rule names, in order (pinned by RestorePointRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static RestorePointDecision Decide(RestorePointFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Outcome, rule.Name);
        return new(RestorePointOutcome.NotMade, "");   // unreachable: the last rule always applies
    }

    /// <summary>"9:14 AM" today, "yesterday at 10:02 PM" otherwise, in the PC's own time format
    /// (24-hour where that's the custom), for the honest message.</summary>
    public static string When(DateTime createdAt, DateTime now) =>
        createdAt.Date == now.Date ? createdAt.ToString("t") : $"yesterday at {createdAt:t}";
}
