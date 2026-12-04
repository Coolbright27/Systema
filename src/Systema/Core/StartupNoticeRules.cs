// ════════════════════════════════════════════════════════════════════════════
// StartupNoticeRules.cs  ·  Whether a start says "Running in the background"
// ════════════════════════════════════════════════════════════════════════════
//
// A silent start (with Windows, or the hang auto-restart) used to pop "Running in the background.
// Double-click to open." every single time, so every boot showed it and Windows 11 kept each one
// in the notification centre (audit #67). It's there to tell a new user where Systema went when
// no window opened, which only needs saying once. FIRST MATCH WINS, and the rule's name is the
// reason. Pure, so every rule is unit-tested (StartupNoticeRulesTests).
//
// RELATED FILES
//   App.xaml.cs                — decides at startup, shows it, remembers it was shown
//   Services/SettingsService.cs — BackgroundNoticeShown
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct StartupNoticeFacts(
    /// <summary>Started without a window (--silent / --autostart).</summary>
    bool SilentStart,
    /// <summary>The notice has been shown on this PC before.</summary>
    bool ShownBefore);

internal readonly record struct StartupNoticeDecision(bool Show, string Rule);

internal static class StartupNoticeRules
{
    private sealed record Rule(string Name, Func<StartupNoticeFacts, bool> Applies, bool Show);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. The window opens               → no notice (you can see Systema)
    ///   2. Already said once              → no notice
    ///   3. First start in the background  → show it
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("The window opens",              f => !f.SilentStart, false),
        new("Already said once",             f => f.ShownBefore,  false),
        new("First start in the background", _ => true,           true),
    };

    /// <summary>The rule names, in order (pinned by StartupNoticeRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static StartupNoticeDecision Decide(StartupNoticeFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Show, rule.Name);
        return new(false, "");   // unreachable: the last rule always applies
    }
}
