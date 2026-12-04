using System.IO;

namespace Systema.Tests;

/// <summary>
/// The tray's power plan menu (0.7.384, audit #28/#70): no tick on the current plan, a pick that
/// went behind Performance mode's back (so the page, battery modes and the next plug-in disagreed),
/// and "High performance" that actually picked Ultimate Performance. Plus the Game Booster page's
/// claim that the game is always given top priority (audit #31), untrue since 0.7.282.
/// </summary>
public class TrayPowerPlanTests
{
    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void TheMenu_TicksTheRealPlan_AndSaysWhatItPicks()
    {
        string tray = Src("Services", "TrayService.cs");
        Assert.Contains("new ToolStripMenuItem(\"Best performance\")", tray);
        Assert.DoesNotContain("(\"High performance\", \"performance\")", tray);
        Assert.Contains("_balancedItem.Checked        = balancedActive;", tray);
        Assert.Contains("_bestPerformanceItem.Checked = bestPerformanceActive;", tray);

        string app = Src("App.xaml.cs");
        Assert.Contains("balancedActive:        powerPlanService.GetActivePlan() == \"Balanced\",", app);
        Assert.Contains("bestPerformanceActive: powerPlanService.IsHighPerformanceActive(),", app);
    }

    [Fact]
    public void APick_GoesThroughPerformanceMode()
    {
        string app = Src("App.xaml.cs");
        Assert.Contains("visualVm.UsePerformanceMode(plan == \"performance\");", app);
        Assert.DoesNotContain("if (plan == \"performance\") await powerPlanService.SetHighPerformanceAsync();", app);

        string visual = Src("ViewModels", "VisualViewModel.cs");
        int s = visual.IndexOf("internal void UsePerformanceMode(bool on)", StringComparison.Ordinal);
        Assert.True(s > 0);
        string body = visual[s..visual.IndexOf("partial void OnPerformanceModeEnabledChanged(bool value)", s, StringComparison.Ordinal)];
        Assert.Contains("if (PerformanceModeEnabled != on) PerformanceModeEnabled = on;", body);
        Assert.Contains("else OnPerformanceModeEnabledChanged(on);", body);   // same pick: put the plan back
    }

    // While Auto Pilot keeps the plan, the tray locks too, by the same rule as the switch.
    [Fact]
    public void TheMenu_LocksWhileAutoPilotKeepsThePlan()
    {
        string app = Src("App.xaml.cs");
        Assert.Contains("AutoPilotSwitchRules.Manages(\"PerformanceMode\", Recommend.Instance.Profile)", app);
        Assert.Contains("locked:                planLock.Locked);", app);

        string tray = Src("Services", "TrayService.cs");
        Assert.Contains("item.Enabled     = !locked;", tray);
    }

    [Fact]
    public void TheGameBoosterPage_DoesntClaimTopPriority()
    {
        string view = Src("Views", "GameBoosterView.xaml");
        Assert.DoesNotContain("always given top priority", view);
        // Since 0.7.385 one option does change the game, and the section says so. It's on by
        // default since 0.7.390, so the section no longer says it's off.
        Assert.Contains("Only Raise game priority changes the game itself.\"", view);
        Assert.DoesNotContain("off unless you turn it on", view);
    }

    // On by default since 0.7.390 (the user's call), and the card's warning stays. A live read
    // would see this PC's own saved value (settings live in HKCU), so the default is pinned in source.
    [Fact]
    public void RaiseGamePriority_IsOnByDefault_AndStillWarns()
    {
        Assert.Contains("ReadBool(nameof(GameBoosterRaiseGamePriority), defaultValue: true)", Src("Services", "SettingsService.cs"));
        string view = Src("Views", "GameBoosterView.xaml");
        Assert.Contains("This may cause some games to misbehave or shut down in rare cases, mostly ones with anti-cheat. If a game acts up, turn this off.", view);
    }
}
