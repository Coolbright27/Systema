// ════════════════════════════════════════════════════════════════════════════
// MemoryTrimRules.cs  ·  Memory is trimmed only when it's running low
// ════════════════════════════════════════════════════════════════════════════
//
// Trimming an app pushes its memory out to the standby list, where Windows can compress it or
// hand it to another app. That only helps when memory is actually running low: Windows already
// gives free and standby memory to whoever asks, and the trimmed app has to pull its memory back
// before it can do anything, so it comes back slower. On the dev PC (22 of 32 GB free) both of
// Systema's trims ran all the time: over a hundred apps at every game start, and every app that
// napped. Now each asks these rules first, with its own line, Task Manager's "In use" figure:
//
//   Game Boost's trim at a game start (0.7.398):  more than 80% in use. Memory short enough that
//                                                 the game could be kept waiting.
//   Napped apps (0.7.399):                        more than 70% in use ("lowish"). A napped app's
//                                                 memory is the cheapest to give back, so it goes
//                                                 a little earlier, and keeps going until use falls
//                                                 back under 65%, so it doesn't flip at the line.
//
//   Rules, FIRST MATCH WINS:
//     1. Memory use couldn't be read  → leave it (unknown = leave the system alone)
//     2. Memory is running low        → trim       (in use above the line)
//     3. Memory is still low          → trim       (already trimming, and not yet 5 points under)
//     4. Enough memory free           → leave it
//
// Pure, so it's unit-tested (GameStartRulesTests, NapMemoryTrimTests). The cards name the same lines.
//
// RELATED FILES
//   Services/GameBoosterService.cs — the trim at a game start (ApplyBoostOptions)
//   Services/TaskSleepService.cs   — napped apps (UpdateNapTrimState, TryThrottle, the 4f sweep)
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

/// <summary>
/// Windows' memory load (the percent of physical memory in use, 0 when it couldn't be read), the
/// line above which to trim, and whether trimming is already on (only napped apps keep that state).
/// </summary>
internal readonly record struct MemoryTrimFacts(int InUsePercent, int TrimAbovePercent, bool TrimmingNow = false);

internal readonly record struct MemoryTrimDecision(bool Trim, string Rule);

internal static class MemoryTrimRules
{
    /// <summary>Game Boost trims background apps at a game start only above this (under 20% free).</summary>
    public const int GameStartTrimAbovePercent = 80;

    /// <summary>Napped apps are trimmed only above this (under 30% free).</summary>
    public const int NapTrimAbovePercent = 70;

    /// <summary>Once trimming, it carries on until use is this many points under the line.</summary>
    public const int StopBelowMargin = 5;

    private sealed record Rule(string Name, Func<MemoryTrimFacts, bool> Applies, bool Trim);

    private static readonly Rule[] Rules =
    {
        new("Memory use couldn't be read", f => f.InUsePercent <= 0,                                              false),
        new("Memory is running low",       f => f.InUsePercent > f.TrimAbovePercent,                              true),
        new("Memory is still low",         f => f.TrimmingNow && f.InUsePercent > f.TrimAbovePercent - StopBelowMargin, true),
        new("Enough memory free",          _ => true,                                                             false),
    };

    /// <summary>The rule names, in order (pinned by the tests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static MemoryTrimDecision Decide(MemoryTrimFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Trim, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }
}
