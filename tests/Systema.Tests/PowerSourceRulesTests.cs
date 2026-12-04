// PowerSourceRulesTests.cs
//
// Power Saver stuck on after plugging back in. Max life switches to Power Saver on battery and puts
// your plan back on plug-in, but the plug-in handler stood aside for ANY game boost session, even a
// Manual Boost (or one with the High Performance option off) that never touches the plan. A Manual
// Boost runs for hours, so every plug-in in that time left Power Saver on. Seen in a real log:
// "AC power — power plan left alone, a game boost session is running", twice in ten minutes.
// The same bug had other ways in: a boost that did hold the plan put back Power Saver when it
// ended; plugging in while Systema wasn't running was never noticed; turning the battery mode off on
// battery left its plan on for good; and picking a mode while stuck recorded Power Saver as the
// plan to put back. Now one ordered rule list (Core/PowerSourceRules.cs) decides all of it.

using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Systema.Core;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class PowerSourceRulesTests
{
    private static PowerSourceFacts F(string mode, bool onBattery, bool inEffect, bool perf = false, bool boost = false) =>
        new(BatteryMode: mode, OnBattery: onBattery, BatteryPlanInEffect: inEffect, PerformanceMode: perf, BoostHoldsThePlan: boost);

    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "No battery mode", "The plan already fits", "A game boost holds the plan", "Unplugged",
        "Plugged in with Performance Mode", "Back to your own plan",
    }, PowerSourceRules.RuleNames.ToArray());

    [Theory]
    //          mode   battery inEffect perf   boost  → action            rule
    [InlineData("max", true,   false,   false, false, "BatteryPlan",     "Unplugged")]
    [InlineData("max", false,  true,    false, false, "PlanBefore",      "Back to your own plan")]
    [InlineData("max", false,  true,    true,  false, "HighPerformance", "Plugged in with Performance Mode")]
    // The bug: a Manual Boost (or the High Performance option off) doesn't hold the plan, so
    // plugging in during it puts your plan back straight away.
    [InlineData("balanced", false, true, false, false, "PlanBefore",     "Back to your own plan")]
    // A boost that did switch the plan: plugging in waits for it to end...
    [InlineData("max", false,  true,    false, true,  "WaitForBoost",    "A game boost holds the plan")]
    // ...but unplugging never waits: a Manual Boost would run High Performance on battery for hours.
    [InlineData("max", true,   false,   false, true,  "BatteryPlan",     "Unplugged")]
    // Charge level ticks and charging pauses are power changes too: nothing to do.
    [InlineData("max", true,   true,    false, false, "Nothing",         "The plan already fits")]
    [InlineData("max", false,  false,   false, false, "Nothing",         "The plan already fits")]
    [InlineData("",    false,  false,   false, false, "Nothing",         "No battery mode")]
    [InlineData("",    true,   false,   false, false, "Nothing",         "No battery mode")]
    // The mode was turned off (or reset) with its plan still on: yours comes back.
    [InlineData("",    true,   true,    false, false, "PlanBefore",      "Back to your own plan")]
    [InlineData("",    false,  true,    true,  false, "HighPerformance", "Plugged in with Performance Mode")]
    [InlineData("performance", true, false, true, false, "BatteryPlan",  "Unplugged")]
    public void Decide(string mode, bool onBattery, bool inEffect, bool perf, bool boost, string action, string rule)
    {
        var d = PowerSourceRules.Decide(F(mode, onBattery, inEffect, perf, boost));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
    }

    // After any action the plan fits the power source, so the next power report (a charge tick)
    // changes nothing: no plan flipping back and forth.
    [Fact]
    public void OneDecisionSettlesIt()
    {
        foreach (var mode in new[] { "", "balanced", "max", "performance" })
        foreach (bool onBattery in new[] { false, true })
        foreach (bool inEffect in new[] { false, true })
        foreach (bool perf in new[] { false, true })
        {
            var f = F(mode, onBattery, inEffect, perf);
            var after = PowerSourceRules.Decide(f).Action switch
            {
                PowerSourceAction.BatteryPlan                                  => f with { BatteryPlanInEffect = true },
                PowerSourceAction.HighPerformance or PowerSourceAction.PlanBefore => f with { BatteryPlanInEffect = false },
                _                                                              => f,
            };
            Assert.Equal(PowerSourceAction.Nothing, PowerSourceRules.Decide(after).Action);
        }
    }

    [Theory]
    //          battery inEffect active              recorded            → recorded now
    [InlineData(false,  false,   "High Performance", "Balanced",         "High Performance")]   // plugged in: the plan running is yours
    [InlineData(false,  false,   "Power Saver",      "",                 "Power Saver")]        // ...even Power Saver, if you chose it plugged in
    [InlineData(false,  true,    "Power Saver",      "Balanced",         "Balanced")]           // stuck in Max life's Power Saver: keep yours
    [InlineData(false,  true,    "Power Saver",      "",                 "Balanced")]
    [InlineData(true,   true,    "Power Saver",      "High Performance", "High Performance")]   // switching modes on battery
    [InlineData(true,   false,   "Power Saver",      "",                 "Balanced")]
    [InlineData(true,   false,   "Balanced",         "",                 "Balanced")]
    public void PlanToRecord(bool onBattery, bool inEffect, string active, string recorded, string expected) =>
        Assert.Equal(expected, PowerSourceRules.PlanToRecord(onBattery, inEffect, active, recorded));

    [Theory]
    [InlineData("max",      false, "Power Saver", "Balanced",    true)]    // left on: put yours back at the first start
    [InlineData("max",      false, "Power Saver", "",            true)]
    [InlineData("max",      false, "Power Saver", "Power Saver", false)]   // your plugged-in plan IS Power Saver
    [InlineData("max",      false, "Balanced",    "Balanced",    false)]
    [InlineData("max",      true,  "Power Saver", "Balanced",    false)]   // on battery it's meant to be on
    [InlineData("balanced", false, "Balanced",    "High Performance", false)]   // can't tell: left alone
    [InlineData("",         false, "Power Saver", "",            false)]
    public void LeftOnByAnOlderVersion(string mode, bool onBattery, string active, string recorded, bool expected) =>
        Assert.Equal(expected, PowerSourceRules.LeftOnByAnOlderVersion(mode, onBattery, active, recorded));

    // ── The app decides through the rules ───────────────────────────────────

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

    private static string Code(string body) =>
        string.Join("\n", body.Split('\n').Select(l => { int c = l.IndexOf("//", StringComparison.Ordinal); return c >= 0 ? l[..c] : l; }));

    [Fact]
    public void EveryPowerChangeIsDecidedByTheRules()
    {
        string vm = Read("ViewModels", "VisualViewModel.cs");
        string handler = Code(Body(vm, "private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)"));
        Assert.Contains("PowerModes.StatusChange or PowerModes.Resume", handler);   // waking counts
        Assert.Contains("DecidePowerPlanAsync(", handler);
        Assert.DoesNotContain("SetHighPerformanceAsync", handler);
        Assert.DoesNotContain("RestorePlanAsync", handler);

        string decide = Body(vm, "private async Task<PowerSourceDecision> DecidePowerPlanAsync(");
        Assert.Contains("PowerSourceRules.Decide(new PowerSourceFacts(", decide);
        Assert.Contains("BoostHoldsThePlan:   BoostedGameRegistry.HoldsPowerPlan", decide);

        // Standing aside for any session is what left Power Saver on.
        Assert.DoesNotContain("BoostedGameRegistry.SessionActive", Code(vm));
        Assert.Contains("BoostedGameRegistry.SessionEnded += OnBoostSessionEnded;", vm);
        Assert.Contains("_ = Task.Run(() => ApplyStartupPlanAsync(savedOpt));", vm);
    }

    [Fact]
    public void TheBoostSaysWhenItHoldsThePlanAndWhenItsDone()
    {
        string gb = Read("Services", "GameBoosterService.cs");
        int setHp = gb.IndexOf("$\"/setactive {HighPerfPlanGuid}\")", StringComparison.Ordinal);
        int holds = gb.IndexOf("BoostedGameRegistry.HoldsPowerPlan = true;", StringComparison.Ordinal);
        Assert.True(setHp > 0 && holds > setHp, "it holds the plan only once it has switched it");

        string deactivate = Body(gb, "private Action? DeactivateBoost()");
        int restore  = deactivate.IndexOf("RestoreBoostOptions();", StringComparison.Ordinal);
        int released = deactivate.IndexOf("BoostedGameRegistry.HoldsPowerPlan = false;", StringComparison.Ordinal);
        int ended    = deactivate.IndexOf("BoostedGameRegistry.RaiseSessionEnded();", StringComparison.Ordinal);
        Assert.True(restore > 0 && released > restore && ended > released,
            "the battery mode decides again only after the boost has put back the plan it found");
    }

    [Fact]
    public void OffPluggedInStillGivesTheUsualPlanBack()
    {
        // People turn the battery mode Off to get Balanced back; that stays exactly as it was.
        string vm = Read("ViewModels", "VisualViewModel.cs");
        string stop = Body(vm, "private async Task ApplyStopBatteryOptAsync()");
        int ac = stop.IndexOf("if (!_powerPlanService.IsOnBattery())", StringComparison.Ordinal);
        Assert.True(ac > 0);
        Assert.True(stop.IndexOf("await _powerPlanService.SetBalancedAsync();", ac, StringComparison.Ordinal) > ac);
        Assert.True(stop.IndexOf("await _powerPlanService.SetHighPerformanceAsync();", ac, StringComparison.Ordinal) > ac);
        Assert.Contains("DecidePowerPlanAsync(\"Battery mode turned off\")", stop);   // on battery: yours comes back
    }

    [Fact]
    public void PickingAModeRecordsThePlanThroughTheRule()
    {
        string vm = Read("ViewModels", "VisualViewModel.cs");
        foreach (var sig in new[] { "private async Task ApplyPerformanceOnBatteryAsync()",
                                    "private async Task ApplyBalancedOnBatteryAsync()",
                                    "private async Task ApplyMaxBatteryLifeAsync()" })
        {
            string body = Code(Body(vm, sig));
            Assert.Contains("await RecordPlanBeforeAsync();", body);
            Assert.DoesNotMatch(@"_planBeforeOpt\s*=\s*await", body);   // the old blind capture
        }
        Assert.Contains("PowerSourceRules.PlanToRecord(", Body(vm, "private async Task RecordPlanBeforeAsync()"));
    }

    [Fact]
    public void ThePerformanceBatteryModeSurvivesARestart()
    {
        // The setter's guard only knew "" | "balanced" | "max", so "performance" was saved as "" (off).
        string settings = Read("Services", "SettingsService.cs");
        Assert.Contains("value != \"performance\"", Body(settings, "public string BatteryOptimizationMode"));
        Assert.Contains("BatteryPlanInEffect", SettingsService.UndoDataValues);
    }
}
