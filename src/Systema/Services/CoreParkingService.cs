// ════════════════════════════════════════════════════════════════════════════
// CoreParkingService.cs  ·  Core Efficiency: park more cores, run the rest cooler
// ════════════════════════════════════════════════════════════════════════════
//
// This drives SIXTEEN power settings, not one, in three groups:
//
//   Parking      how many cores sleep, how deeply, and how fast they get there:
//                min cores (per efficiency class), the latency-hint "ready" pool,
//                parked performance state, decrease policy and decrease time.
//
//   Waking       how fast sleeping cores come back when work arrives (0.7.400):
//                increase policy, increase time and the overutilization threshold.
//                Every sleeping core wakes at once, as soon as the awake ones get
//                busy, and they still go back to sleep gradually once it's quiet.
//
//   Heat         how hard the AWAKE cores work, which on a laptop is where most
//                of the heat comes from: boost mode, energy performance
//                preference, the clock floor, and idle threshold scaling.
//
// HOW VALUES ACTUALLY GET WRITTEN
//   Direct registry writes to HKLM\...\Power\User\PowerSchemes are REFUSED even
//   from an elevated process. Every write goes through powercfg, which can address
//   any plan by its GUID (SCHEME_CURRENT for the active one). Reads come straight
//   from the registry, which IS readable. (There used to be registry write loops
//   "across every scheme"; they never wrote anything and are gone.)
//
//   Because writes target the ACTIVE plan, switching plans lands on an
//   unconfigured one. Three things re-apply: the app at startup, the
//   SystemaCoreParking boot task, and a watch that fires on plan changes and on
//   another tool resetting the values in place.
//
// ON / OFF
//   On   every setting written to the active plan; min cores 0 (see the hybrid
//        note in ParkingSettings, where E-cores deliberately keep a slice awake).
//        EXCEPT High Performance and Ultimate Performance: those get their best
//        performance instead (PerformancePlanSettings), fixed by GUID at every
//        start (older versions slowed them down) and kept that way by the watch.
//        Before the first write to a plan, that plan's own values are kept
//        (PlanOriginals in Core/CoreEfficiencyOffRules.cs).
//   Off  EVERY plan on the PC goes through Core/CoreEfficiencyOffRules.cs, not
//        just the active one: the watch put the values into each plan that was
//        active. Plans Core Efficiency changed get their own values back, or
//        Windows' own per-scheme default (DefaultPowerSchemeValues) where unknown,
//        EXCEPT class-0 min cores which then goes to 5. That is deliberate and
//        not the Windows default: Balanced ships AC=100, and 100 means nothing
//        ever parks while plugged in. High Performance and Ultimate are left at
//        full speed, and plans Core Efficiency never touched are left alone.
//
// A NOTE ON COMMENTS IN THIS FILE
//   "Keep the PC awake" was broken for months because a comment here asserted
//   something false about an API and everyone believed it. If you change what a
//   setting does, change the comment in the same commit.
//
// RELATED FILES
//   ToolsViewModel.cs  — Core Efficiency toggle on the Tools tab
//   VisualViewModel.cs — Max Life battery mode also drives min cores to 0
// ════════════════════════════════════════════════════════════════════════════

using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.Win32;
using Systema.Core;

namespace Systema.Services;

/// <summary>
/// Core Efficiency: parks idle CPU cores and lowers what the awake ones cost.
///
/// See the file header for the full setting list and how writes actually land.
/// The short version: sixteen power settings, written to the ACTIVE plan through
/// powercfg because direct registry writes are refused, and re-applied at startup,
/// at boot, and whenever the plan changes or the values are reset by something else.
/// Turning it off puts back every plan it changed (Core/CoreEfficiencyOffRules.cs).
/// </summary>
public class CoreParkingService
{
    // GUID constants for the power-scheme settings hierarchy
    // Processor power management sub-group
    private const string ProcessorPowerSubGroupGuid = "54533251-82be-4824-96c1-47b60b740d00";
    // Core parking minimum cores setting
    private const string CpMinCoresGuid = "0cc5b647-c1df-4637-891a-dec35c318583";

    // Efficiency class 1. Per Microsoft: a HIGHER efficiency class means greater performance and
    // less efficiency, so class 1 is the P-cores and class 0 (the base setting above) is the
    // E-cores. Windows keeps a SEPARATE min-cores floor per class, so setting only the base
    // one leaves the P-cores pinned awake on exactly the machines that benefit most from
    // parking them. Absent on non-hybrid CPUs, where the write simply creates a key Windows
    // ignores.
    private const string CpMinCoresClass1Guid = "0cc5b647-c1df-4637-891a-dec35c318584";

    // "Latency sensitivity hint min unparked cores/packages" — the pool Windows holds unparked
    // and READY to service latency hints. Left at its default it quietly re-floats cores that
    // min-cores just released, which is why min-cores alone does not park as deeply as expected.
    private const string CpLatencyHintMinUnparkedGuid = "616cdaa5-695e-4545-97ad-97dc2d1bdd88";
    private const string CpLatencyHintMinUnparkedClass1Guid = "616cdaa5-695e-4545-97ad-97dc2d1bdd89";

    // Minimum processor state — what ParkControl calls "frequency scaling". Parking decides how
    // many cores are awake; this decides how far the awake ones may clock DOWN. Windows ships
    // Balanced at 5%, which holds a floor under the clocks and blunts the parking work. At 0 the
    // cores are free to drop to their lowest state.
    private const string ProcThrottleMinGuid       = "893dee8e-2bef-41e0-89c6-b55d0929964c";
    private const string ProcThrottleMinClass1Guid = "893dee8e-2bef-41e0-89c6-b55d0929964d";


    // What P-state a core sits at WHILE PARKED. At default ("No Preference") a parked core can
    // still idle high, so parking costs the OS scheduling width without collecting the power
    // saving. Deepest costs nothing measurable: by definition the core is not running work.
    //
    // This is an ENUM, not a percentage: 0 = No Preference, 1 = Deepest, 2 = Lightest. Writing 0
    // here would silently mean "no preference" and do nothing, which is the same trap the old
    // CPMINCORES = 0 comment warned about. It therefore carries its own value rather than the
    // shared floor.
    private const string CpParkedPerfStateGuid       = "447235c7-6a8d-4cc0-8e24-9eaf70b96e2b";
    private const string CpParkedPerfStateClass1Guid = "447235c7-6a8d-4cc0-8e24-9eaf70b96e2c";
    private const int    ParkedPerfDeepest           = 1;

    // "Heterogeneous short running thread scheduling policy". Short-running threads are the
    // background work you want off the P-cores: send them to the efficient cores and the P-cores
    // stay idle, which is the state parking acts on. This feeds the parking mechanism rather than
    // being a second one.
    //
    // Values: 0 All processors, 1 Performant, 2 Prefer performant, 3 Efficient,
    //         4 Prefer efficient, 5 Automatic.
    //
    // 4 rather than 3 deliberately. "Efficient processors" is a hard constraint, so if the E-cores
    // are saturated threads queue instead of spilling onto a free P-core. "Prefer" keeps the spill
    // path, which is what makes this free rather than a throughput trade.
    //
    // The GENERAL heterogeneous thread scheduling policy (93b8b6dc-...) is deliberately untouched:
    // pushing every thread to the efficient cores would genuinely cost performance.
    private const string CpShortThreadPolicyGuid    = "bae08b81-2d5e-4688-ad6a-13243356654b";
    private const int    ShortThreadPreferEfficient = 4;

    // What min cores (efficiency class 0) goes back to when Core Efficiency is switched OFF and the
    // plan's own value from before isn't known.
    //
    // NOTE: this is a deliberate choice, not the Windows default. Balanced actually ships
    // min cores at AC=100 / DC=10, and AC=100 means no core is ever parked while plugged in.
    // 5 leaves light parking in place instead of switching parking off entirely, which is the
    // requested off-state. Every OTHER setting goes back to the plan's own value, or to its true
    // Windows default when that isn't known (Core/CoreEfficiencyOffRules.cs).
    private const int    MinCoresWhenDisabled       = 5;


    // ── Hybrid policy ─────────────────────────────────────────────────────────
    //
    // Windows' own defaults for min cores are deliberately ASYMMETRIC on hybrid chips:
    //     class 0 (E-cores) AC=100  → keep them all awake
    //     class 1 (P-cores) AC=0    → let them all park
    //
    // That is the power-optimal arrangement, and it is worth copying rather than overriding.
    // Parking the E-cores does not save power: background work still has to run somewhere, and
    // with no E-core available it lands on a P-core, which draws far more for the same work. So
    // driving BOTH classes to 0 produces more heat, not less.
    //
    // On hybrid we therefore keep a slice of E-cores awake and let every P-core park. 10 is
    // Microsoft's own battery-side default for this setting, so it is a blessed value for "park
    // hard but keep a little capacity", and on a typical 8-E-core chip it leaves about one core
    // available to absorb background work.
    //
    // On a NON-hybrid CPU every core is class 0, there is no cheap tier to preserve, and the
    // floor goes to 0 as before.
    private const int HybridEcoreMinCores = 10;

    private static bool? _isHybridCache;


    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationship, IntPtr buffer, ref uint returnedLength);

    /// <summary>
    /// Logical processors in the LOWEST efficiency class, i.e. the E-cores. 0 on a homogeneous CPU.
    /// Per Microsoft, a higher efficiency class means greater performance and less efficiency, so
    /// the lowest class is the efficient tier.
    /// </summary>
    private static int CountEcoreLogicalProcessors()
    {
        try
        {
            const int RelationProcessorCore = 0;
            uint size = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref size);
            if (size == 0) return 0;

            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref size)) return 0;

                // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX (x64):
                //   +0 DWORD Relationship, +4 DWORD Size, +8 PROCESSOR_RELATIONSHIP
                //   PROCESSOR_RELATIONSHIP: +0 BYTE Flags, +1 BYTE EfficiencyClass,
                //                           +22 WORD GroupCount, +24 GROUP_AFFINITY (Mask first)
                var cores = new List<(byte cls, ulong mask)>();
                int offset = 0;
                while (offset + 8 <= (int)size)
                {
                    int  rel     = Marshal.ReadInt32(buf, offset);
                    uint recSize = (uint)Marshal.ReadInt32(buf, offset + 4);
                    if (recSize == 0) break;

                    if (rel == RelationProcessorCore)
                    {
                        byte cls  = Marshal.ReadByte(buf, offset + 8 + 1);
                        ulong m   = (ulong)Marshal.ReadInt64(buf, offset + 8 + 24);
                        cores.Add((cls, m));
                    }
                    offset += (int)recSize;
                }

                if (cores.Count == 0) return 0;
                byte lowest = cores.Min(c => c.cls);
                if (lowest == cores.Max(c => c.cls)) return 0;   // homogeneous

                int logical = 0;
                foreach (var (cls, m) in cores)
                    if (cls == lowest) logical += System.Numerics.BitOperations.PopCount(m);
                return logical;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch (Exception ex)
        {
            LoggerService.Instance.Warn("CoreParkingService", $"E-core count failed: {ex.Message}");
            return 0;
        }
    }

    /// <summary>
    /// The min-cores percentage for the E-core class: the SMALLEST value that still leaves one
    /// core schedulable. A fixed percentage does not scale, which is the whole problem: 10% is
    /// about one core on an 8-E-core chip but two on a 16-E-core one and three on a 32, reserving
    /// more capacity the bigger the CPU gets, for no benefit. Computing it from the actual count
    /// pins the reserve at one core on every chip.
    ///
    /// Rounded UP so the floor survives even if Windows truncates rather than rounds when turning
    /// the percentage into a core count.
    ///
    /// Assumes the per-class percentage is of that class's cores, which is the sensible reading
    /// given Windows keeps a separate setting per class.
    /// </summary>
    private static int HybridEcoreFloorPercent()
    {
        int n = CountEcoreLogicalProcessors();
        if (n <= 0) return 0;

        int pct = (int)Math.Ceiling(100.0 / n);
        LoggerService.Instance.Info("CoreParkingService",
            $"{n} E-core logical processor(s); reserving {pct}% (~1 core) so light work has somewhere cheap to land.");
        return Math.Clamp(pct, 1, 100);
    }
    /// <summary>True when the CPU exposes more than one efficiency class (P-cores + E-cores).</summary>
    internal static bool IsHybridCpu()
    {
        if (_isHybridCache is { } cached) return cached;

        // Asks the same API that counts the E-cores rather than a separate WMI query, because
        // the WMI route was silently broken: "SELECT NumberOfEfficiencyClasses FROM
        // Win32_Processor" throws "Invalid query" where that property is not in the schema, so
        // detection threw on EVERY machine, always returned false, and the hybrid handling never
        // ran once. One source of truth now, and it is the one already proven by the E-core count.
        bool hybrid = CountEcoreLogicalProcessors() > 0;

        _isHybridCache = hybrid;
        LoggerService.Instance.Info("CoreParkingService",
            hybrid ? "Hybrid CPU detected, keeping some E-cores awake so work does not spill onto P-cores."
                   : "Non-hybrid CPU, all cores share one parking floor.");
        return hybrid;
    }
    /// <summary>
    /// Every setting Systema writes, paired with the value it gets, so apply and remove cannot
    /// drift apart. Most take the shared floor; parked performance state takes its own enum.
    /// </summary>
    // ── Heat-reduction settings (all CPUs) ────────────────────────────────────
    //
    // Parking decides how many cores sleep. These decide how hard the awake ones work, which on a
    // laptop is where most of the heat actually comes from. Each value was chosen against the
    // real default read off a machine, and each enum was read rather than assumed.

    // Turbo is the single biggest heat source on a mobile chip. "Efficient Aggressive" still
    // boosts, but along the CPU's efficiency-aware path instead of chasing peak clocks.
    // 0 Disabled, 1 Enabled, 2 Aggressive (default), 3 Efficient Enabled, 4 Efficient Aggressive.
    private const string CpBoostModeGuid        = "be337238-0d82-4146-a960-4f3749d470c7";
    private const int    BoostEfficientAggressive = 4;

    // Energy performance preference: 0 = all performance, 100 = all efficiency. Windows ships 33
    // on AC and 50 on battery. The higher it is, the more slowly the CPU speeds up when work
    // arrives and the lower it clocks, which you feel as a small lag when you start something.
    //
    // Plugged in it sits BELOW Windows' own, so the CPU answers faster than stock: power from the
    // outlet pays for responsiveness, and parking, the efficient boost and the 0% clock floor
    // still keep an idle machine cool. On battery it leans a little past Windows toward
    // efficiency. Values picked by the user on 2026-12-03 (0.7.401); before that they were 50
    // and 70, slower to respond than stock Windows on both. EarlierValues keeps those so turning
    // Core Efficiency off still recognises them in a plan that hasn't been active since.
    private const string CpEppPolicyGuid = "36687f9e-e3a5-4dbf-b1dc-15eb381c6863";
    private const int    EppAc = 25;
    private const int    EppDc = 58;   // unplugged, a little past Windows (50) toward efficiency

    // How many cores to park in one step when load drops, and how long a core must look idle
    // before it is parked. Both sit at Windows' own defaults, deliberately.
    //
    // Systema used to force "All possible" (2) on a halved 5-second timer, reasoning that parking
    // costs nothing because only UNparking has latency. That is wrong in the way that matters:
    // dumping every idle core at once means the next load spike has to unpark them all, so the
    // machine ends up living in the unpark path instead of avoiding it. Measured on an i7-11800H
    // mid-game, parked cores swung 6 -> 12 -> 6 -> 10 -> 12 -> 4 inside fifteen seconds and the
    // game hitched on every swing.
    //
    // These two control only HOW FAST cores park, never how many. Depth still comes from min
    // cores (0%) and the deepest parked P-state, both untouched, so every core still parks. It
    // just happens gradually once idle is sustained rather than all at once, which is precisely
    // what Windows' hysteresis exists for. They stay in the table rather than being dropped so
    // that machines already carrying the old aggressive values get actively healed back.
    //
    // 0 Ideal, 1 Single core, 2 All possible cores, 3 One eighth cores.
    private const string CpDecreasePolicyGuid = "71021b41-c749-4d21-be74-a00f335d582b";
    private const int    DecreaseIdeal        = 0;

    private const string CpDecreaseTimeGuid  = "dfd10d17-d5eb-45dd-877a-9a34ddd15c82";
    private const int    DecreaseTimeDefault = 10;

    // ── Waking under load (0.7.400) ───────────────────────────────────────────
    //
    // The other direction from the note above, and the one that costs nothing at idle. Windows'
    // Balanced wakes parked cores cautiously: the number it thinks is ideal, only after three
    // checks, and only once the awake cores are 85% busy. Measured on an i7-11800H under a sudden
    // full load, 2 to 4 of 16 logical processors stayed parked at times with work queued for all
    // of them. So when work arrives, every sleeping core now wakes at once, at the first check,
    // once the awake ones are 60% busy (Windows' own High Performance line). Parking stays exactly
    // as gradual as before (decrease policy and time above), so cores still go back to sleep once
    // it's quiet: waking all at once and sleeping gradually keeps them awake through bursty work,
    // the opposite of the old swing, which came from PARKING all at once.
    //
    // Increase policy values: 0 Ideal, 1 Single core, 2 All possible cores, 3 One eighth cores.
    private const string CpIncreasePolicyGuid = "c7be0679-2817-4d69-9d02-519a537ed0c6";
    private const int    IncreaseAllPossible  = 2;

    // In parking check intervals. 1 is the shortest Windows accepts; Balanced uses 3.
    private const string CpIncreaseTimeGuid  = "2ddd5a84-5a71-437e-912a-db0b8c788732";
    private const int    IncreaseTimeFastest = 1;

    // How busy an awake core gets before it counts as overworked and more cores wake. Balanced
    // uses 85; Windows' High Performance plan uses 60.
    private const string CpOverUtilizationGuid = "943c8cb6-6f93-4227-ad87-e9a3feec08d1";
    private const int    OverUtilizationEarly  = 60;

    // Scales the idle-entry thresholds with load so cores reach deeper C-states sooner.
    // 0 Disable scaling (default), 1 Enable scaling.
    private const string CpIdleScalingGuid = "6c2993b0-8f48-481f-bcc6-00dd2742aa06";
    private const int    IdleScalingOn     = 1;

    private static (string Guid, int Ac, int Dc)[] ParkingSettings(int floorPercent)
    {
        // Hybrid handling only applies when actually parking (floor 0), not on the disable path.
        bool hybrid = floorPercent == 0 && IsHybridCpu();

        // Class 0 is the E-cores on a hybrid chip. Parking those pushes background work onto
        // P-cores, which costs MORE power for the same work, so they keep a slice awake.
        // On non-hybrid every core is class 0 and there is no cheap tier to protect.
        int class0 = hybrid ? HybridEcoreFloorPercent() : floorPercent;

        var settings = new List<(string Guid, int Ac, int Dc)>
        {
            (CpMinCoresGuid,                     class0,       class0),
            (CpMinCoresClass1Guid,               floorPercent, floorPercent),
            (CpLatencyHintMinUnparkedGuid,       floorPercent, floorPercent),
            (CpLatencyHintMinUnparkedClass1Guid, floorPercent, floorPercent),
            (ProcThrottleMinGuid,                floorPercent, floorPercent),
            (ProcThrottleMinClass1Guid,          floorPercent, floorPercent),
            (CpParkedPerfStateGuid,              ParkedPerfDeepest, ParkedPerfDeepest),
            (CpParkedPerfStateClass1Guid,        ParkedPerfDeepest, ParkedPerfDeepest),

            (CpBoostModeGuid,       BoostEfficientAggressive, BoostEfficientAggressive),
            (CpEppPolicyGuid,       EppAc,                    EppDc),
            (CpDecreasePolicyGuid,  DecreaseIdeal,            DecreaseIdeal),
            (CpDecreaseTimeGuid,    DecreaseTimeDefault,      DecreaseTimeDefault),
            (CpIdleScalingGuid,     IdleScalingOn,            IdleScalingOn),

            // Waking under load: all at once, at the first check, once the awake cores are busy.
            (CpIncreasePolicyGuid,  IncreaseAllPossible,      IncreaseAllPossible),
            (CpIncreaseTimeGuid,    IncreaseTimeFastest,      IncreaseTimeFastest),
            (CpOverUtilizationGuid, OverUtilizationEarly,     OverUtilizationEarly),
        };

        // Hybrid only. On a homogeneous CPU there is no efficient tier to prefer, so writing it
        // would be noise at best and a scheduling hint pointing nowhere at worst.
        if (hybrid)
            settings.Add((CpShortThreadPolicyGuid, ShortThreadPreferEfficient, ShortThreadPreferEfficient));

        return settings.ToArray();
    }

    // ── High Performance and Ultimate Performance: full speed, never efficiency ──
    //
    // Picking one of those plans means you asked for speed. Older versions wrote the efficiency
    // values into whichever plan was active, these two included: cores parked, clocks floored at
    // 0%, efficient boost, EPP 50. So while Core Efficiency is on, these two get their best
    // performance instead, every time they're applied, and the plan watch puts it back if
    // anything changes it. Values are Windows' own High Performance ones, raised to the maximum
    // where Windows leaves room (P-core parking, the latency pool, the battery clock floor).
    private static (string Guid, int Ac, int Dc)[] PerformancePlanSettings()
    {
        var settings = new List<(string Guid, int Ac, int Dc)>
        {
            (CpMinCoresGuid,                     100, 100),   // no core ever parks
            (CpMinCoresClass1Guid,               100, 100),
            (CpLatencyHintMinUnparkedGuid,       100, 100),
            (CpLatencyHintMinUnparkedClass1Guid, 100, 100),
            (ProcThrottleMinGuid,                100, 100),   // clocks never floored
            (ProcThrottleMinClass1Guid,          100, 100),
            (CpParkedPerfStateGuid,              0,   0),     // No Preference, Windows' own
            (CpParkedPerfStateClass1Guid,        0,   0),
            (CpBoostModeGuid,                    BoostAggressive, BoostAggressive),
            (CpEppPolicyGuid,                    0,   0),     // all performance
            (CpDecreasePolicyGuid,               DecreaseIdeal, DecreaseIdeal),
            (CpDecreaseTimeGuid,                 HighPerformanceDecreaseTime, HighPerformanceDecreaseTime),
            (CpIdleScalingGuid,                  IdleScalingOff, IdleScalingOff),
            // Nothing parks here (min cores 100%), but should anything ever park, it wakes as fast as
            // it can: listed so a plan another tool slowed gets put right.
            (CpIncreasePolicyGuid,               IncreaseAllPossible, IncreaseAllPossible),
            (CpIncreaseTimeGuid,                 IncreaseTimeFastest, IncreaseTimeFastest),
            (CpOverUtilizationGuid,              OverUtilizationEarly, OverUtilizationEarly),   // Windows' own on High Performance
        };

        // Hybrid only, as for efficiency: Automatic is Windows' own, and lets short background
        // threads keep using the efficient cores instead of interrupting a game on the P-cores.
        if (IsHybridCpu())
            settings.Add((CpShortThreadPolicyGuid, ShortThreadAutomatic, ShortThreadAutomatic));

        return settings.ToArray();
    }

    private const int BoostAggressive             = 2;    // Windows' own on High Performance
    private const int HighPerformanceDecreaseTime = 20;   // ditto
    private const int IdleScalingOff              = 0;    // ditto
    private const int ShortThreadAutomatic        = 5;    // ditto

    /// <summary>
    /// What Core Efficiency writes into a plan: High Performance and Ultimate Performance get their
    /// best performance (<see cref="PerformancePlanSettings"/>), every other plan gets efficiency.
    /// </summary>
    internal static (string Guid, int Ac, int Dc)[] SettingsFor(string? schemeGuid) =>
        PowerPlanService.IsPerformanceScheme(schemeGuid) ? PerformancePlanSettings() : ParkingSettings(floorPercent: 0);

    /// <summary>
    /// The settings only Core Efficiency sets this way (energy preference 25/58, or 50/70 from an
    /// older version, and efficient aggressive boost): a plan holding both, on AC and DC, carries
    /// its values.
    /// </summary>
    private static readonly string[] CoreEfficiencyMarkers = { CpEppPolicyGuid, CpBoostModeGuid };

    /// <summary>
    /// Values an older version of Core Efficiency wrote where this one writes something else. A
    /// plan that hasn't been active since an update still holds them, and off must know they're
    /// Core Efficiency's, not your own choice, or it would leave them. Add a line whenever a
    /// value in <see cref="ParkingSettings"/> changes.
    /// </summary>
    private static readonly (string Guid, int Ac, int Dc)[] EarlierValues =
    {
        (CpEppPolicyGuid, 50, 70),   // energy preference before 0.7.401
    };

    private const string PowerSchemesRoot =
        @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";

    private const string TaskName = "SystemaCoreParking";

    private static readonly LoggerService _log = LoggerService.Instance;

    // ── Public API ────────────────────────────────────────────────────────────

    /// <summary>
    /// Returns true when the SystemaCoreParking scheduled task exists, which is the
    /// definitive indicator that Systema is actively enforcing core parking.
    /// Asked through the Task Scheduler API (the library the watchdog and startup list use): the
    /// System tweaks page asks every second while it's open, and each answer used to start
    /// schtasks.exe.
    /// </summary>
    public bool IsCoreParkingEnforced()
    {
        try
        {
            using var ts = new Microsoft.Win32.TaskScheduler.TaskService();
            return ts.GetTask(TaskName) != null;
        }
        catch (Exception ex)
        {
            _log.Warn("CoreParkingService", $"IsCoreParkingEnforced check failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Turns Core Efficiency on.
    ///
    /// Writes every parking and heat setting to the ACTIVE plan through powercfg, then creates
    /// the SystemaCoreParking task so it is re-applied at boot.
    ///
    /// Succeeds when the SETTINGS applied, not when the task did. Those are separate outcomes and
    /// conflating them left the feature half-on: the values were live, but the caller saw a
    /// failure, so it never recorded the feature as enabled, which meant no startup re-apply and
    /// no plan-change watch. A missing task costs one re-apply at boot, which the app's own
    /// startup path already covers. Silently applied-but-not-tracked is far worse.
    /// </summary>
    public Task<TweakResult> EnableForcedCoreParking() => Task.Run(() =>
    {
        try
        {
            HealPerformancePlans();   // High Performance / Ultimate back at full speed, active or not
            int applied = ApplyCoreParking(minCoresPercent: 0);
            TweakResult taskResult = CreateScheduledTask();

            if (applied == 0)
                return TweakResult.Fail(
                    "Core parking could not be applied: no settings were written to the active plan.");

            string msg = taskResult.Success
                ? $"Core efficiency on. {applied} setting(s) applied to the active plan, re-applied at boot."
                : $"Core efficiency on. {applied} setting(s) applied to the active plan, but the boot task " +
                  $"could not be created ({taskResult.Message}), so it re-applies when Systema next starts.";

            if (!taskResult.Success)
                _log.Warn("CoreParkingService", $"Settings applied but boot task failed: {taskResult.Message}");

            return TweakResult.Ok(msg);
        }
        catch (Exception ex)
        {
            _log.Error("CoreParkingService", "EnableForcedCoreParking failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    /// <summary>
    /// Turns Core Efficiency off: puts back every plan it changed, not just the active one
    /// (<see cref="PutBackPlans"/>, Core/CoreEfficiencyOffRules.cs), and deletes the
    /// SystemaCoreParking scheduled task. High Performance and Ultimate stay at full speed.
    /// </summary>
    public Task<TweakResult> DisableForcedCoreParking() => Task.Run(() =>
    {
        try
        {
            int plans = PutBackPlans();
            DeleteScheduledTask();

            // It used to count the refused registry deletes, so it said "removed across 0" plans
            // after every successful turn-off.
            string msg = plans switch
            {
                0 => "Core efficiency off. No power plan needed putting back. Startup task removed.",
                1 => "Core efficiency off. 1 power plan put back. Startup task removed.",
                _ => $"Core efficiency off. {plans} power plans put back. Startup task removed.",
            };
            _log.Info("CoreParkingService", msg);
            return TweakResult.Ok(msg);
        }
        catch (Exception ex)
        {
            _log.Error("CoreParkingService", "DisableForcedCoreParking failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    // ── Turning off: every plan, by the rules ─────────────────────────────────
    //
    // The watch writes Core Efficiency's values into whichever plan becomes active, so by the time
    // it's turned off they can be in Balanced, Power Saver (Max life picks it) and a PC maker's plan.
    // Each plan on the PC goes through CoreEfficiencyOffRules.DecidePlan, and each value of a plan
    // being put back through DecideSetting. powercfg addresses a plan by GUID, active or not.

    /// <summary>
    /// Puts back every plan Core Efficiency changed: its own values where they were kept, otherwise
    /// Windows' default (class-0 min cores 5). Plans it never touched, and High Performance and
    /// Ultimate, are left alone. Returns how many plans were put back.
    /// </summary>
    private static int PutBackPlans()
    {
        var settings  = new SettingsService();
        var kept      = PlanOriginals.Parse(settings.CoreEfficiencyOriginals);
        var values    = ParkingSettings(floorPercent: 0);   // what Core Efficiency writes into a plan
        string active = ActiveSchemeGuid();
        int plansPutBack = 0;

        foreach (string plan in PlansOnThisPc())
        {
            kept.TryGetValue(plan, out var recorded);
            var decision = CoreEfficiencyOffRules.DecidePlan(new PlanOffFacts(
                IsPerformancePlan:       PowerPlanService.IsPerformanceScheme(plan),
                HasRecordedValues:       recorded != null,
                HasCoreEfficiencyValues: new Lazy<bool>(() => CoreEfficiencyOffRules.HasCoreEfficiencyValues(
                    values, CoreEfficiencyMarkers, (guid, ac) => ReadSchemeValue(plan, guid, ac), EarlierValues))));
            if (decision.Action != PlanOffAction.PutBack) continue;

            int writes = 0;
            foreach (var (guid, ac, dc) in values)
            {
                int?[]? before = null;
                recorded?.TryGetValue(guid, out before);
                writes += PutBackValue(plan, guid, ac: true,  coreEfficiencyValue: ac, recorded: before?[0]);
                writes += PutBackValue(plan, guid, ac: false, coreEfficiencyValue: dc, recorded: before?[1]);
            }
            if (writes == 0) continue;

            plansPutBack++;
            if (string.Equals(plan, active, StringComparison.OrdinalIgnoreCase))
                RunPowercfg("/setactive SCHEME_CURRENT");   // live now, not at the next switch
            _log.Info("CoreParkingService", $"Core efficiency off: plan {plan} put back ({decision.Rule}), {writes} value(s).");
        }

        settings.CoreEfficiencyOriginals = "";   // every kept plan has been through the rules
        return plansPutBack;
    }

    /// <summary>One value (AC or DC) of one plan, by the setting rules. Returns 1 when it wrote.</summary>
    private static int PutBackValue(string plan, string guid, bool ac, int coreEfficiencyValue, int? recorded)
    {
        int? live = ReadSchemeValue(plan, guid, ac);
        var d = CoreEfficiencyOffRules.DecideSetting(new SettingOffFacts(
            Live:                live,
            CoreEfficiencyValue: coreEfficiencyValue,
            Recorded:            recorded,
            // Class 0 ONLY. On a hybrid chip class 1 is the P-cores, whose Windows default is
            // already 0 (park freely). Writing 5 there would RAISE the floor above stock and make
            // P-cores park less after a disable than on a clean machine. Class 1 goes back to its
            // own value or Windows' default like every other setting.
            OffValue:            guid == CpMinCoresGuid ? MinCoresWhenDisabled : (int?)null,
            WindowsDefault:      WindowsDefault(guid, plan, ac) ?? WindowsDefault(guid, BalancedSchemeGuid, ac),
            // An older version's value (EarlierValues) is still Core Efficiency's, not a choice of yours.
            LiveIsAnOlderValue:  live is int l && EarlierValues.Any(e =>
                                     string.Equals(e.Guid, guid, StringComparison.OrdinalIgnoreCase) && (ac ? e.Ac : e.Dc) == l)));
        if (d.Write is not int value || value == live) return 0;

        RunPowercfg(ac
            ? $"/setacvalueindex {plan} {ProcessorPowerSubGroupGuid} {guid} {value}"
            : $"/setdcvalueindex {plan} {ProcessorPowerSubGroupGuid} {guid} {value}");
        return 1;
    }

    /// <summary>Every power plan on the PC, by GUID. The key is readable even though it isn't writable.</summary>
    private static List<string> PlansOnThisPc()
    {
        try
        {
            using var schemes = Registry.LocalMachine.OpenSubKey(PowerSchemesRoot, writable: false);
            return schemes?.GetSubKeyNames().Where(name => Guid.TryParse(name, out _)).ToList() ?? new List<string>();
        }
        catch { return new List<string>(); }
    }

    /// <summary>
    /// Keeps a plan's own values before Core Efficiency first writes to it (first record wins, per
    /// setting), so turning it off can put them back. A setting added to the table later (the
    /// three waking settings in 0.7.400) is kept the first time it's about to be written, from the
    /// plan's own value, since Core Efficiency never touched it before. Not from the SYSTEM boot
    /// task: its settings would land in SYSTEM's profile, not the user's.
    /// </summary>
    private static void KeepPlanValues(string plan, (string Guid, int Ac, int Dc)[] values)
    {
        try
        {
            if (System.Security.Principal.WindowsIdentity.GetCurrent().IsSystem) return;
            var settings = new SettingsService();
            var kept = PlanOriginals.Parse(settings.CoreEfficiencyOriginals);
            Func<string, bool, int?> read = (guid, ac) => ReadSchemeValue(plan, guid, ac);
            if (kept.TryGetValue(plan, out var had))
            {
                var notYetKept = values.Where(v => !had.ContainsKey(v.Guid)).ToArray();
                if (notYetKept.Length == 0) return;
                foreach (var (guid, pair) in PlanOriginals.Capture(notYetKept, read, EarlierValues)) had[guid] = pair;
            }
            else
            {
                kept[plan] = PlanOriginals.Capture(values, read, EarlierValues);
            }
            settings.CoreEfficiencyOriginals = PlanOriginals.Format(kept);
        }
        catch (Exception ex)
        {
            _log.Warn("CoreParkingService", $"Could not keep plan {plan}'s own values: {ex.Message}");
        }
    }

    /// <summary>
    /// Re-applies the core-parking values to the live power scheme without

    // ── Power-plan change re-enforcement ──────────────────────────────────────
    //
    // Everything is written through powercfg against SCHEME_CURRENT, which means the values live
    // on the plan that was active when they were applied. Switch plans and the new one is
    // unconfigured: parking silently reverts to Windows' defaults until the next app start.
    //
    // That happens more often than it sounds. Unplugging can switch plans on its own, Systema's
    // own Max Life battery mode deliberately switches to Power Saver, and vendor utilities
    // (Dell, Lenovo, Armoury Crate) swap plans on power-source changes. Applying at startup and
    // boot only was not enough.
    //
    // Two triggers, because neither catches everything: PowerModeChanged fires promptly on
    // plug/unplug but not when other software swaps plans on AC, and the poll catches those. The
    // poll is one registry read, so a short interval costs nothing.

    private System.Threading.Timer? _planWatch;
    private string _lastSeenScheme = "";
    private Func<bool>? _isEnabled;
    private bool _watchStarted;

    /// <summary>
    /// Starts watching for power-plan changes and re-applies the parking values when one happens.
    /// <paramref name="isEnabled"/> is checked each time so the watch goes quiet when the feature
    /// is switched off, without needing to be torn down.
    /// </summary>
    public void StartPlanWatch(Func<bool> isEnabled)
    {
        if (_watchStarted) return;
        _watchStarted   = true;
        _isEnabled      = isEnabled;
        _lastSeenScheme = ActiveSchemeGuid();

        try { Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged; }
        catch (Exception ex) { _log.Warn("CoreParkingService", $"PowerModeChanged hook failed: {ex.Message}"); }

        _planWatch = new System.Threading.Timer(
            _ => CheckPlanChanged("poll"), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));

        _log.Info("CoreParkingService", "Watching for power-plan changes to re-enforce parking.");
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        // A plug/unplug often switches the plan, but Windows does it a moment AFTER the event,
        // so sampling immediately would still see the old plan.
        if (e.Mode != Microsoft.Win32.PowerModes.StatusChange) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(3000);
            CheckPlanChanged("power source changed");
        });
    }

    private void CheckPlanChanged(string reason)
    {
        try
        {
            if (_isEnabled?.Invoke() != true) return;

            string now = ActiveSchemeGuid();
            bool planSwitched = !string.Equals(now, _lastSeenScheme, StringComparison.OrdinalIgnoreCase);

            // A changed plan GUID is not the only way the values go away. OEM tuners (Dell Power
            // Manager, Intel DTT, Armoury Crate and friends) reset settings WITHIN the plan you
            // are already on, leaving the GUID identical while the values are gone. Watching only
            // the GUID would never notice.
            //
            // Every setting is checked, not one sentinel. The old check read back min cores alone,
            // so an OEM tool that stamped on the parking timers or the parked P-state while
            // leaving min cores intact was completely invisible to it.
            //
            // A missing value (null) is deliberately NOT drift. A setting that cannot be written
            // on this hardware would never read back, and re-applying every 15 seconds forever is
            // worse than leaving it alone. A plan switch is caught by the GUID check regardless.
            // The values this plan should hold: full speed on High Performance and Ultimate (so a
            // tool that slows those down gets put right too), efficiency on every other plan.
            string? drifted = null;
            if (!planSwitched)
            {
                foreach (var (guid, ac, dc) in SettingsFor(now))
                {
                    int? liveAc = ReadActiveSchemeValue(guid, ac: true);
                    if (liveAc.HasValue && liveAc.Value != ac)
                    {
                        drifted = $"{guid} AC is {liveAc.Value}, expected {ac}";
                        break;
                    }

                    int? liveDc = ReadActiveSchemeValue(guid, ac: false);
                    if (liveDc.HasValue && liveDc.Value != dc)
                    {
                        drifted = $"{guid} DC is {liveDc.Value}, expected {dc}";
                        break;
                    }
                }
            }

            if (!planSwitched && drifted == null) return;

            _lastSeenScheme = now;
            bool performance = PowerPlanService.IsPerformanceScheme(now);
            _log.Info("CoreParkingService",
                planSwitched
                    ? (performance
                        ? $"Power plan changed ({reason}) to High Performance or Ultimate: keeping it at full speed."
                        : $"Power plan changed ({reason}), re-applying parking to the new plan.")
                    : $"Parking value reset by something else ({reason}): {drifted}. Re-applying.");
            ApplyCoreParking(minCoresPercent: 0);
        }
        catch (Exception ex) { _log.Warn("CoreParkingService", $"Plan-change re-apply failed: {ex.Message}"); }
    }

    /// <summary>Reads one setting's current value from the active plan, or null if unset.</summary>
    private static int? ReadActiveSchemeValue(string settingGuid, bool ac) =>
        ReadSchemeValue(ActiveSchemeGuid(), settingGuid, ac);

    /// <summary>Reads one setting's value from one plan, or null if the plan doesn't set it.</summary>
    private static int? ReadSchemeValue(string schemeGuid, string settingGuid, bool ac)
    {
        try
        {
            string path = $@"{PowerSchemesRoot}\{schemeGuid}\{ProcessorPowerSubGroupGuid}\{settingGuid}";
            using var key = Registry.LocalMachine.OpenSubKey(path, writable: false);
            return key?.GetValue(ac ? "ACSettingIndex" : "DCSettingIndex") as int?;
        }
        catch { return null; }
    }

    /// <summary>
    /// Puts High Performance and Ultimate Performance at full speed by GUID, whether or not they're
    /// the active plan: older versions wrote the efficiency values into whatever plan was active,
    /// these two included. Reads first and writes only what differs, so once they're right this is
    /// reads only. powercfg can address a plan by GUID, active or not.
    /// </summary>
    /// <returns>How many plans needed fixing.</returns>
    private static int HealPerformancePlans()
    {
        int healed = 0;
        try
        {
            string active = ActiveSchemeGuid();
            foreach (string scheme in PowerPlanService.PerformanceSchemesOnThisPc())
            {
                int writes = 0;
                foreach (var (guid, ac, dc) in PerformancePlanSettings())
                {
                    if (ReadSchemeValue(scheme, guid, ac: true) != ac)
                    {
                        RunPowercfg($"/setacvalueindex {scheme} {ProcessorPowerSubGroupGuid} {guid} {ac}");
                        writes++;
                    }
                    if (ReadSchemeValue(scheme, guid, ac: false) != dc)
                    {
                        RunPowercfg($"/setdcvalueindex {scheme} {ProcessorPowerSubGroupGuid} {guid} {dc}");
                        writes++;
                    }
                }
                if (writes == 0) continue;

                healed++;
                if (string.Equals(scheme, active, StringComparison.OrdinalIgnoreCase))
                    RunPowercfg("/setactive SCHEME_CURRENT");   // live now, not at the next switch
                _log.Info("CoreParkingService", $"Plan {scheme} (High Performance / Ultimate) put back at full speed: {writes} value(s).");
            }
        }
        catch (Exception ex) { _log.Warn("CoreParkingService", $"Full-speed fix for High Performance / Ultimate failed: {ex.Message}"); }
        return healed;
    }

    /// <summary>
    /// Re-applies the core-parking values to the live power scheme without
    /// recreating the scheduled task. Called on every app startup (after a short
    /// delay) when the setting is enabled, because the ONSTART scheduled task runs
    /// as SYSTEM against SYSTEM's active scheme — which often differs from the
    /// signed-in user's scheme, so it silently no-ops. Re-applying from the running
    /// (user-context, elevated) app guarantees the user's active scheme is corrected
    /// after every reboot or third-party power-plan reset.
    /// </summary>
    public Task ReapplyCoreParkingAsync() => Task.Run(() =>
    {
        try
        {
            HealPerformancePlans();   // reads only, once they're right
            int n = ApplyCoreParking(minCoresPercent: 0);
            _log.Info("CoreParkingService", $"Core parking re-applied on startup ({n} setting(s) on the active plan).");
        }
        catch (Exception ex)
        {
            _log.Warn("CoreParkingService", $"Startup core-parking re-apply failed: {ex.Message}");
        }
    });

    // ── Registry helpers ──────────────────────────────────────────────────────

    /// <summary>
    /// Writes every setting to the ACTIVE plan via powercfg and returns how many were written.
    /// (A registry loop across every plan used to run first. Windows refuses those writes even
    /// elevated, so it never wrote anything; on a PC with 2,020 plans it cost about six seconds at
    /// every start.)
    /// </summary>
    private static int ApplyCoreParking(int minCoresPercent)
    {
        int applied = ApplyViaPowercfg(minCoresPercent);
        return applied;
    }

    /// <summary>
    /// Writes min cores (AC and DC, efficiency class 0) to <paramref name="percent"/> on the ACTIVE
    /// plan. Used by Max Life battery mode, which drives it to 0 whether or not Core Efficiency is
    /// on, right after switching to Power Saver. (Its old name and comment said "every scheme": the
    /// registry loop behind that was refused by Windows and never reached another plan.)
    /// </summary>
    public static void SetMinCoresOnActivePlan(int percent)
    {
        try
        {
            // Never on High Performance or Ultimate. Max life picked while plugged in with
            // Performance Mode on used to park every core of the High Performance plan; on
            // battery it switches to Power Saver first, which is the plan this is meant for.
            if (PowerPlanService.IsPerformanceScheme(ActiveSchemeGuid()))
            {
                LoggerService.Instance.Info("CoreParkingService", $"Min cores {percent}% not applied: High Performance / Ultimate is active and stays at full speed.");
                return;
            }

            RunPowercfg($"/setacvalueindex SCHEME_CURRENT {ProcessorPowerSubGroupGuid} {CpMinCoresGuid} {percent}");
            RunPowercfg($"/setdcvalueindex SCHEME_CURRENT {ProcessorPowerSubGroupGuid} {CpMinCoresGuid} {percent}");
            RunPowercfg("/setactive SCHEME_CURRENT");

            LoggerService.Instance.Info("CoreParkingService", $"Min cores set to {percent}% (AC and DC) on the active plan.");
        }
        catch (Exception ex)
        {
            LoggerService.Instance.Warn("CoreParkingService", $"SetMinCoresOnActivePlan({percent}) failed: {ex.Message}");
        }
    }

    /// <summary>Writes every setting to the ACTIVE plan and returns how many were written.
    /// This is the count that matters: a refused registry loop used to be counted instead, which
    /// told the user "enforced on 0 power scheme(s)" after a success.</summary>
    private static int ApplyViaPowercfg(int minCoresPercent)
    {
        int written = 0;
        try
        {
            // High Performance and Ultimate get their best performance, never the efficiency set.
            string active = ActiveSchemeGuid();
            bool performance = PowerPlanService.IsPerformanceScheme(active);
            var values = performance
                ? PerformancePlanSettings()
                : ParkingSettings(minCoresPercent);

            // Before the first write to this plan, keep its own values so off can put them back.
            if (!performance) KeepPlanValues(active, values);

            // Addressed by GUID, not alias: only CPMINCORES has a powercfg alias. The per-class
            // floor, the latency-hint pool, the clock floor and the parked P-state have none.
            foreach (var (guid, ac, dc) in values)
            {
                RunPowercfg($"/setacvalueindex SCHEME_CURRENT {ProcessorPowerSubGroupGuid} {guid} {ac}");
                RunPowercfg($"/setdcvalueindex SCHEME_CURRENT {ProcessorPowerSubGroupGuid} {guid} {dc}");
                written++;
            }
            RunPowercfg("/setactive SCHEME_CURRENT");
        }
        catch (Exception ex)
        {
            LoggerService.Instance.Warn("CoreParkingService",
                $"ApplyViaPowercfg failed: {ex.Message}");
        }
        return written;
    }


    // Windows' own per-scheme defaults live here, and this key IS readable even though the
    // PowerSchemes keys are not writable. That asymmetry is the whole reason removal has to go
    // through powercfg: we can read what the default should be, but we cannot delete the override
    // ourselves.
    private const string PowerSettingsRoot =
        @"SYSTEM\CurrentControlSet\Control\Power\PowerSettings";

    private const string BalancedSchemeGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";

    /// <summary>The GUID of the scheme currently active, read straight from the registry.</summary>
    private static string ActiveSchemeGuid()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(PowerSchemesRoot, writable: false);
            return k?.GetValue("ActivePowerScheme") as string ?? BalancedSchemeGuid;
        }
        catch { return BalancedSchemeGuid; }
    }

    /// <summary>Windows' shipped default for one setting under one scheme, or null if none.</summary>
    private static int? WindowsDefault(string settingGuid, string schemeGuid, bool ac)
    {
        try
        {
            string path = $@"{PowerSettingsRoot}\{ProcessorPowerSubGroupGuid}\{settingGuid}\DefaultPowerSchemeValues\{schemeGuid}";
            using var k = Registry.LocalMachine.OpenSubKey(path, writable: false);
            return k?.GetValue(ac ? "ACSettingIndex" : "DCSettingIndex") as int?;
        }
        catch { return null; }
    }

    private static void RunPowercfg(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = "powercfg.exe",
            Arguments              = args,
            UseShellExecute        = false,
            CreateNoWindow         = true
            // No output redirection — we don't use the output, and redirecting
            // without reading both streams can deadlock if buffers fill.
        };
        using var proc = Process.Start(psi);
        proc?.WaitForExit(10_000);
    }

    // ── Scheduled task helpers ────────────────────────────────────────────────

    /// <summary>
    /// Creates the SystemaCoreParking startup task that re-applies core parking
    /// settings each time the system boots, running as SYSTEM.
    /// The /F flag forces creation even if the task already exists.
    /// </summary>
    private TweakResult CreateScheduledTask()
    {
        try
        {
            // The task re-invokes Systema itself rather than chaining powercfg calls. Six settings
            // across AC and DC is twelve invocations, which overruns the schtasks /TR length limit,
            // and a hardcoded command string silently drifts from the code the moment the setting
            // list changes. It did exactly that: the task was still writing CPMINCORES 10 by name
            // after the values moved.
            string exe = Environment.ProcessPath ?? "";
            string taskAction = $"\\\"{exe}\\\" --reapply-parking";

            var psi = new ProcessStartInfo
            {
                FileName               = "schtasks.exe",
                Arguments              = $"/Create /TN \"{TaskName}\" /TR \"{taskAction}\" " +
                                         $"/SC ONSTART /RU SYSTEM /RL HIGHEST /F",
                UseShellExecute        = false,
                CreateNoWindow         = true
                // No output redirection — exit code alone determines success.
                // Redirecting without reading both streams can deadlock if buffers fill.
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return TweakResult.Fail("Failed to start schtasks.exe process.");

            bool exited = proc.WaitForExit(20_000);
            // Guard: WaitForExit returns false on timeout; ExitCode on a running process throws.
            if (!exited || !proc.HasExited)
                return TweakResult.Fail("Task creation timed out — schtasks.exe did not exit within 20 s.");

            if (proc.ExitCode == 0)
            {
                _log.Info("CoreParkingService", $"Scheduled task '{TaskName}' created.");
                return TweakResult.Ok($"Startup task '{TaskName}' created.");
            }

            _log.Warn("CoreParkingService", $"schtasks /Create exited {proc.ExitCode}");
            return TweakResult.Fail($"Task creation failed (exit code {proc.ExitCode}).");
        }
        catch (Exception ex)
        {
            _log.Error("CoreParkingService", "CreateScheduledTask failed", ex);
            return TweakResult.FromException(ex);
        }
    }

    /// <summary>
    /// Deletes the SystemaCoreParking scheduled task. Silently succeeds when the
    /// task does not exist.
    /// </summary>
    private void DeleteScheduledTask()
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName               = "schtasks.exe",
                Arguments              = $"/Delete /TN \"{TaskName}\" /F",
                UseShellExecute        = false,
                CreateNoWindow         = true
            };

            using var proc = Process.Start(psi);
            proc?.WaitForExit(10_000);

            _log.Info("CoreParkingService", $"Scheduled task '{TaskName}' deletion attempted.");
        }
        catch (Exception ex)
        {
            _log.Warn("CoreParkingService", $"DeleteScheduledTask failed: {ex.Message}");
        }
    }
}
