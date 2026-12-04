// ════════════════════════════════════════════════════════════════════════════
// BusyAppRules.cs  ·  "Keep busy apps awake": what counts as busy, as ordered rules
// ════════════════════════════════════════════════════════════════════════════
//
// A minimized, hidden or tray app that's still working shouldn't be put to sleep, and one that's
// asleep should wake up: a download in a game launcher, a sync, an upload, an export. The nap
// engine (TaskSleepService, step 4b-2) asks these rules about each such app's WHOLE process tree
// on every check. FIRST MATCH WINS, and the rule's name is the reason. They're pure, so every rule
// is unit-tested (BusyAppRulesTests).
//
// Internet use counts while "Internet usage wakes apps" is on (Systema Engine > Advanced timing &
// caps > Busy apps), from the amount picked there: 32, 64, 128 or 512 KB/s, 512 by default. Both
// are facts the internet rule reads, and the traffic itself is a lazy fact, so with the switch off
// the internet isn't even measured.
//
// It used to be one test: more than 20% of the WHOLE CPU. On a 16-thread processor that's three
// full cores, so a single-threaded export or a download never counted, and an app already capped
// at 1% could never climb back over the line, so a Steam download left in the tray crawled.
//
// RELATED FILES
//   Services/TaskSleepService.cs                — gathers the facts, keeps busy trees awake
//   Services/TaskSleep/NetworkUsageSampler.cs   — how much each process is using the internet
//   ViewModels/TaskSleepViewModel.cs            — the switch and the amount (saved settings)

namespace Systema.Core;

/// <summary>What the busy rules know about one app's process tree.</summary>
internal readonly record struct BusyAppFacts(
    /// <summary>CPU the tree is using, in cores (1.0 = one logical processor flat out).</summary>
    double CoresUsed,
    /// <summary>"Internet usage wakes apps" is on.</summary>
    bool InternetUsageWakes,
    /// <summary>The internet use that counts, in bytes per second (<see cref="BusyAppRules.WakeAtBytesPerSecond"/>).</summary>
    double WakeAtBytesPerSecond,
    /// <summary>Internet traffic the tree is moving, in and out, in bytes per second. Measured only
    /// when the internet rule asks for it.</summary>
    Lazy<double> InternetBytesPerSecond);

internal enum BusyAppAction
{
    /// <summary>Not busy: the normal sleep rules decide.</summary>
    MayNap,
    /// <summary>Busy: kept awake (and woken if it's asleep) until it settles.</summary>
    KeepAwake,
}

internal readonly record struct BusyAppDecision(BusyAppAction Action, string Rule);

internal static class BusyAppRules
{
    /// <summary>The amounts "Wake apps using at least" offers, in KB/s.</summary>
    public static IReadOnlyList<int> WakeAtPresetsKBps { get; } = new[] { 32, 64, 128, 512 };

    /// <summary>
    /// Internet use that counts as work by default: 512 KB/s, about 4 megabits. A download, sync
    /// or upload on a typical connection is far above it; an idle app's background chatter (chat
    /// presence, keep-alives, notifications) is far below it. On a slow connection a download may
    /// never reach it, which is why the lower amounts are there.
    /// </summary>
    public const int DefaultWakeAtKBps = 512;

    /// <summary>A saved amount, as one of the presets. Anything else (a hand-edited value, a
    /// preset that was dropped) is the default.</summary>
    public static int WakeAtKBps(int saved) => WakeAtPresetsKBps.Contains(saved) ? saved : DefaultWakeAtKBps;

    /// <summary>A saved amount in bytes per second, for <see cref="BusyAppFacts.WakeAtBytesPerSecond"/>.</summary>
    public static double WakeAtBytesPerSecond(int savedKBps) => WakeAtKBps(savedKBps) * 1024.0;

    /// <summary>CPU that counts as work: 80% of one core.</summary>
    public const double CoreShare = 0.8;

    private sealed record Rule(string Name, Func<BusyAppFacts, bool> Applies, BusyAppAction Action);

    /// <summary>
    /// FIRST MATCH WINS:
    ///   1. Using the internet          → keep awake (and wake it), while "Internet usage wakes
    ///                                    apps" is on and the tree moves at least the amount picked
    ///   2. Using 80% of a CPU core     → keep awake (and wake it)
    ///   3. Not busy                    → the normal sleep rules decide
    /// Rule 1 reads the switch before the traffic, so with it off the internet is never measured.
    /// </summary>
    private static readonly Rule[] Rules =
    {
        new("Using the internet",      f => f.InternetUsageWakes && f.InternetBytesPerSecond.Value >= f.WakeAtBytesPerSecond, BusyAppAction.KeepAwake),
        new("Using 80% of a CPU core", f => f.CoresUsed >= CoreShare,                                                       BusyAppAction.KeepAwake),
        new("Not busy",                _ => true,                                                                           BusyAppAction.MayNap),
    };

    /// <summary>The rule names, in order (pinned by BusyAppRulesTests).</summary>
    public static IEnumerable<string> RuleNames => Rules.Select(r => r.Name);

    public static BusyAppDecision Decide(BusyAppFacts f)
    {
        foreach (var rule in Rules)
            if (rule.Applies(f)) return new(rule.Action, rule.Name);
        return new(BusyAppAction.MayNap, "");   // unreachable: the last rule always applies
    }

    /// <summary>
    /// The engine samples CPU as a share of the WHOLE machine (100% = every logical processor
    /// flat out). This turns that into cores.
    /// </summary>
    public static double CoresFromPercentOfAll(double percentOfAllProcessors, int logicalProcessors) =>
        percentOfAllProcessors / 100.0 * Math.Max(1, logicalProcessors);
}
