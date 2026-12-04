// CoreEfficiencyWakingTests.cs
//
// 0.7.400  Core Efficiency woke parked cores at Windows' cautious Balanced pace: the number it
//          thought ideal, after three checks, once the awake cores were 85% busy. Under a sudden
//          full load on an i7-11800H, 2 to 4 of 16 logical processors stayed parked at times with
//          work queued for all of them. Now every sleeping core wakes at once, at the first check,
//          once the awake ones are 60% busy, and parking stays as gradual as before, so cores
//          still sleep when they aren't needed.

using System;
using System.IO;
using System.Linq;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class CoreEfficiencyWakingTests
{
    private const string Balanced        = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string PowerSaver      = "a1841308-3541-4fab-bc81-f71556f20b4a";
    private const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

    private const string IncreasePolicy  = "c7be0679-2817-4d69-9d02-519a537ed0c6";
    private const string IncreaseTime    = "2ddd5a84-5a71-437e-912a-db0b8c788732";
    private const string OverUtilization = "943c8cb6-6f93-4227-ad87-e9a3feec08d1";
    private const string MinCores        = "0cc5b647-c1df-4637-891a-dec35c318583";
    private const string DecreasePolicy  = "71021b41-c749-4d21-be74-a00f335d582b";
    private const string DecreaseTime    = "dfd10d17-d5eb-45dd-877a-9a34ddd15c82";

    [Theory]
    [InlineData(Balanced)]
    [InlineData(PowerSaver)]
    public void UnderLoad_EverySleepingCoreWakesAtOnce_AtTheFirstCheck(string plan)
    {
        var values = CoreParkingService.SettingsFor(plan).ToDictionary(s => s.Guid, s => (s.Ac, s.Dc));
        Assert.Equal((2, 2),   values[IncreasePolicy]);    // All possible cores (Windows: Ideal)
        Assert.Equal((1, 1),   values[IncreaseTime]);      // the first check (Windows Balanced: 3)
        Assert.Equal((60, 60), values[OverUtilization]);   // Windows' own High Performance line (Balanced: 85)
    }

    [Theory]
    [InlineData(Balanced)]
    [InlineData(PowerSaver)]
    public void CoresStillSleepWhenTheyArentNeeded(string plan)
    {
        var values = CoreParkingService.SettingsFor(plan).ToDictionary(s => s.Guid, s => (s.Ac, s.Dc));
        Assert.Equal((0, 0),   values[MinCores]);          // nothing has to stay awake
        Assert.Equal((0, 0),   values[DecreasePolicy]);    // parking stays gradual (Ideal)...
        Assert.Equal((10, 10), values[DecreaseTime]);      // ...at Windows' own pace
    }

    [Fact]
    public void FullSpeedPlans_CarryTheSameWakingValues()
    {
        var values = CoreParkingService.SettingsFor(HighPerformance).ToDictionary(s => s.Guid, s => (s.Ac, s.Dc));
        Assert.Equal((2, 2),   values[IncreasePolicy]);
        Assert.Equal((1, 1),   values[IncreaseTime]);
        Assert.Equal((60, 60), values[OverUtilization]);
    }

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    // A plan Core Efficiency already changed has no record of the new settings: the first time
    // they're about to be written, the plan's own values are kept, so off can put them back.
    // Pinned in CoreEfficiencyOffRulesTests.ThePlansOwnValues_AreKeptBeforeTheFirstWrite.

    [Fact]
    public void TheCardSaysHowCoresWake()
    {
        string view = Read("Views", "ToolsView.xaml");
        Assert.Contains("every sleeping core wakes at once", view);
        Assert.Contains("only go back to sleep", view);
    }
}
