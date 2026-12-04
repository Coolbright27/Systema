// EngineServicesAndPriorityTests.cs
//
// #15  The engine's "Windows service" skip rule ran a WMI query for EVERY process on EVERY tick
//      (~46 ms each, ~90 processes a tick). It now reads one Service Control Manager snapshot.
// #18  Ghost Mode set Systema to Idle and the engine put it back to Above Normal (and onto the
//      P-cores) a second later, every tick. One owner now: Core.OwnProcessPriority.

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class EngineServicesAndPriorityTests
{
    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(dir, Path.Combine(parts));
            if (File.Exists(p)) return File.ReadAllText(p).Replace("\r\n", "\n");
            dir = Directory.GetParent(dir)?.FullName!;
        }
        throw new FileNotFoundException(string.Join('/', parts));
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

    private static int At(string text, string what)
    {
        int i = text.IndexOf(what, StringComparison.Ordinal);
        Assert.True(i >= 0, $"'{what}' not found");
        return i;
    }

    // ── #15: one service snapshot per tick ──────────────────────────────────

    [Fact]
    public void TheServiceSnapshotListsTheRunningServiceHosts()
    {
        var snapshot = ServiceProcessSnapshot.Read();
        Assert.NotNull(snapshot);
        Assert.NotEmpty(snapshot!);

        // Every Windows PC runs services inside svchost; the snapshot must know at least one of
        // those processes, with a service name attached. This checks the struct layout for real.
        var hosts = Process.GetProcessesByName("svchost").Select(p => p.Id).ToHashSet();
        var found = snapshot!.Where(kv => hosts.Contains(kv.Key)).ToList();
        Assert.NotEmpty(found);
        Assert.All(found, kv => Assert.False(string.IsNullOrWhiteSpace(kv.Value)));
        Assert.DoesNotContain(0, snapshot!.Keys);   // stopped services (PID 0) are not "processes"
    }

    [Fact]
    public void TheServiceRuleNoLongerAsksWmiPerProcess()
    {
        string src  = Read("src", "Systema", "Services", "TaskSleepService.SkipRules.cs");
        string rule = Body(src, "private bool IsSystemService(Process proc)");
        Assert.DoesNotContain("ManagementObjectSearcher", rule);
        Assert.DoesNotContain("Win32_Service", src);
        Assert.Contains("CurrentServicePids()", rule);

        string cache = Body(src, "private Dictionary<int, string> CurrentServicePids()");
        Assert.Contains("ServiceProcessSnapshot.Read()", cache);
        Assert.Contains("ServicePidsMaxAgeMs", cache);
    }

    // ── #18: one owner for Systema's own priority ───────────────────────────

    [Fact]
    public void IdleOnlyWhenHiddenWithTheEngineOffAndNoBoostWork()
    {
        const uint Idle = OwnProcessPriority.IDLE_PRIORITY_CLASS, Normal = OwnProcessPriority.NORMAL_PRIORITY_CLASS;
        Assert.Equal(Normal, OwnProcessPriority.Desired(hidden: false, engineRunning: false, borrows: 0));
        Assert.Equal(Idle,   OwnProcessPriority.Desired(hidden: true,  engineRunning: false, borrows: 0));
        Assert.Equal(Normal, OwnProcessPriority.Desired(hidden: true,  engineRunning: true,  borrows: 0));
        Assert.Equal(Normal, OwnProcessPriority.Desired(hidden: true,  engineRunning: false, borrows: 1));
        Assert.Equal(Normal, OwnProcessPriority.Desired(hidden: false, engineRunning: true,  borrows: 2));
    }

    [Fact]
    public void TheEngineNoLongerPinsSystemaAboveNormalOrToThePCores()
    {
        string engine = Read("src", "Systema", "Services", "TaskSleepService.cs");
        Assert.DoesNotContain("EnforceOwnPriorityAboveNormal", engine);
        Assert.DoesNotContain("EnforceOwnPCoreAffinity", engine);
        Assert.DoesNotContain("SetPriorityClass(self", engine);
        Assert.DoesNotContain("SetProcessAffinityMask(self", engine);

        // The monitor thread keeps its old effective priority (9): Above Normal in a Normal process.
        string start = Body(engine, "public void Start()");
        Assert.Contains("Priority = ThreadPriority.AboveNormal", start);
        Assert.Contains("OwnProcessPriority.SetEngineRunning(true);", start);

        // Stopping: every napped app is woken BEFORE Ghost Mode may drop to Idle again.
        string stop = Body(engine, "public void Stop()");
        Assert.True(At(stop, "RestoreAll();") < At(stop, "OwnProcessPriority.SetEngineRunning(false);"));
    }

    [Fact]
    public void GhostModeAndBoostWorkGoThroughTheOneOwner()
    {
        string tray = Read("src", "Systema", "Services", "TrayService.cs");
        Assert.Contains("Core.OwnProcessPriority.SetHidden(true);",  Body(tray, "public void EnterGhostMode()"));
        Assert.Contains("Core.OwnProcessPriority.SetHidden(false);", Body(tray, "public void ExitGhostMode()"));
        Assert.Contains("Core.OwnProcessPriority.Borrow()", tray);
        Assert.DoesNotContain("SetPriorityClass(", tray);   // nothing in the tray sets it directly any more
    }
}
