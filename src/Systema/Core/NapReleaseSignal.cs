// ════════════════════════════════════════════════════════════════════════════
// NapReleaseSignal.cs  ·  "Lift your caps before I stop you"
// ════════════════════════════════════════════════════════════════════════════
//
// The nap engine caps background apps with Job Objects. A cap outlives Systema:
// if Systema is killed (not closed), every capped app stays at ~1% CPU until it
// restarts, because the job's handle dies with Systema and nothing can reach the
// cap again (proven, see NapJournal). Several paths killed Systema outright: the
// crash guard's restart of a hung window, a fresh launch taking over from an
// unresponsive copy, and Systema installing over a running copy.
//
// Now the running Systema listens on a named event, on its own thread (so a hung
// window doesn't matter), and anything about to kill it asks first and waits a
// few seconds: the engine lifts every cap and restores every app, then says so.
// Session-local names: the copy to ask is always in this sign-in session.
//
// RELATED FILES
//   App.xaml.cs                  — starts the listener (UI mode)
//   Core/CrashGuard.cs           — asks before its self-restart
//   Services/HeartbeatService.cs — asks before killing an unresponsive copy
//   Services/SelfInstallService.cs — asks before replacing a running copy
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal static class NapReleaseSignal
{
    // The real names. Tests use their own prefix, so a test run can never make the copy of Systema
    // running on that PC release its caps.
    private const string DefaultPrefix = @"Local\Systema.ReleaseNaps";

    private static int _listening;
    private static readonly List<EventWaitHandle> KeepAlive = new();   // handles live as long as the process

    /// <summary>
    /// The running copy: waits for a request on its own background thread and runs
    /// <paramref name="release"/> (lift caps, restore apps) when one comes, then signals that it's
    /// done. Call once. Never throws.
    /// </summary>
    internal static void Listen(Action release)
    {
        if (Interlocked.Exchange(ref _listening, 1) == 1) return;
        ListenOn(DefaultPrefix, release);
    }

    /// <summary>
    /// For anything about to kill a running Systema (including the crash guard inside the same
    /// process): asks it to lift its caps first and waits up to <paramref name="timeout"/>. True when
    /// it confirmed. False when no copy is listening (none running, or a version without this),
    /// or it didn't answer in time; the caller then proceeds as before.
    /// </summary>
    internal static bool RequestAndWait(TimeSpan timeout) => RequestAndWait(DefaultPrefix, timeout);

    /// <summary>The listener on a given name prefix. Returns false if it couldn't start.</summary>
    internal static bool ListenOn(string prefix, Action release)
    {
        try
        {
            var request  = new EventWaitHandle(false, EventResetMode.AutoReset,   prefix + ".Request");
            var released = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".Released");
            lock (KeepAlive) { KeepAlive.Add(request); KeepAlive.Add(released); }

            var listener = new Thread(() =>
            {
                while (true)
                {
                    try { request.WaitOne(); } catch { return; }
                    try { release(); } catch { /* best effort: the requester still proceeds */ }
                    try { released.Set(); } catch { }
                }
            })
            {
                IsBackground = true,
                Name         = "Systema-NapRelease",
                Priority     = ThreadPriority.AboveNormal,   // must run even when the UI thread is wedged
            };
            listener.Start();
            return true;
        }
        catch { return false; }   // without the listener, killers just proceed as before
    }

    /// <summary>The request on a given name prefix.</summary>
    internal static bool RequestAndWait(string prefix, TimeSpan timeout)
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(prefix + ".Request", out var request)) return false;
            using (request)
            {
                EventWaitHandle.TryOpenExisting(prefix + ".Released", out var released);
                using (released)
                {
                    released?.Reset();
                    request.Set();
                    return released?.WaitOne(timeout) ?? false;
                }
            }
        }
        catch { return false; }
    }
}
