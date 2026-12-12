// NvidiaPowerModeTests.cs
//
// "Power Management Mode" in the NVIDIA app is the driver PROFILE setting PREFERRED_PSTATE,
// written through NVAPI DRS — the same mechanism as Max Frame Rate. It is NOT the PowerMizer
// registry values in NvidiaGpuService.
//
// The distinction matters for a reason a user can feel: DRS applies IMMEDIATELY, PowerMizer needs
// a reboot. A separate on-battery mode is only possible because of that. The driver keeps ONE
// global value, so "a different mode on battery" exists purely because Systema swaps the value on
// the power-source transition. Implement it on PowerMizer instead and the battery selector becomes
// something that only takes effect after a restart, by which point you are on a different power
// source anyway.
//
// Source-scan (not reflection) because Application Control blocks loading Systema.dll into the
// test host on this machine — same constraint as the other *SourceTests.

using System.IO;
using System.Linq;
using Xunit;

namespace Systema.Tests;

public class NvidiaPowerModeTests
{
    private static string RepoRoot()
    {
        var asmDir = Path.GetDirectoryName(typeof(NvidiaPowerModeTests).Assembly.Location)!;
        // tests/Systema.Tests/bin/<Cfg>/<TFM>/  →  ../../../../../
        return Path.GetFullPath(Path.Combine(asmDir, "..", "..", "..", "..", ".."));
    }

    private static string Read(params string[] parts)
    {
        var path = Path.GetFullPath(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));
        Assert.True(File.Exists(path), $"Expected file not found: {path}");
        return File.ReadAllText(path);
    }

    // From a member's signature to its closing brace at member indentation.
    private static string Body(string src, string signature)
    {
        int start = src.IndexOf(signature, System.StringComparison.Ordinal);
        Assert.True(start > 0, $"'{signature}' not found");
        return src[start..src.IndexOf("\n    }", start, System.StringComparison.Ordinal)];
    }

    private static string Nvapi()     => Read("src", "Systema", "Services", "NvapiService.cs");
    private static string GpuService()=> Read("src", "Systema", "Services", "NvidiaGpuService.cs");
    private static string ViewModel() => Read("src", "Systema", "ViewModels", "NvidiaGpuViewModel.cs");
    private static string View()      => Read("src", "Systema", "Views", "NvidiaView.xaml");

    [Fact]
    public void TheModeListMatchesTheNvidiaAppsOwnDropdown()
    {
        var vm = ViewModel();

        // Verified against the NVIDIA app's Power management mode dropdown on a T1200. All five
        // it offers must be present — "Optimal power" was wrongly dropped once, on the mistaken
        // conclusion that it wasn't exposed.
        Assert.Contains("\"Optimal power\"", vm);
        Assert.Contains("\"Prefer maximum performance\"", vm);
        Assert.Contains("\"Adaptive\"", vm);
        Assert.Contains("\"NVIDIA driver-controlled (Default)\"", vm);
        Assert.Contains("\"Prefer consistent performance\"", vm);

        // Value 4 (PREFER_MIN) exists in NVAPI's headers but NVIDIA does not expose it, so it
        // must not appear — offering a mode the vendor's own UI hides is how a user ends up on a
        // pstate nobody can name.
        Assert.DoesNotContain("PStateMinPower", vm);
        Assert.DoesNotContain("Prefer minimum power", vm);
    }

    [Fact]
    public void PreTuringCardsDoNotGetTheTuringOnlyModes()
    {
        var vm = ViewModel();
        var nv = Nvapi();

        // NVIDIA's own app gates two of the five on Turing and newer — discovered by reading its
        // localisation file, which ships separate help text keyed "typicalUsageScenariosTuring".
        // Architecture is read from the driver, not parsed out of the card's name, because names
        // misfile rebadged and mobile parts.
        Assert.Contains("public uint GetGpuArchitecture()", nv);
        Assert.Contains("public const uint ArchTuring = 0x160;", nv);

        Assert.Contains("arch >= NvapiService.ArchTuring", vm);
        Assert.Contains("m.Value != NvapiService.PStateDriverManaged", vm);
        Assert.Contains("m.Value != NvapiService.PStateConsistentPerf", vm);

        // Unknown architecture must keep the full list — hiding a mode the user has is the worse
        // failure, and it is the one that already happened once.
        Assert.Contains("arch == 0 || arch >= NvapiService.ArchTuring", vm);
    }

    [Fact]
    public void AFallbackDefaultCannotDefeatTheArchitectureFilter()
    {
        var vm = ViewModel();
        var nv = Nvapi();

        // Observed on a GTX 1060 (Pascal, arch 0x130): the filter correctly excluded mode 2, then
        // the "current mode must stay selectable" branch put it straight back — because the
        // not-present fallback WAS 2. A default is not evidence of what the card is set to.
        Assert.Contains("public uint GetPowerMode(out bool present, bool quiet = false)", nv);
        Assert.Contains("present = true;", nv);
        Assert.Contains("if (settingPresent && shown.All(m => m.Value != live))", vm);
    }

    [Fact]
    public void TheUnsetFallbackIsNvidiasOwnDefault()
    {
        // PREFERRED_PSTATE_DEFAULT is OPTIMAL_POWER. It is also valid on every architecture, so
        // it cannot re-introduce a Turing-only mode on an older card the way DriverManaged did.
        var nv = Nvapi();
        Assert.DoesNotContain("return PStateDriverManaged;", nv);
        Assert.Contains("return PStateOptimalPower;", nv);
    }

    [Fact]
    public void AMismatchReportArrivesWithTheDataNeededToActOnIt()
    {
        // The list mirrors NVIDIA's own gating rule, so "my app shows something different" is a
        // data point about their rule. Without the card, architecture and driver in the log, that
        // report costs another round of guessing.
        var vm = ViewModel();
        Assert.Contains("arch=0x", vm);
        Assert.Contains("driver=", vm);
        Assert.Contains("shown=[", vm);
    }

    [Fact]
    public void TheModeIsTheDrsSettingTheNvidiaAppWrites()
    {
        var src = Nvapi();
        Assert.Contains("PREFERRED_PSTATE_ID = 0x1057EB71", src);
        Assert.Contains("public uint GetPowerMode()", src);
        Assert.Contains("public TweakResult SetPowerMode(uint pstate)", src);
    }

    [Fact]
    public void PowerMizerIsNotUsedForTheMode()
    {
        // Two mechanisms writing the same user-facing choice would fight, and the PowerMizer one
        // needs a reboot — which defeats the whole point of a live battery switch.
        var src = GpuService();
        Assert.DoesNotContain("public string GetPowerMode(", src);
        Assert.DoesNotContain("public TweakResult SetPowerMode(", src);
    }

    [Fact]
    public void TheBatteryModeIsAppliedOnThePowerSourceChange()
    {
        var vm = ViewModel();

        // The driver holds one global value, so this swap IS the feature.
        Assert.Contains("SystemEvents.PowerModeChanged", vm);
        Assert.Contains("KeepSavedPowerMode(trigger)", vm);
        Assert.Contains("_power.IsOnBattery()", vm);

        // And it must be unhooked, or the static event keeps the view-model alive for the life of
        // the process.
        Assert.Contains("SystemEvents.PowerModeChanged -= _powerModeChanged;", vm);
    }

    [Fact]
    public void ChangingTheInactiveSourceDoesNotApplyImmediately()
    {
        var vm = ViewModel();

        // Picking a battery mode while plugged in must SAVE the choice without changing the
        // driver — otherwise setting up your battery preference would degrade the machine you are
        // sitting at right now.
        Assert.Contains("if (!IsLaptop || !_power.IsOnBattery())", vm);
        Assert.Contains("if (IsLaptop && _power.IsOnBattery())", vm);
    }

    [Fact]
    public void AFreshInstallShowsTheDriversRealValue()
    {
        var vm = ViewModel();
        // The driver's real value, as Systema last read it (NvidiaDriverState), never a value it invented.
        Assert.Contains("uint live = known?.PowerMode ?? NvapiService.PStateOptimalPower;", vm);
        Assert.Contains("bool settingPresent = known?.PowerModePresent ?? false;", vm);
        // A choice never made shows what the driver is really on, not a value Systema invented.
        Assert.Contains("PowerModeAc      = savedAc      ?? live;", vm);
        Assert.Contains("PowerModeBattery = savedBattery ?? live;", vm);
    }

    [Fact]
    public void ASavedChoiceIsNeverReplacedByTheDriversValue()
    {
        var vm = ViewModel();

        // The bug this pins (0.7.368 and earlier): on a laptop, every launch and Re-detect copied
        // the driver's value over the choice for the power source it was on, and the plug watcher
        // then applied that copy. Systema swaps the driver's one value on every plug and unplug,
        // so after shutting down on battery and starting plugged in, "When plugged in" took the
        // battery mode and both dropdowns read the same. Driver-update resets, other apps, and
        // failed reads (which report Optimal power) overwrote the choice the same way.
        Assert.DoesNotContain("PowerModeBattery = live;", vm);
        Assert.DoesNotContain("PowerModeAc      = live;", vm);
    }

    [Fact]
    public void BothChoicesAreSavedTogether()
    {
        var vm = ViewModel();

        // Saving only the dropdown that changed left the other with nothing to put back, so the
        // mode applied on one power source stayed on the other.
        string save = Body(vm, "private void SavePowerModes()");
        Assert.Contains("_settings.NvidiaPowerModeAc = PowerModeAc.ToString();", save);
        Assert.Contains("_settings.NvidiaPowerModeBattery = PowerModeBattery.ToString();", save);

        Assert.Contains("SavePowerModes();", Body(vm, "partial void OnPowerModeAcChanged(uint value)"));
        Assert.Contains("SavePowerModes();", Body(vm, "partial void OnPowerModeBatteryChanged(uint value)"));
    }

    [Fact]
    public void OlderHalfSavedChoicesAreOnlyFilledInFromTheirOwnSource()
    {
        var vm = ViewModel();

        // Before 0.7.369 only the changed dropdown was saved. The missing one is filled in from the
        // driver only while the laptop is on that power source and the read was real. On the other
        // source the driver just holds the saved mode Systema applied, so copying it would put both
        // dropdowns on one mode, which is the bug itself.
        Assert.Contains("bool onUnsavedSource = onBattery ? savedBattery is null : savedAc is null;", vm);
        Assert.Contains("if (settingPresent && (savedAc is null) != (savedBattery is null) && onUnsavedSource)", vm);
    }

    [Fact]
    public void TheSavedModeIsPutBackAtLaunchOnPlugEventsAndOnSettingsChanges_NeverOnATimer()
    {
        var vm = ViewModel();

        // 0.7.369 to 0.7.404 checked every minute, which asked the driver all day and kept a laptop's
        // NVIDIA GPU awake (the user, 2026-12-10: "i closed it as a test and it slept"). Now: once
        // after launch, on plug/unplug, and when someone else changes NVIDIA's settings. No timer.
        Assert.DoesNotContain("TimeSpan.FromMinutes(1)", vm);
        Assert.DoesNotContain("System.Threading.Timer", vm);
        Assert.Contains("KeepSavedPowerMode(PowerModeTrigger.Startup)", vm);
        Assert.Contains("NvidiaDriverState.WatchSettings(_onNvidiaSettingsChanged);", vm);
        Assert.Contains("NvidiaDriverState.UnwatchSettings(_onNvidiaSettingsChanged);", vm);

        string keep = Body(vm, "private void KeepSavedPowerMode(PowerModeTrigger trigger)");

        // It puts back the SAVED choice, never the dropdown's in-memory value...
        Assert.Contains("_settings.NvidiaPowerModeBattery : _settings.NvidiaPowerModeAc", keep);
        Assert.DoesNotContain("PowerModeBattery : PowerModeAc", keep);
        // ...and the power-mode rules decide, reading the driver first only when what's known is out
        // of date (a source never chosen, a battery-level notification and a known match: no call).
        Assert.Contains("PowerModeKeepAction.ReadThenDecide", keep);
        Assert.Contains("if (d.Action != PowerModeKeepAction.PutSavedModeBack) return;", keep);
        // A failed read reports Optimal power, which must never count as already right.
        Assert.Contains("KnownMatches: known is { PowerModePresent: true } && known.PowerMode == want", vm);

        // A user's change and a check can't interleave and put the old mode back.
        Assert.Contains("lock (_powerModeLock)", keep);
        Assert.Contains("lock (_powerModeLock)", Body(vm, "partial void OnPowerModeAcChanged(uint value)"));
        Assert.Contains("lock (_powerModeLock)", Body(vm, "partial void OnPowerModeBatteryChanged(uint value)"));
    }

    [Fact]
    public void TheBatterySelectorIsLaptopOnlyAndBothAreBound()
    {
        var view = View();
        Assert.Contains("{Binding IsLaptop, Converter={StaticResource BoolToVis}}", view);
        Assert.Contains("{Binding PowerModeAc, Mode=TwoWay}", view);
        Assert.Contains("{Binding PowerModeBattery, Mode=TwoWay}", view);
        Assert.Contains("{Binding PowerModeOptions}", view);
    }

    [Fact]
    public void MaxPerformanceIsRecommendedOnlyAndDesktopOnly()
    {
        var dash = Read("src", "Systema", "ViewModels", "DashboardViewModel.cs");

        // Offered as a suggestion the user can take...
        Assert.Contains("\"NVIDIA power mode: maximum performance\"", dash);
        Assert.Contains("SetPowerMode(NvapiService.PStateMaxPerf)", dash);

        // ...on desktops with an NVIDIA card only. Holding full clocks on a laptop mostly makes
        // heat and drains the battery.
        Assert.Contains("if (RecommendationRules.WantsNvidiaMaxPerformanceMode(pc) && nv is { Available: true })", dash);
        Assert.Contains("WantsNvidiaMaxPerformanceMode(PcProfile pc) => !pc.IsLaptop && pc.HasNvidiaGpu;",
                        Read("src", "Systema", "Core", "RecommendationRules.cs"));

        // ...and NEVER applied by Auto-Pilot. Running a GPU at full clocks around the clock is a
        // trade to opt into, not something to do to someone silently. The apply-all pass runs
        // between step 14 and "Auto-Pilot completed" — the setter must not appear in it.
        int start = dash.IndexOf("// 14. Disable MPO — steadier frame timing where the GPU driver integrates",
                                 System.StringComparison.Ordinal);
        int end   = dash.IndexOf("Auto-Pilot completed successfully", System.StringComparison.Ordinal);
        Assert.True(start > 0 && end > start, "could not locate the Auto-Pilot apply-all pass");
        Assert.DoesNotContain("PStateMaxPerf", dash[start..end]);
    }

    [Fact]
    public void ReDetectDoesNotResetTheSelectedMode()
    {
        var vm = ViewModel();

        // Clearing a collection a ComboBox is bound to nulls its selection, and that null goes
        // straight back through the TwoWay binding. Re-detect rebuilt the list every time, so it
        // looked like it was resetting the power mode.
        Assert.Contains("SequenceEqual(shown.Select(o => o.Value))", vm);
    }

    [Fact]
    public void DesktopsMirrorTheDriverAndLaptopsKeepBothChoices()
    {
        var vm = ViewModel();

        // Desktop: one mode, driver is the only truth, nothing re-applies it afterwards.
        Assert.Contains("if (!IsLaptop)", vm);
        Assert.Contains("PowerModeAc = live;", vm);

        // Laptop: both dropdowns come from the saved choices. Reading `live` into both overwrote
        // the other source's choice on every load, Re-detect included.
        Assert.DoesNotContain("if (onBattery) PowerModeBattery = live; else PowerModeAc = live;", vm);
        Assert.Contains("SavedMode(_settings.NvidiaPowerModeAc)", vm);
        Assert.Contains("SavedMode(_settings.NvidiaPowerModeBattery)", vm);
    }
}
