// ════════════════════════════════════════════════════════════════════════════
// ForegroundWatcher.cs  ·  Tells the engine the moment a different app comes to the front
// ════════════════════════════════════════════════════════════════════════════
//
// The engine's pass runs once a second while anything is napped. A napped app you clicked
// used to wait for that pass: up to a second at Idle priority, in efficiency mode and under
// its CPU cap, which is exactly when you're waiting for it to open. Windows announces every
// change of the window in front (the "foreground" WinEvent), so this listens for it and the
// engine runs its pass straight away (TaskSleepService.WaitForNextPass). Nothing here decides
// anything: the pass that runs is the normal one, with the normal wake rules (Core/NapRules.cs).
//
// HOW
//   An out-of-context WinEvent hook: Windows posts the event to this class's own thread, so
//   nothing is loaded into other processes, and Systema's own windows are left out. That thread
//   does nothing but pump messages for the hook. The callback only signals the engine.
//
// Related: TaskSleepService.WaitForNextPass, InstantWakeTests.
// ════════════════════════════════════════════════════════════════════════════

using System.Runtime.InteropServices;

namespace Systema.Services.TaskSleep;

internal sealed class ForegroundWatcher : IDisposable
{
    private static readonly LoggerService _log = LoggerService.Instance;

    // ── user32 / kernel32 ─────────────────────────────────────────────────────
    private delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr hwnd, int idObject,
                                       int idChild, uint eventThread, uint eventTime);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module,
                                                 WinEventProc callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint   message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint   time;
        public int    ptX;
        public int    ptY;
        public uint   lPrivate;
    }

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax);

    [DllImport("user32.dll")]
    private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint filterMin, uint filterMax, uint remove);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage(ref MSG msg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint threadId, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    /// <summary>The window in front changed.</summary>
    private const uint ForegroundEvent = 0x0003;
    /// <summary>Delivered on our own thread (out of context: 0), and not for Systema's own windows (2).</summary>
    private const uint HookFlags       = 0x0000 | 0x0002;
    private const uint QuitMessage     = 0x0012;
    private const uint PeekNoRemove    = 0x0000;

    private readonly Action _appInFrontChanged;
    private readonly ManualResetEventSlim _ready = new(false);
    // Kept in a field for as long as the hook exists: Windows calls it from native code, and a
    // delegate the garbage collector has taken would crash Systema the next time you switch apps.
    private readonly WinEventProc _callback;
    private Thread? _thread;
    private volatile uint _threadId;
    private volatile bool _stopRequested;

    public ForegroundWatcher(Action appInFrontChanged)
    {
        _appInFrontChanged = appInFrontChanged;
        _callback = OnForegroundChanged;
    }

    /// <summary>Starts listening. If Windows refuses the hook, the engine keeps its once-a-second
    /// pass, exactly as before, and the log says so once.</summary>
    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(Listen) { IsBackground = true, Name = "TaskSleep-AppInFront" };
        _thread.Start();
        _ready.Wait(2000);   // so Dispose right after Start can always reach the thread
    }

    private void Listen()
    {
        IntPtr hook = IntPtr.Zero;
        try
        {
            PeekMessage(out _, IntPtr.Zero, 0, 0, PeekNoRemove);   // gives this thread its message queue
            _threadId = GetCurrentThreadId();
            hook = SetWinEventHook(ForegroundEvent, ForegroundEvent, IntPtr.Zero, _callback, 0, 0, HookFlags);
            if (hook == IntPtr.Zero)
            {
                _log.Warn("TaskSleepService", "Instant wake unavailable: Windows didn't accept the app-in-front listener, so napped apps wake on the engine's next pass.");
                return;
            }
            _ready.Set();
            if (_stopRequested) return;   // stopped before the hook was in place
            while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("TaskSleepService", $"Instant wake listener stopped: {ex.Message}");
        }
        finally
        {
            if (hook != IntPtr.Zero) UnhookWinEvent(hook);
            _ready.Set();
        }
    }

    private void OnForegroundChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject,
                                     int idChild, uint eventThread, uint eventTime)
    {
        // Never let anything escape into native code: an exception here would end Systema.
        try { _appInFrontChanged(); }
        catch { }
    }

    public void Dispose()
    {
        var t = _thread;
        _thread = null;
        if (t == null) return;
        _stopRequested = true;
        if (_threadId != 0) PostThreadMessage(_threadId, QuitMessage, IntPtr.Zero, IntPtr.Zero);
        t.Join(2000);
        // _ready is left for the collector: the listening thread may still set it if the join timed
        // out, and a disposed event would throw on that thread.
    }
}
