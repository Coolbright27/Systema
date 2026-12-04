using System.IO;
using System.Text.RegularExpressions;
using Systema.Core;

namespace Systema.Tests;

/// <summary>
/// Six switches Auto Pilot keeps in place weren't locked: Launch Boost, Foreground priority boost,
/// Maximum system responsiveness, Stable timer resolution, Priority graphics and audio scheduling.
/// Turned off, Auto Pilot quietly turned them back on within 5 minutes (audit #22). They're locked
/// now while Auto Pilot manages them on this PC, and the Systema Engine page's switches show what's
/// really applied, including what Auto Pilot changed (0.7.384).
/// </summary>
public class AutoPilotSwitchRulesTests
{
    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    private static PcProfile Pc(bool laptop) =>
        new(IsLaptop: laptop, RamMb: 16384, HasNvidiaGpu: false, HasIntelIgpu: true, IsHybridCpu: false);

    // ── The rules ───────────────────────────────────────────────────────────

    [Fact]
    public void Rules_AreInThisOrder() =>
        Assert.Equal(new[] { "Auto Pilot Mode is off", "Auto Pilot doesn't manage it on this PC", "Auto Pilot keeps it in place" },
                     AutoPilotSwitchRules.RuleNames);

    [Theory]
    [InlineData(false, true,  false, "Auto Pilot Mode is off")]
    [InlineData(true,  false, false, "Auto Pilot doesn't manage it on this PC")]
    [InlineData(true,  true,  true,  "Auto Pilot keeps it in place")]
    public void LockedOnlyWhileAutoPilotManagesIt(bool on, bool managed, bool locked, string rule) =>
        Assert.Equal(new AutoPilotSwitchDecision(locked, rule), AutoPilotSwitchRules.Decide(new AutoPilotSwitchFacts(on, managed)));

    // Auto Pilot never touches the power plan or the timer on a laptop, so those aren't locked there;
    // and nothing per-PC is locked before the profile has been read.
    [Theory]
    [InlineData("TimerResolution")]
    [InlineData("PerformanceMode")]
    public void DesktopOnlyItems_AreOnlyAutoPilotsOnADesktop(string key)
    {
        Assert.True(AutoPilotSwitchRules.Manages(key, Pc(laptop: false)));
        Assert.False(AutoPilotSwitchRules.Manages(key, Pc(laptop: true)));
        Assert.False(AutoPilotSwitchRules.Manages(key, null));
    }

    [Theory]
    [InlineData("LaunchBoost")]
    [InlineData("ForegroundBoost")]
    [InlineData("MaxResponsiveness")]
    [InlineData("PriorityGraphics")]
    [InlineData("AudioScheduling")]
    public void EveryPcItems_AreAutoPilotsEverywhere(string key)
    {
        Assert.True(AutoPilotSwitchRules.Manages(key, Pc(laptop: true)));
        Assert.True(AutoPilotSwitchRules.Manages(key, null));
    }

    [Fact]
    public void ASwitchThatIsntAutoPilots_IsNeverLocked()
    {
        Assert.False(AutoPilotSwitchRules.IsAutoPilotSwitch("Hags"));
        Assert.False(AutoPilotSwitchRules.Manages("InstantAppFocus", Pc(laptop: false)));
        Assert.False(AutoPilotSwitchRules.Manages(null, Pc(laptop: false)));
    }

    // The list names Auto Pilot's real checklist items, and each key is a real card.
    [Fact]
    public void TheList_MatchesAutoPilotsChecklistAndTheCards()
    {
        string dashboard = Src("ViewModels", "DashboardViewModel.cs");
        string views = string.Join("\n", Directory.GetFiles(FindViews(), "*.xaml").Select(File.ReadAllText));
        foreach (var (key, item, _) in AutoPilotSwitchRules.Switches)
        {
            Assert.Contains($"Label  = \"{item}\"", dashboard.Replace("mpoUnsafe ? \"Keep Multi-Plane Overlay on\" : \"Disable MPO\"", "\"Disable MPO\""));
            Assert.Contains($"RecommendKey=\"{key}\"", views);
        }
    }

    private static string FindViews()
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return Path.Combine(dir, "src", "Systema", "Views");
    }

    // ── The six switches that weren't locked ────────────────────────────────

    [Theory]
    [InlineData("TaskSleepView.xaml", "LaunchBoostEnabled")]
    [InlineData("TaskSleepView.xaml", "ForegroundBoostEnabled")]
    [InlineData("TaskSleepView.xaml", "MaxResponsivenessEnabled")]
    [InlineData("GraphicsView.xaml",  "ForceTimerResolution")]
    [InlineData("GraphicsView.xaml",  "PriorityGraphicsScheduling")]
    [InlineData("AudioView.xaml",     "BoostAudioScheduling")]
    public void TheSixSwitches_UseTheLockStyle(string view, string binding) =>
        Assert.Matches($@"<CheckBox Style=""\{{StaticResource AutoPilotToggle\}}""\s+IsChecked=""\{{Binding {binding}, Mode=TwoWay\}}""", Src("Views", view));

    [Fact]
    public void TheLock_IsTheCardsAndTheRules()
    {
        string theme = Src("Resources", "Themes", "Dark.xaml");
        int s = theme.IndexOf("<Style x:Key=\"AutoPilotToggle\"", StringComparison.Ordinal);
        Assert.True(s > 0);
        string style = theme[s..theme.IndexOf("</Style>", s, StringComparison.Ordinal)];
        Assert.Contains("BasedOn=\"{StaticResource ToggleSwitch}\"", style);
        Assert.Contains("Binding IsAutoPilotLocked, RelativeSource={RelativeSource AncestorType=ctl:SettingsCard}", style);
        Assert.Contains("Managed by Auto Pilot. Turn off Auto Pilot Mode to change it.", style);   // the other pages' words

        string card = Src("Controls", "SettingsCard.cs");
        Assert.Contains("Systema.Core.AutoPilotSwitchRules.Decide(", card);
        Assert.Contains("Systema.Core.AutoPilotSwitchRules.Manages(RecommendKey, Systema.Core.Recommend.Instance.Profile)", card);
        Assert.Contains("Systema.Services.SettingsService.AutoPilotModeChanged    += OnAutoPilotOrProfileChanged;", card);
    }

    // ── The switches show what's really applied ─────────────────────────────

    [Fact]
    public void TheEnginePage_RereadsTheRealValues()
    {
        string vm = Src("ViewModels", "TaskSleepViewModel.cs");
        Assert.Contains("public partial class TaskSleepViewModel : ObservableObject, IDisposable, IAutoRefreshable", vm);
        int r = vm.IndexOf("public Task RefreshAsync()", StringComparison.Ordinal);
        string refresh = vm[r..vm.IndexOf("internal async Task TurnOnForegroundBoostAsync", r, StringComparison.Ordinal)];
        Assert.Contains("return Task.Run(RefreshResponsivenessDisplay);", refresh);   // off the UI thread
        Assert.Contains("< OwnChangeGraceMs", refresh);                                // never races your own click

        int save = vm.IndexOf("private void SaveSettings()", StringComparison.Ordinal);
        Assert.Contains("Interlocked.Exchange(ref _lastOwnChangeAt, Environment.TickCount64);", vm[save..(save + 400)]);
    }

    // Auto Pilot used to write these two to Windows directly, so the Engine page's switch kept saying
    // Off. It goes through the page now, like Launch Boost.
    [Fact]
    public void AutoPilot_TurnsEngineSwitchesOnThroughThePage()
    {
        string dashboard = Src("ViewModels", "DashboardViewModel.cs");
        Assert.Contains("() => _taskSleepVm.TurnOnForegroundBoostAsync()),", dashboard);
        Assert.Contains("() => _taskSleepVm.TurnOnMaxResponsivenessAsync()),", dashboard);
        Assert.DoesNotContain("await _stability.EnableForegroundBoostAsync(); _settings.ForegroundBoostEnabled = true;", dashboard);

        string vm = Src("ViewModels", "TaskSleepViewModel.cs");
        int t = vm.IndexOf("internal async Task TurnOnForegroundBoostAsync()", StringComparison.Ordinal);
        string turnOn = vm[t..vm.IndexOf("internal async Task TurnOnMaxResponsivenessAsync()", t, StringComparison.Ordinal)];
        Assert.Contains("_wantForegroundBoost = true;", turnOn);        // what the engine wants follows
        Assert.Contains("RefreshResponsivenessDisplay();", turnOn);     // and the switch shows it
    }
}
