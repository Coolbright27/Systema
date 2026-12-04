// ════════════════════════════════════════════════════════════════════════════
// WatchdogRules.cs  ·  "Keep Systema running": what an Exit and the next start do
// ════════════════════════════════════════════════════════════════════════════
//
// #76  With "Keep Systema running" on, the watchdog task started Systema again within 5 minutes
//      of you choosing Exit from the tray. Now Exit pauses the task (it stays installed, and how
//      it works doesn't change: its trigger and command are never touched), so Systema stays
//      closed until it next starts: you open it, or it starts with Windows. That start switches
//      the watchdog back on. A crash never comes through Exit, so a crash is still restarted.
//
// FIRST MATCH WINS, and the rule's name is the reason. Pure, so every rule is unit-tested
// (WatchdogRulesTests). Services/WatchdogService.cs gathers the facts and acts.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal readonly record struct WatchdogFacts(
    /// <summary>"Keep Systema running" is on in Systema's settings.</summary>
    bool KeepRunningOn,
    /// <summary>The "Systema Watchdog" task is in Task Scheduler.</summary>
    bool TaskInstalled,
    /// <summary>Windows will run it: installed and switched on.</summary>
    bool TaskEnabled,
    /// <summary>Systema switched it off itself at your last Exit (SettingsService.WatchdogPausedByExit).</summary>
    bool PausedByExit);

internal enum WatchdogAction { Leave, Pause, Resume, Reinstall }

internal readonly record struct WatchdogDecision(WatchdogAction Action, string Rule);

internal static class WatchdogRules
{
    private sealed record Rule(string Name, Func<WatchdogFacts, bool> Applies, WatchdogAction Action);

    // ── When you choose Exit from the tray ───────────────────────────────────

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. There's no watchdog task                  → nothing to pause
    ///   2. It's already switched off                 → leave it (you, or someone else, did that,
    ///                                                  so the next start won't switch it on)
    ///   3. You chose Exit                            → pause it until Systema next starts
    /// </summary>
    private static readonly Rule[] ExitRules =
    {
        new("There's no watchdog task",  f => !f.TaskInstalled, WatchdogAction.Leave),
        new("It's already switched off", f => !f.TaskEnabled,   WatchdogAction.Leave),
        new("You chose Exit",            _ => true,             WatchdogAction.Pause),
    };

    public static IEnumerable<string> ExitRuleNames => ExitRules.Select(r => r.Name);

    public static WatchdogDecision AtExit(WatchdogFacts f) => Decide(ExitRules, f);

    // ── When Systema starts ──────────────────────────────────────────────────

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. "Keep Systema running" is off              → leave Task Scheduler alone
    ///   2. The watchdog task is missing               → put it back (an update or a Windows
    ///                                                   reset can wipe it)
    ///   3. Systema paused it when you chose Exit      → switch it back on
    ///   4. Nothing to change                          → leave it (a task switched off by anyone
    ///                                                   else stays off)
    /// </summary>
    private static readonly Rule[] StartRules =
    {
        new("Keep Systema running is off",             f => !f.KeepRunningOn,                     WatchdogAction.Leave),
        new("The watchdog task is missing",            f => !f.TaskInstalled,                     WatchdogAction.Reinstall),
        new("Systema paused it when you chose Exit",   f => f.PausedByExit && !f.TaskEnabled,     WatchdogAction.Resume),
        new("Nothing to change",                       _ => true,                                 WatchdogAction.Leave),
    };

    public static IEnumerable<string> StartRuleNames => StartRules.Select(r => r.Name);

    public static WatchdogDecision AtStart(WatchdogFacts f) => Decide(StartRules, f);

    private static WatchdogDecision Decide(Rule[] rules, WatchdogFacts f)
    {
        foreach (var rule in rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(WatchdogAction.Leave, "");   // unreachable: the last rule always applies
    }
}
