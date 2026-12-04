// ════════════════════════════════════════════════════════════════════════════
// StatusLineRules.cs  ·  How long a page's status line keeps a message
// ════════════════════════════════════════════════════════════════════════════
//
// The line at the bottom of Home, Memory & startup, Game Booster and App cleanup ("Applied: ...",
// "Couldn't ...", "Removing ..."). Each page refreshes about once a second, and every refresh
// used to blank the line or write its own idle text over it, so a result, and worse a failure,
// was gone before anyone could read it (audit #19). Now a refresh asks these rules first.
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (StatusLineRulesTests). StatusLine below is the small bit of state each page keeps for them.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal enum StatusKind
{
    /// <summary>The page's own text, or nothing ("No games detected.").</summary>
    Idle,
    /// <summary>Something still running ("Removing Clipchamp...").</summary>
    Working,
    /// <summary>What an action did ("Applied: ...").</summary>
    Done,
    /// <summary>Something that failed ("Couldn't ...").</summary>
    Problem,
}

/// <summary>What the line is showing, and for how long.</summary>
internal readonly record struct StatusFacts(StatusKind Showing, TimeSpan ShownFor);

internal readonly record struct StatusDecision(bool RefreshMayReplace, string Rule);

internal static class StatusLineRules
{
    /// <summary>How long a result stays before the page's own text comes back.</summary>
    public static readonly TimeSpan DoneStays    = TimeSpan.FromSeconds(15);
    /// <summary>A failure stays longer: it's the one message that must be read.</summary>
    public static readonly TimeSpan ProblemStays = TimeSpan.FromMinutes(1);
    /// <summary>A step that never reported back doesn't hold the line forever.</summary>
    public static readonly TimeSpan WorkingStays = TimeSpan.FromMinutes(15);

    private sealed record Rule(string Name, Func<StatusFacts, bool> Applies, bool RefreshMayReplace);

    /// <summary>
    /// FIRST MATCH WINS: may the page's own refresh replace what the line shows?
    ///   1. Nothing to keep              → yes (it's the page's own text)
    ///   2. Still working                → no, until 15 minutes (the work replaces it when it ends)
    ///   3. A problem not read yet       → no, for a minute
    ///   4. A result not read yet        → no, for 15 seconds
    ///   5. Shown long enough            → yes
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Nothing to keep",         f => f.Showing == StatusKind.Idle,                                  true),
        new("Still working",           f => f.Showing == StatusKind.Working && f.ShownFor < WorkingStays,  false),
        new("A problem not read yet",  f => f.Showing == StatusKind.Problem && f.ShownFor < ProblemStays,  false),
        new("A result not read yet",   f => f.Showing == StatusKind.Done    && f.ShownFor < DoneStays,     false),
        new("Shown long enough",       _ => true,                                                          true),
    };

    /// <summary>The rule names, in order (pinned by StatusLineRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static StatusDecision Decide(StatusFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.RefreshMayReplace, rule.Name);
        return new(true, "");   // unreachable: the last rule always applies
    }
}

/// <summary>
/// What a page's status line is showing and since when, for <see cref="StatusLineRules"/>. A page
/// calls <see cref="Shown"/> whenever it writes the line, and asks <see cref="RefreshMayReplace"/>
/// before its refresh writes its own text.
/// </summary>
internal sealed class StatusLine
{
    private readonly Func<long> _nowMs;
    private StatusKind _kind = StatusKind.Idle;
    private long _since;

    /// <param name="nowMs">A millisecond clock; tests pass their own.</param>
    public StatusLine(Func<long>? nowMs = null)
    {
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _since = _nowMs();
    }

    /// <summary>What the line shows now.</summary>
    public StatusKind Showing => _kind;

    /// <summary>Records that the line now shows a message of this kind.</summary>
    public void Shown(StatusKind kind)
    {
        _kind  = kind;
        _since = _nowMs();
    }

    /// <summary>True when the page's own refresh may write over what the line shows.</summary>
    public bool RefreshMayReplace() =>
        StatusLineRules.Decide(new StatusFacts(_kind, TimeSpan.FromMilliseconds(Math.Max(0, _nowMs() - _since)))).RefreshMayReplace;
}
