// ════════════════════════════════════════════════════════════════════════════
// BoostedGameRegistry.cs  ·  "A game boost session is running"
// ════════════════════════════════════════════════════════════════════════════
//
// So other features don't undo a boost's work mid-session. Today that means the power plan:
// VisualViewModel's AC-transition handler used to restore the pre-optimization plan while a game
// was running, which quietly cancelled the High Performance switch eight seconds into a session.
//
// It has to be the plan the BOOST holds, not just "a session is running". The handler stood aside
// for every session, including Manual Boosts and boosts with the High Performance option off,
// which never touch the plan: plugging in then left a battery mode's Power Saver on for as long as
// the boost ran (a Manual Boost runs for hours). Now it waits only while HoldsPowerPlan, and
// decides again on SessionEnded, after the boost has put its own plan back (PowerSourceRules).
//
// HISTORY — this file used to track which PIDs Game Booster "owned", because Game Booster
// raised the game process's CPU, I/O, GPU and memory priority and needed the engine to keep
// off it. That whole feature was removed in v0.7.282: anti-cheat treats external manipulation
// of a protected game as tampering, and Fortnite (EAC), BeamNG and Roblox all force-closed.
// Systema no longer touches game processes at all, so there is nothing to own — only a session
// to announce.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

public static class BoostedGameRegistry
{
    /// <summary>
    /// True from the moment a boost session starts to the moment it ends. Read by features that
    /// would otherwise reverse something the boost set up while the user is still playing.
    /// </summary>
    public static volatile bool SessionActive;

    /// <summary>
    /// True while a boost session has switched the power plan (Game Boost's High Performance power
    /// plan option), until it puts its own plan back. Power-source changes wait for it.
    /// </summary>
    public static volatile bool HoldsPowerPlan;

    /// <summary>Raised once a boost session has ended and put back what it changed. Any thread;
    /// handlers must not block.</summary>
    public static event Action? SessionEnded;

    // The game processes "Raise game priority" (Services/GamePriorityService.cs) has raised. Launch
    // Boost leaves them alone: its 40-second restore would drag the game back to Normal mid-boost,
    // and its GPU Realtime must never stay on a game (the game gets High, never Realtime).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, byte> _raisedGamePids = new();

    /// <summary>True while "Raise game priority" owns this process's priority.</summary>
    public static bool IsRaisedGame(int pid) => _raisedGamePids.ContainsKey(pid);

    internal static void MarkRaisedGame(int pid) => _raisedGamePids[pid] = 0;

    /// <summary>One raised process let go mid-boost (it closed, or raising it failed).</summary>
    internal static void UnmarkRaisedGame(int pid) => _raisedGamePids.TryRemove(pid, out _);

    internal static void ClearRaisedGames() => _raisedGamePids.Clear();

    internal static void RaiseSessionEnded()
    {
        try { SessionEnded?.Invoke(); }
        catch (Exception ex) { Systema.Services.LoggerService.Instance.Warn("BoostedGameRegistry", $"A session-ended handler failed: {ex.Message}"); }
    }
}
