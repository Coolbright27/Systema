// EngineReapplyDriftTests.cs
//
// #24  Every 5 minutes, and on every power report Windows sends (charge-level ticks and charging
//      pauses included), the engine rewrote every boost that was on without checking whether
//      Windows still had it. One of them (Instant app focus) sends a settings-changed message to
//      every open window each time, and the log got an 11-line burst. Now each boost is written
//      only when its live value has drifted, and the power listener acts on a real plug-in or
//      unplug only.

using System;
using System.IO;
using System.Linq;
using Xunit;

namespace Systema.Tests;

public class EngineReapplyDriftTests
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
    public void EveryBoostIsCheckedBeforeItsWritten()
    {
        string vm = Read("ViewModels", "TaskSleepViewModel.cs");
        string apply = Body(vm, "private Task ApplyResponsivenessAsync()");
        var writes = apply.Split('\n').Where(l => l.Contains("await _stability.")).ToList();
        // One per boost: 11 since 0.7.393 retired Instant app focus and Input hook timeout.
        Assert.Equal(11, writes.Count);
        foreach (string line in writes)
            Assert.Contains("!_stability.Is", line);
    }

    [Fact]
    public void OnlyARealPlugInOrUnplugReapplies()
    {
        string vm = Read("ViewModels", "TaskSleepViewModel.cs");
        string handler = Body(vm, "private void OnPowerModeChangedForThrottling(object sender, PowerModeChangedEventArgs e)");
        int same  = handler.IndexOf("if (onBattery == _onBatteryAtLastCheck) return;", StringComparison.Ordinal);
        int apply = handler.IndexOf("ApplyResponsivenessAsync()", StringComparison.Ordinal);
        Assert.True(same > 0 && apply > same, "a power report with no change of power source does nothing");
    }

    [Fact]
    public void ARaisedServiceWaitIsLoggedOncePerSession()
    {
        // Software that needs time to stop its services raised the wait on purpose, so it's left
        // alone and never reads "applied": without this the 5-minute check logged it every time.
        string stability = Read("Services", "SystemStabilityService.cs");
        string enable = Body(stability, "public Task<TweakResult> EnableServiceShutdownFastAsync()");
        Assert.Contains("if (!_raisedServiceWaitLogged)", enable);
    }
}
