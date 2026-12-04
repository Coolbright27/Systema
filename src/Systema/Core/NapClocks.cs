// ════════════════════════════════════════════════════════════════════════════
// NapClocks.cs  ·  Time the PC spends asleep doesn't count toward any nap
// ════════════════════════════════════════════════════════════════════════════
//
// The nap rules run on clocks: "not used for 3 minutes", "idle for 2 minutes", a 30-second grace
// after you minimize, the next brief wake. They're wall-clock times, so the hours a PC spends
// asleep counted as hours of not using every app. The moment it woke, the engine napped
// everything at once, one process at a time, before you'd touched anything: on the dev PC the log
// showed "Background Nap: firefox — unfocused 612m" straight after a resume, and three brief
// wakes firing together while Windows was still waking up.
//
// Now the engine notices the gap (its passes run every 1 to 2.5 seconds, so a gap of more than
// 30 seconds means it wasn't running, almost always because the PC was asleep) and moves every
// one of those clocks on by the gap. Pure, so it's unit-tested (NapClocksTests).
//
// RELATED FILES
//   Services/TaskSleepService.cs — Tick notices the gap and moves the clocks (MoveNapClocksOn)
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal static class NapClocks
{
    /// <summary>Passes run every 1 to 2.5 seconds; a longer gap than this means the engine wasn't
    /// running, almost always because the PC was asleep or hibernating.</summary>
    public static readonly TimeSpan AwayAfter = TimeSpan.FromSeconds(30);

    /// <summary>How long the engine was away between two passes, or zero for a normal gap (and for a
    /// clock that went backwards).</summary>
    public static TimeSpan Away(DateTime lastPass, DateTime thisPass)
    {
        TimeSpan gap = thisPass - lastPass;
        return gap > AwayAfter ? gap : TimeSpan.Zero;
    }

    /// <summary>A clock moved on by the time away, so that time doesn't count. No clock stays none.</summary>
    public static DateTime? MovedOn(DateTime? clock, TimeSpan away) => clock is { } t ? t + away : null;

    /// <summary>"10 h 12 min", "4 min" or "45 s", for the log.</summary>
    public static string Describe(TimeSpan away) =>
        away.TotalHours >= 1   ? $"{(int)away.TotalHours} h {away.Minutes} min"
      : away.TotalMinutes >= 1 ? $"{(int)away.TotalMinutes} min"
      :                          $"{(int)away.TotalSeconds} s";
}
