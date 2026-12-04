// CoreEfficiencyPerformancePlansTests.cs
//
// #17  Core Efficiency wrote its parking and power-saving values into whatever plan was active,
//      and its plan watch re-applied them within 15 seconds of any plan switch. That crippled the
//      High Performance plan desktop Auto Pilot sets, and High Performance on laptops with
//      Performance Mode: cores parked, clocks floored at 0%, efficient boost, EPP 50. Now High
//      Performance and Ultimate Performance are never slowed down: while Core Efficiency is on they
//      get their best performance instead, are fixed by GUID at every start, and the plan watch
//      keeps them that way.

using System;
using System.IO;
using System.Linq;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class CoreEfficiencyPerformancePlansTests
{
    private const string HighPerformance = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string Ultimate        = "e9a42b02-d5df-448d-aa00-03f14749eb61";
    private const string Balanced        = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string PowerSaver      = "a1841308-3541-4fab-bc81-f71556f20b4a";

    private const string MinCores = "0cc5b647-c1df-4637-891a-dec35c318583";
    private const string MinState = "893dee8e-2bef-41e0-89c6-b55d0929964c";
    private const string Boost    = "be337238-0d82-4146-a960-4f3749d470c7";
    private const string Epp      = "36687f9e-e3a5-4dbf-b1dc-15eb381c6863";

    [Theory]
    [InlineData(HighPerformance, true)]
    [InlineData("8C5E7FDA-E8BF-4A96-9A85-A6E23A8C635C", true)]
    [InlineData(Ultimate,        true)]
    [InlineData(Balanced,        false)]
    [InlineData(PowerSaver,      false)]
    [InlineData(null,            false)]
    [InlineData("",              false)]
    public void ThePlansYouPickForSpeed(string? guid, bool expected) =>
        Assert.Equal(expected, PowerPlanService.IsPerformanceScheme(guid));

    [Theory]
    [InlineData(HighPerformance)]
    [InlineData(Ultimate)]
    public void HighPerformanceAndUltimateGetFullSpeed(string plan)
    {
        var values = CoreParkingService.SettingsFor(plan).ToDictionary(s => s.Guid, s => (s.Ac, s.Dc));
        Assert.Equal((100, 100), values[MinCores]);   // no core parks
        Assert.Equal((100, 100), values[MinState]);   // clocks never floored
        Assert.Equal((2, 2),     values[Boost]);      // Aggressive
        Assert.Equal((0, 0),     values[Epp]);        // all performance
    }

    [Theory]
    [InlineData(Balanced)]
    [InlineData(PowerSaver)]
    public void EveryOtherPlanStillGetsEfficiency(string plan)
    {
        var values = CoreParkingService.SettingsFor(plan).ToDictionary(s => s.Guid, s => (s.Ac, s.Dc));
        Assert.Equal((0, 0),   values[MinState]);
        Assert.Equal((4, 4),   values[Boost]);        // Efficient Aggressive
        Assert.Equal((25, 58), values[Epp]);         // the user's values since 0.7.401 (was 50/70)
    }

    [Fact]
    public void FullSpeedCoversEverySettingEfficiencyChanges()
    {
        // Whatever efficiency writes into a plan, the full-speed set puts back.
        var efficiency = CoreParkingService.SettingsFor(Balanced).Select(s => s.Guid).ToHashSet();
        var full       = CoreParkingService.SettingsFor(HighPerformance).Select(s => s.Guid).ToHashSet();
        Assert.Subset(full, efficiency);
    }

    // ── Every write path asks first ─────────────────────────────────────────

    private static string Src(params string[] parts)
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

    private static readonly string Service = Src("Services", "CoreParkingService.cs");

    [Fact]
    public void ApplyingWritesTheActivePlansOwnSet()
    {
        string apply = Body(Service, "private static int ApplyViaPowercfg(int minCoresPercent)");
        Assert.Contains("PowerPlanService.IsPerformanceScheme(active)", apply);
        Assert.Contains("PerformancePlanSettings()", apply);
    }

    [Fact]
    public void TheyreFixedAtEveryStartAndWhenTurnedOn()
    {
        Assert.Contains("HealPerformancePlans();", Body(Service, "public Task<TweakResult> EnableForcedCoreParking()"));
        Assert.Contains("HealPerformancePlans();", Body(Service, "public Task ReapplyCoreParkingAsync()"));

        // By GUID, active or not, and only what differs.
        string heal = Body(Service, "private static int HealPerformancePlans()");
        Assert.Contains("PowerPlanService.PerformanceSchemesOnThisPc()", heal);
        Assert.Contains("ReadSchemeValue(scheme, guid, ac: true) != ac", heal);
        Assert.Contains("/setacvalueindex {scheme}", heal);
        Assert.Contains("/setdcvalueindex {scheme}", heal);
    }

    [Fact]
    public void TheWatchKeepsThemThatWay()
    {
        // The drift check compares the plan with its own set: full speed on these two.
        Assert.Contains("foreach (var (guid, ac, dc) in SettingsFor(now))", Body(Service, "private void CheckPlanChanged(string reason)"));
    }

    [Fact]
    public void NothingSlowsThemDown()
    {
        // Turning Core Efficiency off leaves them at full speed: it's the first plan rule, and
        // every plan is asked whether it's one of them.
        Assert.Equal("High Performance or Ultimate stays at full speed", Systema.Core.CoreEfficiencyOffRules.PlanRuleNames.First());
        string off = Body(Service, "private static int PutBackPlans()");
        Assert.Contains("IsPerformancePlan:       PowerPlanService.IsPerformanceScheme(plan),", off);

        // Max life's "min cores 0", picked while plugged in on High Performance, isn't written.
        string min = Body(Service, "public static void SetMinCoresOnActivePlan(int percent)");
        Assert.True(min.IndexOf("IsPerformanceScheme(ActiveSchemeGuid())", StringComparison.Ordinal)
                  < min.IndexOf("RunPowercfg(", StringComparison.Ordinal));
    }

    [Fact]
    public void TheCardSaysSo()
    {
        string view = Src("Views", "ToolsView.xaml");
        Assert.Contains("High Performance and Ultimate Performance are never slowed down.", view);
        Assert.Contains("keeps both of those plans at their best performance", view);
        Assert.Contains("fixes them if an older version of this setting slowed them down", view);
    }
}
