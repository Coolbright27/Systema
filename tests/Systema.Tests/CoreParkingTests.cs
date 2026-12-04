using System;
using System.Linq;
using System.IO;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

/// <summary>
/// Core parking is driven by SIX power settings, not one. Setting only min-cores does not park
/// deeply, because the other knobs re-float or hold up the very cores it just released.
/// </summary>
public class CoreParkingTests
{
    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(new[] { dir }.Concat2(parts));
            if (File.Exists(p)) return File.ReadAllText(p);
            dir = Directory.GetParent(dir)?.FullName!;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static readonly string[] AllSettingNames =
    {
        "CpMinCoresGuid", "CpMinCoresClass1Guid",
        "CpLatencyHintMinUnparkedGuid", "CpLatencyHintMinUnparkedClass1Guid",
        "ProcThrottleMinGuid", "ProcThrottleMinClass1Guid",
        "CpParkedPerfStateGuid", "CpParkedPerfStateClass1Guid",
        "CpShortThreadPolicyGuid",
        "CpBoostModeGuid", "CpEppPolicyGuid", "CpDecreasePolicyGuid",
        "CpDecreaseTimeGuid", "CpIdleScalingGuid",
        "CpIncreasePolicyGuid", "CpIncreaseTimeGuid", "CpOverUtilizationGuid",   // waking under load (0.7.400)
    };

    private static string Service() => Read("src", "Systema", "Services", "CoreParkingService.cs");
    private static string App()     => Read("src", "Systema", "App.xaml.cs");

    [Fact]
    public void ParkingDrivesEveryFloorToZero()
    {
        var src = Service();

        // The floor is 0: nothing has to stay awake, nothing is held ready, clocks may drop fully.
        Assert.Contains("minCoresPercent: 0", src);
        Assert.DoesNotContain("minCoresPercent: 10", src);

        // E-core class, the latency-hint "ready" pool, and the clock floor all move together.
        Assert.Contains("CpMinCoresClass1Guid", src);
        Assert.Contains("CpLatencyHintMinUnparkedGuid", src);
        Assert.Contains("ProcThrottleMinGuid", src);
    }

    // Apply and remove used to enumerate different setting lists, so disabling left the clock
    // floor and the latency-hint pool pinned at 0 permanently. Off now goes over the very list on
    // writes (ParkingSettings), so it can't miss one, the parked P-state and the hybrid-only
    // short-thread policy included.
    [Fact]
    public void ApplyAndRemoveUseTheSameSettingList()
    {
        var src = Service();
        int i = src.IndexOf("private static (string Guid, int Ac, int Dc)[] ParkingSettings", StringComparison.Ordinal);
        Assert.True(i > 0);
        // ParkingSettings adds the hybrid-only entry AFTER the initializer, so scan the whole method.
        var block = src[i..src.IndexOf("return settings.ToArray();", i, StringComparison.Ordinal)];
        Assert.Equal(AllSettingNames.OrderBy(n => n), AllSettingNames.Where(n => block.Contains(n, StringComparison.Ordinal)).OrderBy(n => n));

        int m = src.IndexOf("private static int PutBackPlans()", StringComparison.Ordinal);
        Assert.True(m > 0);
        var off = src[m..src.IndexOf("private static int PutBackValue", m, StringComparison.Ordinal)];
        Assert.Contains("var values    = ParkingSettings(floorPercent: 0);", off);
        Assert.Contains("foreach (var (guid, ac, dc) in values)", off);
        Assert.DoesNotContain("ParkingSettingGuids", src);   // no second, hand-copied list
    }

    // The boot task used to run a hardcoded "CPMINCORES 10" powercfg string. It kept enforcing
    // that stale value after the code moved on, so the task must call back into the service.
    [Fact]
    public void TheBootTaskCannotEnforceAStaleValue()
    {
        var src = Service();
        Assert.DoesNotContain("SUB_PROCESSOR CPMINCORES 10", src);
        Assert.Contains("--reapply-parking", src);

        // ...and the flag has to actually be handled, or the task is a no-op.
        Assert.Contains("--reapply-parking", App());
        Assert.Contains("ReapplyCoreParkingAsync", App());
    }
    // Parked performance state is an ENUM, not a percentage: 0 = No Preference, 1 = Deepest,
    // 2 = Lightest. Writing the shared 0 floor here would silently mean "no preference" and do
    // nothing at all, which is the same trap the old CPMINCORES = 0 comment warned about.
    [Fact]
    public void ParkedPerformanceStateUsesItsOwnEnumNotTheFloor()
    {
        var src = Service();
        Assert.Contains("CpParkedPerfStateGuid", src);
        Assert.Contains("ParkedPerfDeepest", src);
        Assert.Contains("ParkedPerfDeepest           = 1", src);

        // It must be paired with its own value, never handed the floor.
        Assert.Contains("(CpParkedPerfStateGuid,              ParkedPerfDeepest", src);
        Assert.DoesNotContain("(CpParkedPerfStateGuid,              floorPercent,", src);
    }

    // Off does NOT mean "Windows default" for min cores. Balanced ships AC=100, and 100 means
    // nothing is ever parked while plugged in. 5 keeps light parking instead of none (when the
    // plan's own value from before isn't known; Core/CoreEfficiencyOffRules.cs).
    [Fact]
    public void TurningItOffLeavesMinCoresAtFivePercent()
    {
        var src = Service();
        Assert.Contains("MinCoresWhenDisabled       = 5", src);

        int off = src.IndexOf("public Task<TweakResult> DisableForcedCoreParking", StringComparison.Ordinal);
        Assert.True(off > 0);
        Assert.Contains("int plans = PutBackPlans();", src[off..(off + 1500)]);

        int m = src.IndexOf("private static int PutBackValue", StringComparison.Ordinal);
        Assert.True(m > 0);
        Assert.Contains("OffValue:            guid == CpMinCoresGuid ? MinCoresWhenDisabled : (int?)null,", src[m..(m + 2500)]);
    }

    // Max Life's min cores: both AC and DC, on the active plan (Power Saver, right after the switch).
    // It used to claim every scheme as well, through a registry loop Windows refuses.
    [Fact]
    public void MaxLifeMinCoresIsWrittenForBothAcAndDcOnTheActivePlan()
    {
        var src = Service();
        int m = src.IndexOf("public static void SetMinCoresOnActivePlan", StringComparison.Ordinal);
        Assert.True(m > 0);

        var body = src[m..src.IndexOf("private static int ApplyViaPowercfg", m, StringComparison.Ordinal)];
        Assert.Contains("setacvalueindex", body);
        Assert.Contains("setdcvalueindex", body);
        Assert.Contains("SCHEME_CURRENT", body);
        Assert.DoesNotContain("GetSubKeyNames", body);
        Assert.DoesNotContain("SetMinCoresEverywhere", src);   // the old name promised every plan
    }

    // Max Life is a battery mode, not a parking mode, so it has to drive min cores itself
    // rather than depending on the Core Efficiency toggle being on.
    [Fact]
    public void MaxBatteryLifeParksIndependentlyOfTheCoreEfficiencyToggle()
    {
        var vm = Read("src", "Systema", "ViewModels", "VisualViewModel.cs");

        // Every Max Life path must set it, not just the button.
        int calls = 0;
        for (int i = vm.IndexOf("SetMinCoresOnActivePlan(0)", StringComparison.Ordinal); i >= 0;
                 i = vm.IndexOf("SetMinCoresOnActivePlan(0)", i + 1, StringComparison.Ordinal)) calls++;
        Assert.True(calls >= 2, "expected every Max Life path to park; found " + calls);
    }

    // Deleting the registry override looks like the way to restore a default, but writes to
    // PowerSchemes are refused even elevated ("Requested registry access is not allowed" on all
    // 2020 schemes in the live log). The deletes silently failed, so the clock floor and parked
    // P-state stayed pinned after a disable. Putting back goes through powercfg, by plan GUID.
    [Fact]
    public void DisableRestoresDefaultsThroughPowercfgNotRegistryDeletes()
    {
        var src = Service();
        int m = src.IndexOf("private static int PutBackValue", StringComparison.Ordinal);
        Assert.True(m > 0);
        var body = src[m..(m + 2500)];

        // Reads the real default rather than inventing one, and writes both rails of that plan.
        Assert.Contains("WindowsDefault(", body);
        Assert.Contains("/setacvalueindex {plan}", body);
        Assert.Contains("/setdcvalueindex {plan}", body);
    }

    // Every setting apply touches must be restorable, or "off" leaves something behind.
    [Fact]
    public void RestorationCoversEverySettingApplyWrites()
    {
        var src = Service();
        int m = src.IndexOf("private static int PutBackPlans()", StringComparison.Ordinal);
        var body = src[m..(m + 2500)];

        // It iterates the same list apply uses, rather than a hand-copied subset that can drift.
        Assert.Contains("ParkingSettings(", body);

        // Min cores is the one deliberate exception: unknown goes to 5 instead.
        Assert.Contains("MinCoresWhenDisabled", src);
    }

    // Windows ships min cores asymmetric on hybrid: class 0 (E-cores) AC=100, class 1 (P-cores)
    // AC=0. Keep the cheap cores available, park the expensive ones. Driving BOTH to 0 parks the
    // E-cores too, so background work lands on a P-core instead and draws MORE power for the same
    // work. The floor stays small (10, about one core on an 8-E-core chip) so the rest still park.
    [Fact]
    public void HybridKeepsSomeEcoresAwakeWhilePcoresParkFreely()
    {
        var src = Service();
        Assert.Contains("HybridEcoreFloorPercent", src);
        Assert.Contains("IsHybridCpu", src);

        int m = src.IndexOf("ParkingSettings(int floorPercent)", StringComparison.Ordinal);
        Assert.True(m > 0);
        var body = src[m..(m + 1400)];

        // Class 0 gets the hybrid-aware value; class 1 always gets the full floor.
        Assert.Contains("hybrid ? HybridEcoreFloorPercent() : floorPercent", body);
        Assert.Contains("floorPercent == 0 && IsHybridCpu()", body);
        Assert.Contains("(CpMinCoresClass1Guid,               floorPercent,", body);

        // Non-hybrid must be unaffected: every core is class 0 there.
        Assert.Contains("floorPercent == 0 && IsHybridCpu()", body);
    }

    // A FIXED percentage does not scale: 10% is about one E-core on an 8-E-core chip, two on a
    // 16-E-core one, three on a 32. The reserve should be one core on every chip, so it is
    // computed from the real count and rounded UP, which survives Windows truncating rather
    // than rounding when it turns the percentage into a core count.
    [Fact]
    public void TheEcoreReserveIsOneCoreRegardlessOfCoreCount()
    {
        var src = Service();
        Assert.Contains("CountEcoreLogicalProcessors", src);

        int m = src.IndexOf("private static int HybridEcoreFloorPercent", StringComparison.Ordinal);
        Assert.True(m > 0);
        var body = src[m..(m + 900)];

        Assert.Contains("Math.Ceiling(100.0 / n)", body);   // scales with the chip
        Assert.Contains("if (n <= 0) return 0;", body);     // homogeneous CPU keeps the plain floor
    }
    // Short-running threads are the background work you want off the P-cores. Sending them to the
    // efficient cores keeps P-cores idle, and idle is what parking acts on, so this feeds the
    // existing mechanism rather than adding a second one.
    [Fact]
    public void ShortRunningThreadsArePushedToTheEfficientCores()
    {
        var src = Service();
        Assert.Contains("CpShortThreadPolicyGuid", src);

        // 4 = Prefer efficient, NOT 3 = Efficient. 3 is a hard constraint: with the E-cores
        // saturated, threads queue instead of spilling to a free P-core. "Prefer" keeps the spill
        // path, which is what makes this cost no throughput.
        Assert.Contains("ShortThreadPreferEfficient = 4", src);
        Assert.Contains("(CpShortThreadPolicyGuid, ShortThreadPreferEfficient", src);

        // The GENERAL heterogeneous policy must stay untouched: forcing every thread onto the
        // efficient cores would genuinely cost performance.
        Assert.DoesNotContain("93b8b6dc-0698-4d1c-9ee4-0644e900c85d", src);
    }

    // Meaningless on a homogeneous CPU, so it must not be written there.
    [Fact]
    public void TheShortThreadPolicyIsHybridOnly()
    {
        var src = Service();
        int m = src.IndexOf("ParkingSettings(int floorPercent)", StringComparison.Ordinal);
        int end = src.IndexOf("return settings.ToArray();", m, StringComparison.Ordinal);
        var body = src[m..end];

        int add = body.IndexOf("settings.Add((CpShortThreadPolicyGuid", StringComparison.Ordinal);
        Assert.True(add > 0, "short-thread policy is not conditionally added");
        Assert.Contains("if (hybrid)", body[..add]);
    }
    // Parking decides how many cores sleep; these decide how hard the awake ones work, which on a
    // laptop is where most of the heat comes from.
    [Fact]
    public void HeatReductionSettingsAreApplied()
    {
        var src = Service();

        // Turbo is the biggest heat source on a mobile chip. Efficient Aggressive (4) still
        // boosts, unlike Disabled (0) or Enabled (1), so responsiveness survives.
        Assert.Contains("BoostEfficientAggressive = 4", src);

        // EPP differs by rail on purpose: unplugged leans harder on efficiency.
        Assert.Contains("EppAc = 25", src);
        Assert.Contains("EppDc = 58", src);

        // The parking timers stay at Windows' defaults. Forcing them faster parked every idle
        // core at once and then had to unpark them all on the next spike, which hitched games
        // and saved no heat: these control how fast cores park, never how many.
        Assert.Contains("DecreaseIdeal        = 0", src);
        Assert.Contains("DecreaseTimeDefault = 10", src);
        Assert.Contains("IdleScalingOn     = 1", src);
    }

    // 0.7.401, the user's values: plugged in below Windows' 33 so the CPU answers faster than
    // stock; on battery a little past Windows' 50 toward efficiency. Was 50/70, slower than stock.
    [Theory]
    [InlineData("381b4222-f694-41f0-9685-ff5bb260df2e")]   // Balanced
    [InlineData("a1841308-3541-4fab-bc81-f71556f20b4a")]   // Power saver
    public void EnergyPreference_Is25PluggedIn_And58OnBattery(string plan)
    {
        var epp = CoreParkingService.SettingsFor(plan).Single(s => s.Guid == "36687f9e-e3a5-4dbf-b1dc-15eb381c6863");
        Assert.Equal((25, 58), (epp.Ac, epp.Dc));
    }

    [Fact]
    public void TheCardSaysPluggedInIsFaster()
    {
        var view = Read("src", "Systema", "Views", "ToolsView.xaml");
        Assert.Contains("up faster than with Windows' own setting", view);
        Assert.Contains("little toward saving power", view);
    }

    // EPP is 25 on AC and 58 on DC, so a single shared value per setting cannot express it.
    [Fact]
    public void SettingsCarrySeparateAcAndDcValues()
    {
        var src = Service();
        Assert.Contains("(string Guid, int Ac, int Dc)[] ParkingSettings", src);
        Assert.Contains("(CpEppPolicyGuid,       EppAc,                    EppDc)", src);

        // ...and both rails are actually written, not just AC.
        int m = src.IndexOf("private static int ApplyViaPowercfg", StringComparison.Ordinal);
        var body = src[m..(m + 2200)];
        Assert.Contains("{guid} {ac}", body);
        Assert.Contains("{guid} {dc}", body);
    }

    // Max processor state and the latency-sensitivity hints cut heat by making the machine
    // genuinely slower to respond, which is the trade this feature must not make.
    [Fact]
    public void TheLatencyCostingSettingsAreNotTouched()
    {
        var src = Service();
        Assert.DoesNotContain("bc5038f7-23e0-4960-96da-33abaf5935ec", src);   // Maximum processor state
        Assert.DoesNotContain("619b7505-003b-4e82-b7a6-4dd29c300971", src);   // Latency sensitivity hint perf
        Assert.DoesNotContain("5d76a2ca-e8c0-402f-a133-2158492d58ad", src);   // Processor idle disable
    }
    // Hybrid detection used "SELECT NumberOfEfficiencyClasses FROM Win32_Processor", which throws
    // "Invalid query" where that property is not in the WMI schema. It therefore threw on every
    // machine, always returned false, and the hybrid handling never ran once, silently, while
    // logging a line that looked like a normal non-hybrid result.
    [Fact]
    public void HybridDetectionDoesNotUseTheBrokenWmiQuery()
    {
        var src = Service();
        // Ban the API that would run it, not the words: the comment above the fix names the old
        // query on purpose so nobody reintroduces it.
        Assert.DoesNotContain("ManagementObjectSearcher", src);
        Assert.DoesNotContain("searcher.Get()", src);

        // One source of truth: the same enumeration that counts the E-cores.
        int m = src.IndexOf("static bool IsHybridCpu", StringComparison.Ordinal);
        Assert.True(m > 0);
        Assert.Contains("CountEcoreLogicalProcessors() > 0", src[m..(m + 900)]);
    }

    // Windows refuses registry writes to the power plans even elevated, so the loops that tried
    // them across 2,020 plans only cost time and warnings (and one had a typo so it never even
    // tried). They're gone: every write goes through powercfg.
    [Fact]
    public void NothingWritesThePowerPlansInTheRegistry()
    {
        var src = Service();
        foreach (var write in new[] { "CreateSubKey(", ".SetValue(", ".DeleteValue(", "writable: true", "RemoveCoreParkingOverrides", "WriteSchemeValue" })
            Assert.DoesNotContain(write, src);
    }
    // Enable used to report failure when the boot task failed, even though the settings had
    // already applied. The caller only recorded the feature as enabled on success, so the values
    // were live while nothing tracked them: no startup re-apply, no plan-change watch.
    [Fact]
    public void EnableSucceedsOnSettingsNotOnTheBootTask()
    {
        var src = Service();
        int m = src.IndexOf("public Task<TweakResult> EnableForcedCoreParking", StringComparison.Ordinal);
        Assert.True(m > 0);
        var body = src[m..(m + 1800)];

        Assert.DoesNotContain("taskResult.Success ? TweakResult.Ok(msg) : TweakResult.Fail(msg)", body);
        Assert.Contains("if (applied == 0)", body);   // the only real failure
    }

    // The registry loop is refused on every scheme, so reporting ITS count told the user
    // "enforced on 0 power scheme(s)" straight after a successful apply.
    [Fact]
    public void ApplyReportsWhatPowercfgWroteNotTheRefusedRegistryCount()
    {
        var src = Service();
        Assert.Contains("int applied = ApplyViaPowercfg", src);
        Assert.Contains("private static int ApplyViaPowercfg", src);

        int m = src.IndexOf("private static int ApplyCoreParking", StringComparison.Ordinal);
        int e = src.IndexOf("public static void SetMinCoresOnActivePlan", m, StringComparison.Ordinal);
        Assert.True(m > 0 && e > m);
        var body = src[m..e];
        Assert.Contains("return applied;", body);
        Assert.DoesNotContain("return updated;", body);
    }

    // A third-party tuner can reset the values WITHIN the plan you are already on, leaving the
    // GUID identical. Watching only the GUID would never notice.
    [Fact]
    public void ValueResetsAreDetectedNotJustPlanSwitches()
    {
        var src = Service();
        int m = src.IndexOf("private void CheckPlanChanged", StringComparison.Ordinal);
        Assert.True(m > 0);
        var body = src[m..(m + 2600)];

        Assert.Contains("drifted", body);
        Assert.Contains("ReadActiveSchemeValue", body);
    }

    // On hybrid, class 1 is the P-cores and their Windows default is already 0. Writing the
    // disabled floor of 5 there would make P-cores park LESS than on a clean machine.
    [Fact]
    public void DisableDoesNotRaiseThePcoreFloorAboveStock()
    {
        var src = Service();
        int m = src.IndexOf("private static int PutBackValue", StringComparison.Ordinal);
        Assert.True(m > 0);
        var body = src[m..(m + 2500)];
        Assert.Contains("guid == CpMinCoresGuid ? MinCoresWhenDisabled", body);   // class 0 only
        Assert.DoesNotContain("CpMinCoresClass1Guid ? MinCoresWhenDisabled", body);

        // Max life's write is class 0 only too.
        int s = src.IndexOf("public static void SetMinCoresOnActivePlan", StringComparison.Ordinal);
        var max = src[s..src.IndexOf("private static int ApplyViaPowercfg", s, StringComparison.Ordinal)];
        Assert.Contains("CpMinCoresGuid", max);
        Assert.DoesNotContain("CpMinCoresClass1Guid", max);
    }
}

internal static class PathExt
{
    public static string[] Concat2(this string[] head, string[] tail)
    {
        var all = new string[head.Length + tail.Length];
        head.CopyTo(all, 0);
        tail.CopyTo(all, head.Length);
        return all;
    }
}
