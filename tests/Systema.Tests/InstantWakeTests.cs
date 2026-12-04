// InstantWakeTests.cs
//
// 0.7.395  A napped app you clicked woke on the engine's next pass, up to a second later, and sat
//          at Idle priority, in efficiency mode and under its CPU cap until then. A comment said
//          "event-driven fast paths" already handled it; there were none. Now a change of the app
//          in front runs the pass straight away (TaskSleep/ForegroundWatcher.cs). The wake rules
//          themselves (Core/NapRules.cs) are unchanged.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Systema.Services.TaskSleep;
using Xunit;

namespace Systema.Tests;

public class InstantWakeTests
{
    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    private static string Body(string src, string signature)
    {
        int start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        int open = src.IndexOf('{', start), depth = 0;
        for (int i = open; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}' && --depth == 0) return src[open..(i + 1)];
        }
        throw new InvalidOperationException($"unbalanced braces after {signature}");
    }

    [Fact]
    public void TheEngineWaitsForTheAppInFront_NotJustTheClock()
    {
        string svc  = Read("Services", "TaskSleepService.cs");
        string loop = Body(svc, "private void MonitorLoop()");
        Assert.Contains("WaitForNextPass(sleepMs);", loop);
        Assert.DoesNotContain("Thread.Sleep(sleepMs)", loop);
        Assert.DoesNotContain("Event-driven fast paths", svc);   // the comment that said this already existed

        string wait = Body(svc, "private void WaitForNextPass(int sleepMs)");
        Assert.Contains("_appInFrontChanged.WaitOne(", wait);
        Assert.Contains("if (!AnythingNapped()) continue;", wait);   // nothing napped: the schedule stands
        Assert.Contains("MinGapBetweenPassesMs", wait);              // never two passes too close together
        Assert.Contains("private const int MinGapBetweenPassesMs = 250;", svc);
    }

    [Fact]
    public void AnythingNapped_CountsEveryWayTheEngineHoldsAnApp()
    {
        string svc = Read("Services", "TaskSleepService.cs");
        int at = svc.IndexOf("private bool AnythingNapped() =>", StringComparison.Ordinal);
        Assert.True(at > 0);
        string expr = svc[at..svc.IndexOf(';', at)];
        foreach (var held in new[] { "_throttledPids.IsEmpty", "_napBuckets.Count", "_briefWakeEndAt.Count", "_trayBriefWakeEndAt.Count" })
            Assert.Contains(held, expr);
    }

    [Fact]
    public void TheListenerRunsOnlyWhileTheEngineDoes()
    {
        string svc   = Read("Services", "TaskSleepService.cs");
        string start = Body(svc, "public void Start()");
        string stop  = Body(svc, "public void Stop()");
        Assert.Contains("new ForegroundWatcher(() => _appInFrontChanged.Set())", start);
        Assert.Contains("_foregroundWatcher?.Dispose();", stop);
        Assert.Contains("_appInFrontChanged.Set();", stop);          // a waiting engine stops at once
    }

    [Fact]
    public void TheListenerOnlySignals_AndNothingEscapesIntoWindows()
    {
        string w  = Read("Services", "TaskSleep", "ForegroundWatcher.cs");
        string cb = Body(w, "private void OnForegroundChanged(");
        Assert.Contains("_appInFrontChanged();", cb);
        Assert.Contains("catch", cb);
        // Delivered on its own thread (nothing loaded into other apps), never for Systema's own windows.
        Assert.Contains("private const uint HookFlags       = 0x0000 | 0x0002;", w);
        // Held in a field for the life of the hook, so the collector can't take it.
        Assert.Contains("_callback = OnForegroundChanged;", w);
    }

    [Fact]
    public void TheListenerStartsAndStopsCleanly()
    {
        int calls = 0;
        var sw = Stopwatch.StartNew();
        var watcher = new ForegroundWatcher(() => calls++);
        watcher.Start();
        watcher.Dispose();
        watcher.Dispose();   // twice is harmless
        Assert.True(sw.ElapsedMilliseconds < 1500, $"start and stop took {sw.ElapsedMilliseconds} ms");
    }
}
