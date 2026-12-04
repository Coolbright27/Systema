// ════════════════════════════════════════════════════════════════════════════
// OwnProcessPriority.cs  ·  The one place that sets Systema's own CPU priority
// ════════════════════════════════════════════════════════════════════════════
//
// Two parts of the app used to fight over this. Ghost Mode dropped Systema to Idle
// when the window was hidden, and the Systema Engine put it back to Above Normal
// (and pinned it to the P-cores on hybrid CPUs) on every tick, a second or two
// later. So with the engine on, all of Systema (UI, polling, WMI) ran above normal
// apps and on the same fast cores a game wants, while the log claimed Idle.
//
// One policy now, owned here:
//   window open                      → Normal
//   hidden, Systema Engine running   → Normal. The engine thread itself runs Above
//                                      Normal (TaskSleepService), so it still reacts
//                                      ahead of normal apps; nothing else does.
//   hidden, engine off               → Idle (Ghost Mode, as designed)
//   boost work in progress           → Normal for its duration (Borrow)
// Nothing pins Systema to particular cores: Windows' own scheduler places it.
//
// RELATED FILES
//   Services/TrayService.cs        — Ghost Mode enter/exit and BorrowNormalPriority
//   Services/TaskSleepService.cs   — tells this when the engine starts and stops
// ════════════════════════════════════════════════════════════════════════════

using System.Runtime.InteropServices;

namespace Systema.Core;

internal static class OwnProcessPriority
{
    internal const uint IDLE_PRIORITY_CLASS   = 0x00000040;
    internal const uint NORMAL_PRIORITY_CLASS = 0x00000020;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPriorityClass(IntPtr hProcess, uint dwPriorityClass);

    private static readonly object Gate = new();
    private static bool _hidden;
    private static bool _engineRunning;
    private static int  _borrows;

    /// <summary>The priority class for a given state. Pure, so the policy is testable.</summary>
    internal static uint Desired(bool hidden, bool engineRunning, int borrows) =>
        hidden && !engineRunning && borrows <= 0 ? IDLE_PRIORITY_CLASS : NORMAL_PRIORITY_CLASS;

    /// <summary>True when the current state puts Systema at Idle (for Ghost Mode's log line).</summary>
    internal static bool IsIdle
    {
        get { lock (Gate) return Desired(_hidden, _engineRunning, _borrows) == IDLE_PRIORITY_CLASS; }
    }

    /// <summary>The window was hidden to the tray (true) or shown again (false).</summary>
    internal static void SetHidden(bool hidden)
    {
        lock (Gate) { _hidden = hidden; Apply(); }
    }

    /// <summary>The Systema Engine's monitor started (true) or stopped (false).</summary>
    internal static void SetEngineRunning(bool running)
    {
        lock (Gate) { _engineRunning = running; Apply(); }
    }

    /// <summary>
    /// Normal priority until the returned handle is disposed, whatever the state. For work that
    /// has to finish promptly on a busy machine (applying or ending a game boost). Refcounted.
    /// </summary>
    internal static IDisposable Borrow()
    {
        lock (Gate) { _borrows++; Apply(); }
        return new Borrowed();
    }

    private static void Release()
    {
        lock (Gate) { if (_borrows > 0) _borrows--; Apply(); }
    }

    // Under Gate. Setting one's OWN priority class is a benign, unelevated call.
    private static void Apply()
    {
        try { SetPriorityClass(GetCurrentProcess(), Desired(_hidden, _engineRunning, _borrows)); }
        catch { /* priority is an optimisation; never fail a caller over it */ }
    }

    private sealed class Borrowed : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Release();
        }
    }
}
