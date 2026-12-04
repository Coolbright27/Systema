// ════════════════════════════════════════════════════════════════════════════
// SystemStabilityService.cs  ·  Fast Startup and NTFS last-access tweaks
// ════════════════════════════════════════════════════════════════════════════
//
// Provides two stability-oriented system tweaks:
//
//   Fast Startup (HiberbootEnabled)
//     Windows Fast Startup is a hybrid shutdown that saves a kernel hibernation
//     snapshot on shutdown so the next boot is faster. The downside: it can
//     cause driver state corruption, prevent BIOS/UEFI updates from applying,
//     and interfere with dual-boot setups.
//     HiberbootEnabled = 0 → full shutdown (safer, more stable)
//     HiberbootEnabled = 1 → fast startup (default on most OEM systems)
//
//   NTFS Last-Access Timestamps (NtfsDisableLastAccessUpdate)
//     By default, NTFS updates the "last accessed" timestamp on every file
//     read. On HDDs and SSDs this creates unnecessary write amplification.
//     NtfsDisableLastAccessUpdate = 1 → user-managed disabled (timestamps off)
//     NtfsDisableLastAccessUpdate = 0 → user-managed enabled  (timestamps on)
//
// RELATED FILES
//   ToolsViewModel.cs  — Fast Startup and NTFS toggle on the Tools tab
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.Windows.Forms;
using Microsoft.Win32;
using Systema.Core;

namespace Systema.Services;

/// <summary>
/// Controls system stability tweaks: Fast Startup and NTFS last-access timestamp writes.
/// All registry writes target HKLM (requires admin — Systema always runs elevated).
/// </summary>
public class SystemStabilityService
{
    private static readonly LoggerService Log = LoggerService.Instance;

    // ── What each engine tweak replaced ──────────────────────────────────────
    // Every tweak used to write its value over whatever was there, and turning it off wrote the
    // Windows default back. So turning the engine off (or uninstalling) reset things people had
    // set themselves: Fast Startup and hibernation came back on for dual-booters and for anyone
    // who had turned hibernation off to free disk space.
    //
    // Now the first time a tweak changes a value it records what was there (or that nothing was)
    // under HKCU\Software\Systema\EngineDefaults, and turning it off puts exactly that back. Two
    // safety rules:
    //   * Only a value that still holds Systema's setting is touched on the way out. If the user
    //     or Windows has changed it since, it is theirs to keep.
    //   * With no record (an older version applied it), the Windows default goes back, which is
    //     what every version did before.
    internal const string OriginalsKey  = @"Software\Systema\EngineDefaults";   // HKCU, undo data
    internal const string AbsentMarker  = "\u0001absent";    // the value didn't exist
    internal const string UnknownMarker = "\u0001unknown";   // it already held Systema's setting

    internal enum Hive { LocalMachine, CurrentUser, Users }

    /// <summary>One registry value a tweak writes, and the Windows default used when nothing
    /// better is known (null = Windows ships without the value).</summary>
    internal sealed record TweakValue(Hive Hive, string Path, string Name, object Value,
                                      RegistryValueKind Kind, object? WindowsDefault)
    {
        /// <summary>Values older versions of the same tweak wrote. Still Systema's, not the user's:
        /// a PC upgrading from one of them must not have that value recorded as its original.</summary>
        public object[] PreviousValues { get; init; } = Array.Empty<object>();

        /// <summary>True when <paramref name="live"/> is a value Systema writes or wrote here.</summary>
        public bool IsSystemas(object? live) =>
            SameValue(live, Value) || PreviousValues.Any(p => SameValue(live, p));
    }

    internal enum RestoreOutcome { PutBack, WindowsDefault, LeftAlone }

    private static RegistryKey RootOf(Hive hive) => hive switch
    {
        Hive.LocalMachine => Registry.LocalMachine,
        Hive.Users        => Registry.Users,
        _                 => Registry.CurrentUser,
    };

    internal static string RecordName(TweakValue v) => $@"{v.Hive}\{v.Path}\{v.Name}";

    /// <summary>Same setting, whatever the stored type: DWORD 1 and string "1" both mean 1.</summary>
    internal static bool SameValue(object? a, object? b) =>
        a != null && b != null &&
        string.Equals(Convert.ToString(a, System.Globalization.CultureInfo.InvariantCulture),
                      Convert.ToString(b, System.Globalization.CultureInfo.InvariantCulture),
                      StringComparison.Ordinal);

    internal static object? ReadLive(TweakValue v)
    {
        using var key = RootOf(v.Hive).OpenSubKey(v.Path);
        return key?.GetValue(v.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    /// <summary>
    /// What to record before a tweak first replaces <paramref name="live"/>: the value itself, or
    /// <see cref="AbsentMarker"/> when there was none.
    /// <para>
    /// A value that already equals Systema's setting is the hard case. On a fresh install it is the
    /// user's own (a dual-booter's Fast Startup already off), so it is recorded as the original and
    /// goes back exactly. Only on the first run after <paramref name="upgradingWithoutRecords"/>
    /// (an older version applied the tweaks and kept no record) is it most likely Systema's own,
    /// so <see cref="UnknownMarker"/> is recorded and the Windows default goes back, as before.
    /// </para>
    /// </summary>
    internal static object RecordFor(object? live, object tweakValue, bool upgradingWithoutRecords) =>
        live == null                                           ? AbsentMarker
      : upgradingWithoutRecords && SameValue(live, tweakValue) ? UnknownMarker
      :                                                          live;

    /// <summary>The same, counting the tweak's older values as Systema's too.</summary>
    internal static object RecordFor(object? live, TweakValue v, bool upgradingWithoutRecords) =>
        live == null                                  ? AbsentMarker
      : upgradingWithoutRecords && v.IsSystemas(live) ? UnknownMarker
      :                                                 live;

    /// <summary>
    /// True for this whole process when it is the first run after upgrading from a version that
    /// applied engine tweaks without recording originals: no records exist yet, but an older
    /// version's engine settings do. Decided once, before the first record is written.
    /// </summary>
    private static readonly Lazy<bool> UpgradingWithoutRecords = new(() =>
    {
        try
        {
            using var store = Registry.CurrentUser.OpenSubKey(OriginalsKey);
            if (store != null) return false;   // records already exist: past the upgrade
            using var engine = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Systema\TaskSleep");
            return engine != null && new[] { "ForegroundBoostEnabled", "FasterShutdownEnabled", "FastStartupOffEnabled" }
                .Any(n => engine.GetValue(n) != null);
        }
        catch { return false; }
    });

    /// <summary>Records what the value is now, once. The first record wins, so re-applying the
    /// tweak later never records Systema's own setting as the original.</summary>
    private static void RecordOriginal(TweakValue v)
    {
        bool upgrading = UpgradingWithoutRecords.Value;   // before the store below may create the key
        RecordOriginalIn(OriginalsKey, v, upgrading);
    }

    /// <summary>
    /// The same record, kept in <paramref name="storeKey"/> (HKCU). Other features that replace
    /// registry values use it with a store of their own (No Telemetry Pro and "Disable suggestions
    /// &amp; nags" use <see cref="PolicyOriginalsKey"/>), so their records can't make the engine's
    /// upgrade check think its own records already exist.
    /// </summary>
    internal static void RecordOriginalIn(string storeKey, TweakValue v, bool upgradingWithoutRecords)
    {
        using var store = Registry.CurrentUser.CreateSubKey(storeKey, writable: true);
        string id = RecordName(v);
        if (store.GetValue(id) != null) return;

        using var key  = RootOf(v.Hive).OpenSubKey(v.Path);
        object?   live = key?.GetValue(v.Name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        object    rec  = RecordFor(live, v, upgradingWithoutRecords);
        store.SetValue(id, rec, rec is string s && (s == AbsentMarker || s == UnknownMarker)
                                    ? RegistryValueKind.String
                                    : key!.GetValueKind(v.Name));
    }

    /// <summary>True when <paramref name="storeKey"/> holds a record for any of <paramref name="values"/>.</summary>
    internal static bool HasAnyRecordIn(string storeKey, IEnumerable<TweakValue> values)
    {
        try
        {
            using var store = Registry.CurrentUser.OpenSubKey(storeKey);
            return store != null && values.Any(v => store.GetValue(RecordName(v)) != null);
        }
        catch { return false; }
    }

    /// <summary>HKCU store for the originals of the values No Telemetry Pro and "Disable suggestions
    /// &amp; nags" replace (undo data: SettingsService.UndoDataSubkeys).</summary>
    internal const string PolicyOriginalsKey = @"Software\Systema\PolicyDefaults";

    /// <summary>
    /// What's known about a feature's values (Core/FeatureOriginalsRules.cs decides): whether
    /// <paramref name="storeKey"/> holds records for them, whether the feature was on
    /// (<paramref name="wasOn"/>), and whether every one already holds Systema's setting.
    /// Registry reads only; never throws.
    /// </summary>
    internal static FeatureOriginalsDecision FeatureOriginals(string storeKey, IReadOnlyCollection<TweakValue> values, bool wasOn)
    {
        bool all;
        try { all = values.All(v => v.IsSystemas(ReadLive(v))); }
        catch { all = false; }
        return FeatureOriginalsRules.Decide(new FeatureOriginalsFacts(HasAnyRecordIn(storeKey, values), wasOn, all));
    }

    internal static void WriteValue(TweakValue v, object? data, RegistryValueKind kind)
    {
        if (data == null)
        {
            // Removing: a key that isn't there has nothing to remove, so it isn't created (an empty
            // policy key, like Edge's, is no use to anyone).
            using var existing = RootOf(v.Hive).OpenSubKey(v.Path, writable: true);
            existing?.DeleteValue(v.Name, throwOnMissingValue: false);
            return;
        }
        using var key = RootOf(v.Hive).CreateSubKey(v.Path, writable: true);
        key.SetValue(v.Name, data, kind);
    }

    /// <summary>Records the original (first time only), then writes Systema's setting.</summary>
    private static void ApplyValue(TweakValue v)
    {
        RecordOriginal(v);
        WriteValue(v, v.Value, v.Kind);
    }

    /// <summary>
    /// What turning a tweak off should do with one value. Pure, so the rules are testable:
    /// a value no longer holding Systema's setting is left alone; otherwise the recorded original
    /// goes back, or the Windows default when there is no usable record.
    /// </summary>
    internal static (RestoreOutcome Outcome, object? Data) PlanRestore(object? live, object? record, TweakValue v)
    {
        if (!v.IsSystemas(live))                            return (RestoreOutcome.LeftAlone, null);
        if (record is string s && s == AbsentMarker)        return (RestoreOutcome.PutBack, null);
        if (record != null && !(record is string u && u == UnknownMarker))
                                                            return (RestoreOutcome.PutBack, record);
        return (RestoreOutcome.WindowsDefault, v.WindowsDefault);
    }

    /// <summary>Puts back what the tweak replaced (see <see cref="PlanRestore"/>) and drops the record.</summary>
    private static RestoreOutcome RestoreValue(TweakValue v) => RestoreValueIn(OriginalsKey, v);

    /// <summary>The same, with the record kept in <paramref name="storeKey"/>.</summary>
    internal static RestoreOutcome RestoreValueIn(string storeKey, TweakValue v)
    {
        using var store  = Registry.CurrentUser.OpenSubKey(storeKey, writable: true);
        string    id     = RecordName(v);
        object?   record = store?.GetValue(id, null, RegistryValueOptions.DoNotExpandEnvironmentNames);

        var (outcome, data) = PlanRestore(ReadLive(v), record, v);
        if (outcome != RestoreOutcome.LeftAlone)
        {
            // A recorded original goes back with its own type (DWORD, SZ, EXPAND_SZ...); the
            // Windows default uses the tweak's type.
            var kind = outcome == RestoreOutcome.PutBack && data != null ? store!.GetValueKind(id) : v.Kind;
            WriteValue(v, data, kind);
        }
        store?.DeleteValue(id, throwOnMissingValue: false);
        return outcome;
    }

    internal static string Describe(RestoreOutcome o) => o switch
    {
        RestoreOutcome.PutBack        => "put back",
        RestoreOutcome.WindowsDefault => "set to the Windows default",
        _                             => "left as it is (changed since)",
    };

    /// <summary>Applies every value of a tweak, recording the originals first.</summary>
    private static TweakResult ApplyTweak(string what, string okMessage, params TweakValue[] values)
    {
        try
        {
            foreach (var v in values) ApplyValue(v);
            Log.Info("SystemStability", $"{what} on ({string.Join(", ", values.Select(v => $"{v.Name}={v.Value}"))})");
            return TweakResult.Ok(okMessage);
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", $"{what}: apply failed", ex);
            return TweakResult.FromException(ex);
        }
    }

    /// <summary>Turns a tweak off value by value (see <see cref="RestoreValue"/>).</summary>
    private static TweakResult RestoreTweak(string what, string okMessage, params TweakValue[] values)
    {
        try
        {
            var parts = new List<string>();
            foreach (var v in values) parts.Add($"{v.Name} {Describe(RestoreValue(v))}");
            Log.Info("SystemStability", $"{what} off: {string.Join(", ", parts)}");
            return TweakResult.Ok(okMessage);
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", $"{what}: restore failed", ex);
            return TweakResult.FromException(ex);
        }
    }

    // ── Fast Startup ──────────────────────────────────────────────────────────

    private const string HiberbootKey =
        @"SYSTEM\CurrentControlSet\Control\Session Manager\Power";

    /// <summary>
    /// Returns true when Fast Startup is disabled (HiberbootEnabled = 0).
    /// Returns false when it is enabled or the value is absent (default = enabled).
    /// </summary>
    public bool IsFastStartupDisabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(HiberbootKey);
            if (key?.GetValue("HiberbootEnabled") is int v)
                return v == 0;
            return false; // missing = default = fast startup on
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsFastStartupDisabled read failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Disables Fast Startup by setting <c>HiberbootEnabled=0</c> — that registry value IS the Fast
    /// Startup switch, so a full shutdown is guaranteed once it's 0.
    /// <para>
    /// It deliberately does NOT run <c>powercfg /hibernate off</c>. That older "authoritative" call
    /// removed the hiberfile, which disables Fast Startup as a side effect but ALSO kills manual
    /// hibernate and the Sleep → Hibernate feature (which needs the hiberfile present) — the two
    /// features fought, and Sleep → Hibernate silently lost after every reboot. Leaving hibernate
    /// available while Fast Startup is off is the correct, non-destructive result and lets both
    /// coexist. If HiberbootEnabled ever flips back, the System Tweaks reinforce re-applies it.
    /// </para>
    /// </summary>
    internal static readonly TweakValue FastStartupOff =
        new(Hive.LocalMachine, HiberbootKey, "HiberbootEnabled", 0, RegistryValueKind.DWord, WindowsDefault: 1);

    public Task<TweakResult> DisableFastStartupAsync() => Task.Run(() =>
        ApplyTweak("Fast Startup off (hibernate left intact)",
            "Fast Startup disabled. Windows will perform a full shutdown each time, " +
            "improving driver stability and ensuring firmware updates apply correctly.",
            FastStartupOff));

    /// <summary>
    /// Stops disabling Fast Startup: HiberbootEnabled goes back to what it was before Systema
    /// changed it (so it stays off for someone who had it off, a dual-booter for example).
    /// <para>
    /// Hibernation is never touched, in either direction. This used to run
    /// <c>powercfg /hibernate on</c>, which recreated a multi-GB hiberfil.sys for people who had
    /// turned hibernation off on purpose; and <c>/hibernate off</c> must never come back either
    /// (it broke Sleep → Hibernate). Fast Startup only works with hibernation on, so if it is off,
    /// this changes nothing anyone can see, which matches what they had.
    /// </para>
    /// </summary>
    public Task<TweakResult> EnableFastStartupAsync() => Task.Run(() =>
        RestoreTweak("Fast Startup off",
            "Fast Startup is back to how it was before Systema changed it.",
            FastStartupOff));

    // ── Responsiveness: Foreground Priority Boost ─────────────────────────────
    //
    // Win32PrioritySeparation controls how the scheduler splits CPU quantum
    // between foreground and background threads.
    //   2    = Windows default (fixed-length quantums, mild foreground bias)
    //   0x26 = short, variable, BOOSTED quantums for the foreground app — the
    //          active window stays responsive under background load. This is the
    //          value Windows itself uses for "Adjust for best performance of
    //          Programs." Pairs naturally with Task Sleep (which demotes the
    //          background side). Instant effect, no reboot, fully reversible.

    private const string PriorityControlKey =
        @"SYSTEM\CurrentControlSet\Control\PriorityControl";
    private const int ForegroundBoostValue       = 0x26; // 38
    private const int PrioritySeparationDefault   = 2;

    /// <summary>True when foreground priority boost is applied (Win32PrioritySeparation = 38).</summary>
    public bool IsForegroundBoostEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(PriorityControlKey);
            return key?.GetValue("Win32PrioritySeparation") is int v && v == ForegroundBoostValue;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsForegroundBoostEnabled read failed: {ex.Message}");
            return false;
        }
    }

    internal static readonly TweakValue ForegroundBoost =
        new(Hive.LocalMachine, PriorityControlKey, "Win32PrioritySeparation", ForegroundBoostValue,
            RegistryValueKind.DWord, WindowsDefault: PrioritySeparationDefault);

    public Task<TweakResult> EnableForegroundBoostAsync() => Task.Run(() =>
        ApplyTweak("Foreground priority boost",
            "Foreground priority boost enabled — the active window now gets more CPU time.",
            ForegroundBoost));

    /// <summary>Puts back the setting that was there before (Windows default 2 when unknown).</summary>
    public Task<TweakResult> DisableForegroundBoostAsync() => Task.Run(() =>
        RestoreTweak("Foreground priority boost",
            "Foreground priority boost off. Your previous setting is back.",
            ForegroundBoost));

    // ── Maximum System Responsiveness (MMCSS SystemResponsiveness) ─────────────
    // HKLM\...\Multimedia\SystemProfile\SystemResponsiveness sets the percentage of
    // CPU the MMCSS scheduler reserves for low-priority / background work. The Windows
    // desktop default is 20. Lowering it hands that reserve to multimedia and
    // foreground work, which can steady frame pacing under load. Requires a restart.
    //
    // 10, NOT 0 (0.7.393). Microsoft's MMCSS documentation: "Values below 10 and above 100 are
    // clamped to 20." Systema wrote 0, so the switch did nothing: on the dev PC the registry held
    // 0 and MMCSS itself reported 20 (AvQuerySystemResponsiveness, after a restart). 10 is the
    // fastest value Windows honours. An older Windows Embedded page says 0 was treated as 10;
    // either way 10 is the fastest, so 10 is right on every build. 0 stays one of Systema's own
    // values (PreviousValues), so upgrading PCs are moved to 10 and turning it off still works.
    //
    // HISTORICAL NOTE: Systema previously refused this value and actively healed any
    // 0 back to 20, because on older Windows builds 0 starved MMCSS's DWM presentation
    // boost and broke VSync / NVIDIA MPO. Per the user (2026-06-11) newer Windows
    // builds no longer regress, so it is offered here as an explicit, reversible,
    // opt-in System Tweak. GameBooster's old auto-heal now ADOPTS an existing 0 or 10 as
    // the user's choice instead of overwriting it (see GameBoosterService) — honouring the
    // "reflect current Windows state, never change it on launch" requirement.
    private const string MmSystemProfileKey =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const int SystemResponsivenessDefault = 20; // Windows desktop default
    internal const int SystemResponsivenessFastest = 10; // the lowest Windows honours (below 10 = 20)
    private const int SystemResponsivenessOld      = 0;  // what older versions wrote (Windows used 20)

    /// <summary>True when SystemResponsiveness is 10, the fastest Windows allows. An older
    /// version's 0 reads as off, so the engine and Auto Pilot move it to 10.</summary>
    public bool IsMaxResponsivenessEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MmSystemProfileKey);
            return key?.GetValue("SystemResponsiveness") is int v && v == SystemResponsivenessFastest;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsMaxResponsivenessEnabled read failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The SystemResponsiveness Windows is actually using, asked of MMCSS itself (it reads the
    /// registry once, at startup). Asked once per run: a throwaway thread joins the "Games" task
    /// and asks. Null when Windows won't say.
    /// </summary>
    public int? EffectiveSystemResponsiveness() => _effectiveResponsiveness.Value;

    private static readonly Lazy<int?> _effectiveResponsiveness = new(() =>
    {
        int? result = null;
        var t = new Thread(() =>
        {
            try
            {
                uint index = 0;
                IntPtr h = AvSetMmThreadCharacteristicsW("Games", ref index);
                if (h == IntPtr.Zero) return;
                try { if (AvQuerySystemResponsiveness(h, out uint v)) result = (int)v; }
                finally { AvRevertMmThreadCharacteristics(h); }
            }
            catch { /* avrt missing or refused: unknown */ }
        }) { IsBackground = true };
        t.Start();
        t.Join(TimeSpan.FromSeconds(2));
        return result;
    });

    [System.Runtime.InteropServices.DllImport("avrt.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [System.Runtime.InteropServices.DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvQuerySystemResponsiveness(IntPtr avrtHandle, out uint systemResponsivenessValue);

    [System.Runtime.InteropServices.DllImport("avrt.dll", SetLastError = true)]
    private static extern bool AvRevertMmThreadCharacteristics(IntPtr avrtHandle);

    internal static readonly TweakValue MaxResponsiveness =
        new(Hive.LocalMachine, MmSystemProfileKey, "SystemResponsiveness", SystemResponsivenessFastest,
            RegistryValueKind.DWord, WindowsDefault: SystemResponsivenessDefault)
        {
            PreviousValues = new object[] { SystemResponsivenessOld },
        };

    public Task<TweakResult> EnableMaxResponsivenessAsync() => Task.Run(() =>
        ApplyTweak("Maximum system responsiveness",
            "Maximum responsiveness on: SystemResponsiveness = 10, the fastest Windows allows. Restart your PC to apply.",
            MaxResponsiveness));

    /// <summary>Puts back the setting that was there before (Windows default 20 when unknown).</summary>
    public Task<TweakResult> DisableMaxResponsivenessAsync() => Task.Run(() =>
        RestoreTweak("Maximum system responsiveness",
            "Maximum responsiveness off. Your previous setting is back. Restart your PC to apply.",
            MaxResponsiveness));

    // ── Instant App Focus (ForegroundLockTimeout), RETIRED 0.7.393 ────────────
    // It set ForegroundLockTimeout (default 200000 ms) to 0, claiming launched apps would come to
    // the front sooner. An app you launch may always take the foreground, so it gave launches
    // nothing; 0 only lets any app take focus while you type (see RetireDeadTweaksAsync).
    private const string DesktopKey = @"Control Panel\Desktop";
    private const int    ForegroundLockDefault = 0x30D40; // 200000 ms (Windows default)
    private const uint   SPI_SETFOREGROUNDLOCKTIMEOUT = 0x2001;
    private const uint   SPIF_UPDATEINIFILE = 0x0001;
    private const uint   SPIF_SENDCHANGE    = 0x0002;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, UIntPtr pvParam, uint fWinIni);

    /// <summary>True when ForegroundLockTimeout is 0 (launched apps focus instantly).</summary>
    public bool IsInstantAppFocusEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DesktopKey);
            var raw = key?.GetValue("ForegroundLockTimeout");
            if (raw is int i) return i == 0;
            if (raw is string s && int.TryParse(s, out int v)) return v == 0;
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsInstantAppFocusEnabled read failed: {ex.Message}");
            return false;
        }
    }

    internal static readonly TweakValue InstantAppFocus =
        new(Hive.CurrentUser, DesktopKey, "ForegroundLockTimeout", 0, RegistryValueKind.DWord,
            WindowsDefault: ForegroundLockDefault);

    // Retired in 0.7.393 (see RetireDeadTweaksAsync): there's no way to turn it on any more. The
    // reading and the putting back stay, for the retirement and for uninstall.

    /// <summary>Puts back the setting that was there before (Windows default 200000 ms when unknown).</summary>
    public Task<TweakResult> DisableInstantAppFocusAsync() => Task.Run(() =>
    {
        var result = RestoreTweak("Instant app focus",
            "Instant app focus off. Your previous setting is back.",
            InstantAppFocus);
        ApplyForegroundLockLive();
        return result;
    });

    /// <summary>
    /// Tells Windows the current ForegroundLockTimeout so it applies without signing out. Only
    /// SPIF_SENDCHANGE, not SPIF_UPDATEINIFILE: the registry already holds the right value (or,
    /// when the original was "no value", none), and the ini flag would write one back.
    /// </summary>
    private static void ApplyForegroundLockLive()
    {
        try
        {
            var live = ReadLive(InstantAppFocus);
            int timeout = live is int i ? i
                        : live is string s && int.TryParse(s, out int p) ? p
                        : ForegroundLockDefault;
            SystemParametersInfo(SPI_SETFOREGROUNDLOCKTIMEOUT, 0, new UIntPtr((uint)timeout), SPIF_SENDCHANGE);
        }
        catch (Exception ex) { Log.Warn("SystemStability", $"ForegroundLockTimeout live apply failed: {ex.Message}"); }
    }

    // ── Instant Startup Apps (StartupDelayInMSec) ─────────────────────────────
    // After every boot / sign-in, Windows artificially delays your auto-start apps
    // (the Serialize\StartupDelayInMSec throttle — typically ~10 s) so the desktop
    // "settles" first. Setting it to 0 launches your startup apps immediately.
    // HKCU value, no admin needed, reversible (the value is deleted to restore the
    // Windows default delay).
    private const string StartupSerializeKey =
        @"Software\Microsoft\Windows\CurrentVersion\Explorer\Serialize";

    /// <summary>True when the Windows startup-app delay is removed (StartupDelayInMSec = 0).</summary>
    public bool IsStartupAppDelayDisabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupSerializeKey);
            return key?.GetValue("StartupDelayInMSec") is int v && v == 0;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsStartupAppDelayDisabled read failed: {ex.Message}");
            return false;
        }
    }

    internal static readonly TweakValue InstantStartupApps =
        new(Hive.CurrentUser, StartupSerializeKey, "StartupDelayInMSec", 0, RegistryValueKind.DWord,
            WindowsDefault: null);

    public Task<TweakResult> EnableInstantStartupAppsAsync() => Task.Run(() =>
    {
        try
        {
            ApplyValue(InstantStartupApps);
            // Verify it actually persisted. Explorer OWNS the Serialize key and
            // actively rewrites it during the logon sequence — if Systema applies this
            // while auto-launching mid-logon, Explorer clobbers our value moments later.
            // The ViewModel re-asserts this on a delay (after logon settles) to win that
            // race; the read-back here makes the clobber visible in the log.
            bool landed = IsStartupAppDelayDisabled();
            if (landed)
                Log.Info("SystemStability", "StartupDelayInMSec set to 0 — startup apps launch immediately after boot.");
            else
                Log.Warn("SystemStability", "StartupDelayInMSec write did not persist (Explorer rewrote the Serialize key during logon) — will be re-asserted after logon settles.");
            return TweakResult.Ok("Startup app delay removed — your startup apps now launch immediately after a reboot. Takes effect on the next boot.");
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", "EnableInstantStartupApps failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    /// <summary>Puts back the startup-app delay that was there before (the Windows default, no
    /// StartupDelayInMSec value, when unknown).</summary>
    public Task<TweakResult> DisableInstantStartupAppsAsync() => Task.Run(() =>
        RestoreTweak("Instant startup apps",
            "Startup app delay is back to how it was.",
            InstantStartupApps));

    // ── Network Throttling off (reinforces Maximum System Responsiveness) ──────
    // Windows throttles networking to ~10 packets/ms while any multimedia is playing
    // (NetworkThrottlingIndex, default 10) to keep audio smooth. Disabling it
    // (0xFFFFFFFF) hands full network throughput to the foreground app. Lives in the
    // SAME MMCSS SystemProfile key as SystemResponsiveness. Network-only — it does NOT
    // touch the GPU/DWM presentation path, so it is VSync-safe. Restart to apply.
    private const int NetworkThrottlingDisabled = unchecked((int)0xFFFFFFFF);
    private const int NetworkThrottlingDefault  = 10;

    /// <summary>True when network throttling is disabled (NetworkThrottlingIndex = 0xFFFFFFFF).</summary>
    public bool IsNetworkThrottlingDisabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MmSystemProfileKey);
            return key?.GetValue("NetworkThrottlingIndex") is int v && v == NetworkThrottlingDisabled;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsNetworkThrottlingDisabled read failed: {ex.Message}");
            return false;
        }
    }

    internal static readonly TweakValue NetworkThrottlingOff =
        new(Hive.LocalMachine, MmSystemProfileKey, "NetworkThrottlingIndex", NetworkThrottlingDisabled,
            RegistryValueKind.DWord, WindowsDefault: NetworkThrottlingDefault);

    public Task<TweakResult> EnableNetworkThrottlingOffAsync() => Task.Run(() =>
        ApplyTweak("Network throttling off",
            "Network throttling off — full network throughput for the foreground app. Restart to apply.",
            NetworkThrottlingOff));

    /// <summary>Puts back the setting that was there before (Windows default 10 when unknown).</summary>
    public Task<TweakResult> DisableNetworkThrottlingOffAsync() => Task.Run(() =>
        RestoreTweak("Network throttling off",
            "Network throttling is back to how it was. Restart to apply.",
            NetworkThrottlingOff));

    // ── Power Throttling off (reinforces Foreground Priority Boost) ────────────
    // Windows quietly down-clocks threads it deems background to save power. Disabling
    // Power Throttling (PowerThrottlingOff=1) keeps the foreground app at full clocks.
    // Applied on BOTH AC and battery — the boost stays on whatever the power source is
    // (it used to drop off on battery, which read as the toggle silently turning itself
    // off). Reversible (value removed on disable).
    private const string PowerThrottlingKey = @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling";

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus; public byte BatteryFlag; public byte BatteryLifePercent;
        public byte SystemStatusFlag; public int BatteryLifeTime; public int BatteryFullLifeTime;
    }
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS sps);

    /// <summary>True when running on battery (AC offline). Retained for callers that need
    /// the power source; Power Throttling off no longer gates on it (stays on either way).</summary>
    public static bool IsOnBatteryPower()
    {
        try { if (GetSystemPowerStatus(out var s)) return s.ACLineStatus == 0; }
        catch { /* default to AC on failure */ }
        return false;
    }

    /// <summary>True when Power Throttling is disabled (PowerThrottlingOff = 1).</summary>
    public bool IsPowerThrottlingDisabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(PowerThrottlingKey);
            return key?.GetValue("PowerThrottlingOff") is int v && v == 1;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsPowerThrottlingDisabled read failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>Disables Power Throttling (PowerThrottlingOff=1) on both AC and battery,
    /// so the foreground app keeps full clocks whatever the power source.</summary>
    internal static readonly TweakValue PowerThrottlingOff =
        new(Hive.LocalMachine, PowerThrottlingKey, "PowerThrottlingOff", 1, RegistryValueKind.DWord,
            WindowsDefault: null);

    /// <summary>Disables Power Throttling (PowerThrottlingOff=1) on both AC and battery,
    /// so the foreground app keeps full clocks whatever the power source.</summary>
    public Task<TweakResult> EnablePowerThrottlingOffAsync() => Task.Run(() =>
        ApplyTweak("Power Throttling off",
            "Power Throttling off — the foreground app runs at full clock speed on AC and battery.",
            PowerThrottlingOff));

    /// <summary>Puts back what was there before (Windows-managed Power Throttling when there's no
    /// record).</summary>
    public Task<TweakResult> DisablePowerThrottlingOffAsync() => Task.Run(() =>
        RestoreTweak("Power Throttling off",
            "Power Throttling is back to how it was.",
            PowerThrottlingOff));

    // ── Fast app close (reinforces the "instant" feel) ────────────────────────
    // Windows waits WaitToKillAppTimeout (default 20000 ms) for an app to close on
    // shutdown / sign-out before nudging it. Trimming to 4000 ms makes those feel
    // immediate while still giving apps a few seconds to save. HKCU REG_SZ, reversible.
    private const string WaitToKillAppFast    = "2000";
    private const string WaitToKillAppDefault = "20000";

    /// <summary>True when the app-close wait is trimmed (WaitToKillAppTimeout = 4000).</summary>
    public bool IsFastAppCloseEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DesktopKey);
            return key?.GetValue("WaitToKillAppTimeout") is string s && s == WaitToKillAppFast;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsFastAppCloseEnabled read failed: {ex.Message}");
            return false;
        }
    }

    internal static readonly TweakValue FastAppClose =
        new(Hive.CurrentUser, DesktopKey, "WaitToKillAppTimeout", WaitToKillAppFast, RegistryValueKind.String,
            WindowsDefault: WaitToKillAppDefault);

    public Task<TweakResult> EnableFastAppCloseAsync() => Task.Run(() =>
        ApplyTweak("Fast app close",
            "Fast app close enabled — apps close immediately on shutdown / sign-out.",
            FastAppClose));

    /// <summary>Puts back the wait that was there before (Windows default 20000 ms when unknown).</summary>
    public Task<TweakResult> DisableFastAppCloseAsync() => Task.Run(() =>
        RestoreTweak("Fast app close",
            "App-close wait is back to how it was.",
            FastAppClose));

    // ── Keep Kernel in RAM (DisablePagingExecutive) ───────────────────────────
    // Stops Windows paging kernel-mode code and drivers out to disk, so the system
    // stays responsive under memory pressure instead of hitching. Only worthwhile on
    // machines with plenty of RAM — Systema defaults it ON at >= 14 GB and recommends
    // it at 16 GB+. HKLM, reversible, restart to apply.
    private const string MemoryManagementKey =
        @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetPhysicallyInstalledSystemMemory(out long totalMemoryInKilobytes);

    /// <summary>Installed physical RAM in GB (marketed amount, e.g. 16.0), or 0 if unknown.</summary>
    public static double InstalledRamGb()
    {
        try { if (GetPhysicallyInstalledSystemMemory(out long kb)) return kb / 1024.0 / 1024.0; }
        catch { /* fall through */ }
        return 0;
    }

    /// <summary>True when the kernel is kept resident (DisablePagingExecutive = 1).</summary>
    public bool IsKeepKernelInRamEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(MemoryManagementKey);
            return key?.GetValue("DisablePagingExecutive") is int v && v == 1;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsKeepKernelInRamEnabled read failed: {ex.Message}");
            return false;
        }
    }

    internal static readonly TweakValue KeepKernelInRam =
        new(Hive.LocalMachine, MemoryManagementKey, "DisablePagingExecutive", 1, RegistryValueKind.DWord,
            WindowsDefault: 0);

    public Task<TweakResult> EnableKeepKernelInRamAsync() => Task.Run(() =>
        ApplyTweak("Keep Kernel in RAM",
            "Kernel kept in RAM — snappier under memory load. Restart to apply.",
            KeepKernelInRam));

    /// <summary>Puts back the setting that was there before (Windows default 0 when unknown).</summary>
    public Task<TweakResult> DisableKeepKernelInRamAsync() => Task.Run(() =>
        RestoreTweak("Keep Kernel in RAM",
            "Kernel paging is back to how it was. Restart to apply.",
            KeepKernelInRam));

    // ── Faster Shutdown (HungAppTimeout) ──────────────────────────────────────
    // This used to set AutoEndTasks=1 as well, which makes Windows force-close EVERY app still
    // open at shutdown, restart or sign-out, including one asking "Save changes?" (Word, Notepad,
    // Paint, a game mid-save): unsaved work was lost with no prompt, on by default for everyone,
    // a Windows Update restart included. And HungAppTimeout went to 1000 ms, so any app busy for
    // a second was marked "Not Responding".
    //
    // Now it only shortens HungAppTimeout to 4000 ms (Windows' default is 5000, and 4000 is what
    // this was always meant to be): Windows treats a frozen app as hung a second sooner, and an
    // app with unsaved work still gets to ask. AutoEndTasks is never set, and the 1 an older
    // version left behind is put back (see UndoLegacyAutoEndTasks). HKCU REG_SZ.
    private const string HungAppTimeoutFast    = "4000";
    private const string HungAppTimeoutDefault = "5000";
    private const string HungAppTimeoutOld     = "1000";   // what versions before 0.7.375 wrote

    /// <summary>True when the hung-app wait is trimmed (HungAppTimeout = 4000).</summary>
    public bool IsFasterShutdownEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DesktopKey);
            return key?.GetValue("HungAppTimeout") is string s && s == HungAppTimeoutFast;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsFasterShutdownEnabled read failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>NOT applied any more. Kept so the AutoEndTasks=1 older versions wrote can be put back.</summary>
    internal static readonly TweakValue AutoEndTasks =
        new(Hive.CurrentUser, DesktopKey, "AutoEndTasks", "1", RegistryValueKind.String, WindowsDefault: "0");
    internal static readonly TweakValue HungAppTimeout =
        new(Hive.CurrentUser, DesktopKey, "HungAppTimeout", HungAppTimeoutFast, RegistryValueKind.String,
            WindowsDefault: HungAppTimeoutDefault) { PreviousValues = new object[] { HungAppTimeoutOld } };

    public Task<TweakResult> EnableFasterShutdownAsync() => Task.Run(() =>
    {
        UndoLegacyAutoEndTasks();
        return ApplyTweak("Faster shutdown",
            "Faster shutdown on. Windows treats a frozen app as hung after 4 seconds instead of 5. Apps with unsaved work still ask you first.",
            HungAppTimeout);
    });

    /// <summary>Puts back what was there before (Windows default 5000 ms when unknown).</summary>
    public Task<TweakResult> DisableFasterShutdownAsync() => Task.Run(() =>
    {
        UndoLegacyAutoEndTasks();
        return RestoreTweak("Faster shutdown",
            "Shutdown behavior is back to how it was.",
            HungAppTimeout);
    });

    /// <summary>
    /// Puts back the AutoEndTasks=1 that an older Systema wrote: its record, else the Windows
    /// default "0". Only where Systema is known to have set it: a record exists (0.7.374 made
    /// one), or this is the first run after upgrading from a version that kept none. On a fresh
    /// install Systema never touched it, so someone's own AutoEndTasks=1 is left alone.
    /// </summary>
    private static void UndoLegacyAutoEndTasks()
    {
        try
        {
            if (!HasRecord(AutoEndTasks) && !UpgradingWithoutRecords.Value) return;
            var outcome = RestoreValue(AutoEndTasks);
            if (outcome != RestoreOutcome.LeftAlone)
                Log.Info("SystemStability", $"AutoEndTasks {Describe(outcome)}: apps with unsaved work get to ask again at shutdown");
        }
        catch (Exception ex) { Log.Warn("SystemStability", $"Putting AutoEndTasks back failed: {ex.Message}"); }
    }

    private static bool HasRecord(TweakValue v)
    {
        try
        {
            using var store = Registry.CurrentUser.OpenSubKey(OriginalsKey);
            return store?.GetValue(RecordName(v)) != null;
        }
        catch { return false; }
    }

    // ── Faster service shutdown (WaitToKillServiceTimeout) ────────────────────
    // On shutdown / restart Windows waits WaitToKillServiceTimeout (default 5000 ms) for
    // each still-running service to stop before forcing it. Trimming to 2000 ms makes
    // reboots and shutdowns finish noticeably quicker, while still giving services a
    // couple of seconds to flush. Service counterpart of Fast App Close. HKLM REG_SZ,
    // fully reversible.
    private const string ControlKey = @"SYSTEM\CurrentControlSet\Control";
    private const string WaitToKillServiceFast    = "2000";
    private const string WaitToKillServiceDefault = "5000";

    /// <summary>True when the service-stop wait is trimmed (WaitToKillServiceTimeout = 2000).</summary>
    public bool IsServiceShutdownFastEnabled()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(ControlKey);
            return key?.GetValue("WaitToKillServiceTimeout") is string s && s == WaitToKillServiceFast;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsServiceShutdownFastEnabled read failed: {ex.Message}");
            return false;
        }
    }

    internal static readonly TweakValue ServiceShutdownFast =
        new(Hive.LocalMachine, ControlKey, "WaitToKillServiceTimeout", WaitToKillServiceFast,
            RegistryValueKind.String, WindowsDefault: WaitToKillServiceDefault);

    public Task<TweakResult> EnableServiceShutdownFastAsync() => Task.Run(() =>
    {
        // Software that needs time to shut down safely (a database, a virtual machine host, some
        // backup tools) raises this above Windows' 5 s on purpose. Cutting it to 2 s would stop
        // it mid-save, so a raised value is left alone.
        var live = ReadLive(ServiceShutdownFast);
        if (IsRaisedServiceWait(live))
        {
            // Once per session: the 5-minute check finds it "not applied" every time, by design.
            if (!_raisedServiceWaitLogged)
            {
                _raisedServiceWaitLogged = true;
                Log.Info("SystemStability", $"Faster service shutdown: WaitToKillServiceTimeout is {live} ms, raised by installed software; left as it is");
            }
            return TweakResult.Ok("Left as it is: software on this PC needs more time to shut down its services safely.");
        }
        return ApplyTweak("Faster service shutdown",
            "Faster service shutdown enabled — services stop quickly on shutdown / restart.",
            ServiceShutdownFast);
    });

    private static volatile bool _raisedServiceWaitLogged;

    /// <summary>True when the service-stop wait is above Windows' default 5000 ms: set on purpose by
    /// installed software that needs the time.</summary>
    internal static bool IsRaisedServiceWait(object? live) =>
        int.TryParse(Convert.ToString(live, System.Globalization.CultureInfo.InvariantCulture), out int ms) &&
        ms > int.Parse(WaitToKillServiceDefault, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Puts back the wait that was there before (Windows default 5000 ms when unknown).</summary>
    public Task<TweakResult> DisableServiceShutdownFastAsync() => Task.Run(() =>
        RestoreTweak("Faster service shutdown",
            "Service-stop wait is back to how it was.",
            ServiceShutdownFast));

    // ── Disable UWP / Store background apps (BackgroundAccessApplications) ──────
    // Stops packaged (Store/UWP) apps from running background tasks at all — Xbox, Phone Link,
    // Mail, Weather, etc. A PREVENTIVE complement to Task Sleep (which throttles already-running
    // processes): this stops Store apps from running in the background in the first place. Win11
    // removed the global Settings toggle, so this HKCU value is the only clean control left.
    // Reversible — OFF restores the Windows default (background apps allowed).
    private const string BackgroundAppsKey = @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications";

    /// <summary>True when UWP/Store background apps are globally disabled (GlobalUserDisabled = 1).</summary>
    public bool IsBackgroundAppsDisabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(BackgroundAppsKey);
            return key?.GetValue("GlobalUserDisabled") is int v && v == 1;
        }
        catch (Exception ex) { Log.Warn("SystemStability", $"IsBackgroundAppsDisabled read failed: {ex.Message}"); return false; }
    }

    internal static readonly TweakValue BackgroundAppsOff =
        new(Hive.CurrentUser, BackgroundAppsKey, "GlobalUserDisabled", 1, RegistryValueKind.DWord,
            WindowsDefault: 0);

    public Task<TweakResult> EnableBackgroundAppsOffAsync() => Task.Run(() =>
        ApplyTweak("Store background apps off",
            "Store/UWP apps no longer run in the background.",
            BackgroundAppsOff));

    /// <summary>Puts back the setting that was there before (background apps allowed when unknown).</summary>
    public Task<TweakResult> DisableBackgroundAppsOffAsync() => Task.Run(() =>
        RestoreTweak("Store background apps off",
            "Store/UWP background apps are back to how they were.",
            BackgroundAppsOff));

    // ── Input Hook Timeout (LowLevelHooksTimeout), RETIRED 0.7.393 ────────────
    // It claimed Windows waits ~5000 ms for a stalled low-level hook and trimmed that to 1000 ms,
    // in HKCU and the .DEFAULT hive. Since Windows 10 1709, Windows itself caps it at 1000 ms, so
    // it changed nothing (see RetireDeadTweaksAsync).
    private const int LowLevelHooksFast = 1000;
    private const string DefaultUserDesktopKey = @".DEFAULT\Control Panel\Desktop";

    /// <summary>True when the input-hook timeout is trimmed (LowLevelHooksTimeout = 1000).</summary>
    public bool IsInputHookTimeoutEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(DesktopKey);
            return key?.GetValue("LowLevelHooksTimeout") is int v && v == LowLevelHooksFast;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsInputHookTimeoutEnabled read failed: {ex.Message}");
            return false;
        }
    }

    internal static readonly TweakValue InputHookTimeout =
        new(Hive.CurrentUser, DesktopKey, "LowLevelHooksTimeout", LowLevelHooksFast, RegistryValueKind.DWord,
            WindowsDefault: null);
    internal static readonly TweakValue InputHookTimeoutDefaultUser =
        new(Hive.Users, DefaultUserDesktopKey, "LowLevelHooksTimeout", LowLevelHooksFast, RegistryValueKind.DWord,
            WindowsDefault: null);

    // Retired in 0.7.393 (see RetireDeadTweaksAsync): there's no way to turn it on any more. The
    // reading and the putting back stay, for the retirement and for uninstall.

    /// <summary>Puts back what both hives had before (no value, the Windows default, when unknown).</summary>
    public Task<TweakResult> DisableInputHookTimeoutAsync() => Task.Run(() =>
    {
        var result = RestoreTweak("Input hook timeout",
            "Input-hook timeout is back to how it was.",
            InputHookTimeout);
        try { RestoreValue(InputHookTimeoutDefaultUser); }
        catch (Exception ex) { Log.Warn("SystemStability", $"Input-hook .DEFAULT restore skipped: {ex.Message}"); }
        return result;
    });

    // ── Retired tweaks (0.7.393) ───────────────────────────────────────────────
    // "Instant app focus" (ForegroundLockTimeout 0) and "Input hook timeout" (LowLevelHooksTimeout
    // 1000) were engine switches, on by default, that did nothing useful on Windows 11:
    //   * LowLevelHooksTimeout: "Windows 10 version 1709 and later: The maximum timeout value the
    //     system allows is 1000 milliseconds" (Microsoft, LowLevelKeyboardProc). Writing 1000 could
    //     only match Windows' own limit, or lengthen a shorter default. Never shorten anything.
    //   * ForegroundLockTimeout: an app you launch may always take the foreground ("The calling
    //     process was started by the foreground process", Microsoft, SetForegroundWindow), so it
    //     gave launches nothing, and 0 could only let any app take focus while you type. On the dev
    //     PC the registry held 0 and Windows' live value was 2147483647: not in effect at all. The
    //     user's own test (2026-06-19) found no difference.
    // Retiring them puts back what each replaced, through the same records (PlanRestore): the
    // original, Windows' default when an older version kept none, and nothing for a value someone
    // changed since. The Disable paths stay for uninstall (RestoreEngineTweaksAsync).

    /// <summary>Puts back what the two retired tweaks replaced. Never throws.</summary>
    public async Task RetireDeadTweaksAsync()
    {
        try { await DisableInstantAppFocusAsync(); }
        catch (Exception ex) { Log.Warn("SystemStability", $"Retiring Instant app focus failed: {ex.Message}"); }
        try { await DisableInputHookTimeoutAsync(); }
        catch (Exception ex) { Log.Warn("SystemStability", $"Retiring Input hook timeout failed: {ex.Message}"); }
        Log.Info("SystemStability", "Retired tweaks put back: Instant app focus, Input hook timeout (they did nothing on Windows 11)");
    }

    // ── All engine tweaks at once ──────────────────────────────────────────────

    /// <summary>
    /// Turns every Systema Engine tweak off, putting back what each one replaced (see
    /// <see cref="RestoreValue"/>). Uninstall runs this before HKCU\Software\Systema (and the
    /// records with it) is deleted. Each tweak is independent: one failing doesn't stop the rest.
    /// </summary>
    public async Task RestoreEngineTweaksAsync()
    {
        var steps = new Func<Task<TweakResult>>[]
        {
            DisableForegroundBoostAsync,   DisableInstantAppFocusAsync,  DisableInstantStartupAppsAsync,
            DisableMaxResponsivenessAsync, DisableNetworkThrottlingOffAsync, DisablePowerThrottlingOffAsync,
            DisableFastAppCloseAsync,      DisableKeepKernelInRamAsync,  DisableFasterShutdownAsync,
            DisableInputHookTimeoutAsync,  DisableServiceShutdownFastAsync, EnableFastStartupAsync,
            DisableBackgroundAppsOffAsync,
        };
        foreach (var step in steps)
        {
            try { await step(); }
            catch (Exception ex) { Log.Warn("SystemStability", $"Engine tweak restore step failed: {ex.Message}"); }
        }
    }

    // ── NTFS Last-Access Timestamps ───────────────────────────────────────────
    //
    // Modern Windows manages NtfsDisableLastAccessUpdate via fsutil, not the
    // registry directly. Writing the registry value alone gets overridden at
    // boot. We use `fsutil behavior set disablelastaccess 1` which persists
    // correctly across reboots.
    //
    // fsutil "DisableLastAccess" values (per Microsoft docs):
    //   0 = User Managed,  Last Access Updates ENABLED
    //   1 = User Managed,  Last Access Updates DISABLED
    //   2 = System Managed, Last Access Updates ENABLED  ← Win10 1803+ DEFAULT
    //   3 = System Managed, Last Access Updates DISABLED
    // So "disabled" = 1 OR 3. (The old code wrongly treated 2 as disabled, which
    // made a default machine always report "already disabled" and the toggle
    // appeared stuck on.)

    /// <summary>
    /// Returns true when NTFS last-access timestamp updates are disabled.
    /// Reads the value fsutil itself reads (NtfsDisableLastAccessUpdate: 0x80000000 + the 0-3
    /// above, or a bare 0/1 on old setups). The System tweaks page asks every second while it's
    /// open, and Home's Auto Pilot check every 30 seconds; each answer used to start fsutil.exe.
    /// fsutil is only asked when the value isn't there.
    /// </summary>
    public bool IsNtfsLastAccessDisabled()
    {
        try
        {
            using var fs = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\FileSystem");
            if (fs?.GetValue("NtfsDisableLastAccessUpdate") is int raw)
                return LastAccessDisabled(unchecked((uint)raw));
        }
        catch { /* fsutil below */ }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName               = "fsutil.exe",
                Arguments              = "behavior query disablelastaccess",
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(10_000);
            // Output: "DisableLastAccess = 1 (User Managed, Disabled)"
            // Extract the digit after "= "
            int idx = output.IndexOf('=');
            if (idx >= 0 && idx + 2 < output.Length && int.TryParse(output.AsSpan(idx + 2, 1), out int v))
                return v == 1 || v == 3;   // 1/3 = disabled; 0/2 = enabled
            return false;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsNtfsLastAccessDisabled read failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>fsutil's DisableLastAccess number is the value's low bits (see above): odd = disabled.</summary>
    internal static bool LastAccessDisabled(uint registryValue) => (registryValue & 1) == 1;

    /// <summary>
    /// Disables NTFS last-access timestamp updates via fsutil.
    /// This is the correct approach on modern Windows — the registry value alone
    /// gets overridden at boot by the volume manager.
    /// </summary>
    public Task<TweakResult> DisableNtfsLastAccessAsync() => Task.Run(() =>
    {
        try
        {
            var (exitCode, output) = RunFsutil("behavior set disablelastaccess 1");
            if (exitCode == 0)
            {
                Log.Info("SystemStability", "NTFS last-access timestamps disabled via fsutil");
                return TweakResult.Ok(
                    "NTFS last-access timestamps disabled. Takes effect immediately for new file access.");
            }

            Log.Warn("SystemStability", $"fsutil disablelastaccess=1 exited {exitCode}: {output}");
            return TweakResult.Fail($"fsutil failed (exit code {exitCode}). Make sure Systema is running as Administrator.");
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", "DisableNtfsLastAccess failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    /// <summary>
    /// Re-enables NTFS last-access timestamp updates via fsutil.
    /// </summary>
    public Task<TweakResult> EnableNtfsLastAccessAsync() => Task.Run(() =>
    {
        try
        {
            var (exitCode, output) = RunFsutil("behavior set disablelastaccess 0");
            if (exitCode == 0)
            {
                Log.Info("SystemStability", "NTFS last-access timestamps re-enabled via fsutil");
                return TweakResult.Ok("NTFS last-access timestamps re-enabled.");
            }

            Log.Warn("SystemStability", $"fsutil disablelastaccess=0 exited {exitCode}: {output}");
            return TweakResult.Fail($"fsutil failed (exit code {exitCode}). Make sure Systema is running as Administrator.");
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", "EnableNtfsLastAccess failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    // ── Battery detection ─────────────────────────────────────────────────────

    /// <summary>
    /// Returns true when the system has a battery (i.e. is a laptop or tablet).
    /// Uses the Windows power status API — no WMI, no powercfg spawn.
    /// <c>BatteryChargeStatus.NoSystemBattery</c> (128) is the only reliable
    /// "no battery hardware" indicator; Unknown (255) is treated as "has battery"
    /// because it typically means the driver hasn't reported yet, not that no
    /// battery exists.
    /// </summary>
    public bool HasBattery()
    {
        try
        {
            return SystemInformation.PowerStatus.BatteryChargeStatus
                != BatteryChargeStatus.NoSystemBattery;
        }
        catch { return false; }
    }

    // ── Sleep → Hibernate (battery only) ─────────────────────────────────────
    //
    // When enabled, the laptop hibernates after a configurable sleep timeout on
    // battery instead of staying in low-power sleep indefinitely.
    //
    // Implementation:
    //   HYBRIDSLEEP    — combines sleep + hibernation in one step.  Set to 0 so
    //                    the separate HIBERNATEIDLE timeout can fire cleanly.
    //   HIBERNATEIDLE  — seconds of sleep before the system hibernates (DC only).
    //   /setactive     — writes the modified values to the active power plan.
    //
    // Restore: set HYBRIDSLEEP=1 (Windows default) and HIBERNATEIDLE=0 (never).

    /// <summary>
    /// Returns true when the Sleep → Hibernate feature is enabled on battery
    /// (HIBERNATEIDLE DC value is a real timeout in the active power plan).
    /// </summary>
    /// <remarks>
    /// Windows uses <c>0x7FFFFFFF</c> (~68 years) as an internal "never hibernate"
    /// sentinel when the user has never configured this setting.  That value is
    /// greater than zero but does NOT represent an enabled feature, so we treat
    /// any value ≥ <c>0x7FFFFFFF</c> as "not set / disabled".
    /// </remarks>
    public bool IsSleepToHibernateEnabled()
    {
        try
        {
            uint v = HibernateAfterSeconds(ac: false);
            // 0          = never (explicitly disabled)
            // 0x7FFFFFFF = Windows "never" sentinel (never been configured)
            return v > 0 && v < 0x7FFFFFFF;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsSleepToHibernateEnabled read failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Returns the current Sleep → Hibernate timeout in minutes (DC/battery).
    /// Returns 30 if the feature is off or the value cannot be read.
    /// </summary>
    public int GetSleepToHibernateMinutes()
    {
        try
        {
            uint seconds = HibernateAfterSeconds(ac: false);
            // Guard against 0 (disabled) and the Windows 0x7FFFFFFF sentinel (never set).
            if (seconds == 0 || seconds >= 0x7FFFFFFF) return 30;
            return Math.Max(1, (int)(seconds / 60));
        }
        catch { return 30; }
    }

    /// <summary>
    /// Enables Sleep → Hibernate: after <paramref name="minutes"/> of sleep on battery
    /// the system hibernates instead of staying in low-power sleep.
    /// </summary>
    public Task<TweakResult> EnableSleepToHibernateAsync(int minutes) => Task.Run(() =>
    {
        try
        {
            int seconds = minutes * 60;

            // Ensure hibernate is on. The idle timer can only fire if the PC can hibernate at all —
            // if it can't, tell the user plainly instead of silently doing nothing.
            var (hibCode, _) = RunPowercfg("/hibernate on");
            if (hibCode != 0 || !IsHibernateAvailable())
                return TweakResult.Fail(
                    "This PC can't hibernate, so Sleep → Hibernate can't work here. " +
                    "That's a firmware or driver limitation, not a Systema setting.");

            // Disable Hybrid Sleep on battery — if it's on the HIBERNATEIDLE timer
            // is ignored because the system wakes straight from the combined state.
            RunPowercfg("/setdcvalueindex SCHEME_CURRENT SUB_SLEEP HYBRIDSLEEP 0");

            // Set the hibernate-after-sleep idle timeout on battery.
            RunPowercfg($"/setdcvalueindex SCHEME_CURRENT SUB_SLEEP HIBERNATEIDLE {seconds}");

            // Commit changes to the active scheme.
            RunPowercfg("/setactive SCHEME_CURRENT");

            // ── Verify the value actually stuck ──────────────────────────────────
            // Some OEM power plans or group policies can silently reject the write.
            // Re-query and confirm the DC index matches what we asked for.
            var (_, verifyOut) = RunPowercfg("/query SCHEME_CURRENT SUB_SLEEP HIBERNATEIDLE");
            uint actual = ParseDcSettingSeconds(verifyOut);
            if (actual != (uint)seconds)
            {
                string msg =
                    $"Sleep → Hibernate (battery): value did not apply. " +
                    $"Expected {seconds}s ({minutes} min) but powercfg reports {actual}s. " +
                    $"Your power plan may be controlled by a group policy or OEM tool.";
                Log.Error("SystemStability", msg);
                return TweakResult.Fail(msg);
            }

            Log.Info("SystemStability",
                $"Sleep-to-Hibernate enabled: {minutes} min on battery " +
                $"(HYBRIDSLEEP=0, HIBERNATEIDLE={seconds}s) — verified.");

            return TweakResult.Ok(
                $"Sleep → Hibernate enabled: laptop will hibernate after " +
                $"{minutes} minute{(minutes == 1 ? "" : "s")} of sleep on battery.");
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", "EnableSleepToHibernate failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    /// <summary>
    /// Disables Sleep → Hibernate and restores Windows/OEM defaults:
    /// HYBRIDSLEEP=1, HIBERNATEIDLE=0 (never hibernate from sleep).
    /// </summary>
    public Task<TweakResult> DisableSleepToHibernateAsync() => Task.Run(() =>
    {
        try
        {
            // Restore Hybrid Sleep to Windows default.
            RunPowercfg("/setdcvalueindex SCHEME_CURRENT SUB_SLEEP HYBRIDSLEEP 1");

            // Clear the hibernate-after-sleep timeout (0 = never).
            RunPowercfg("/setdcvalueindex SCHEME_CURRENT SUB_SLEEP HIBERNATEIDLE 0");

            RunPowercfg("/setactive SCHEME_CURRENT");

            Log.Info("SystemStability",
                "Sleep-to-Hibernate disabled (HYBRIDSLEEP=1, HIBERNATEIDLE=0 restored)");

            return TweakResult.Ok(
                "Sleep → Hibernate disabled. Restored to Windows/OEM default.");
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", "DisableSleepToHibernate failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    // ── Sleep → Hibernate (AC / plugged-in) ──────────────────────────────────
    //
    // Identical logic to the DC (battery) version but targets AC values so the
    // system hibernates after a period of idle sleep even while plugged in.
    // Useful for desktops and laptops left idle overnight on AC power.

    /// <summary>
    /// Returns true when Sleep → Hibernate is enabled on AC power
    /// (HIBERNATEIDLE AC value is a real timeout in the active power plan).
    /// </summary>
    /// <remarks>
    /// Same sentinel guard as the DC version: <c>0x7FFFFFFF</c> is Windows'
    /// "never configured" default and must not be treated as an enabled timeout.
    /// </remarks>
    public bool IsSleepToHibernateAcEnabled()
    {
        try
        {
            uint v = HibernateAfterSeconds(ac: true);
            return v > 0 && v < 0x7FFFFFFF;
        }
        catch (Exception ex)
        {
            Log.Warn("SystemStability", $"IsSleepToHibernateAcEnabled read failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Returns the current Sleep → Hibernate timeout in minutes (AC/plugged-in).
    /// Returns 30 if the feature is off or the value cannot be read.
    /// </summary>
    public int GetSleepToHibernateAcMinutes()
    {
        try
        {
            uint seconds = HibernateAfterSeconds(ac: true);
            // Guard against 0 (disabled) and the Windows 0x7FFFFFFF sentinel (never set).
            if (seconds == 0 || seconds >= 0x7FFFFFFF) return 30;
            return Math.Max(1, (int)(seconds / 60));
        }
        catch { return 30; }
    }

    /// <summary>
    /// Enables Sleep → Hibernate on AC power: after <paramref name="minutes"/> of idle
    /// sleep while plugged in the system hibernates.
    /// </summary>
    public Task<TweakResult> EnableSleepToHibernateAcAsync(int minutes) => Task.Run(() =>
    {
        try
        {
            int seconds = minutes * 60;
            var (hibCode, _) = RunPowercfg("/hibernate on");
            if (hibCode != 0 || !IsHibernateAvailable())
                return TweakResult.Fail(
                    "This PC can't hibernate, so Sleep → Hibernate can't work here. " +
                    "That's a firmware or driver limitation, not a Systema setting.");
            RunPowercfg("/setacvalueindex SCHEME_CURRENT SUB_SLEEP HYBRIDSLEEP 0");
            RunPowercfg($"/setacvalueindex SCHEME_CURRENT SUB_SLEEP HIBERNATEIDLE {seconds}");
            RunPowercfg("/setactive SCHEME_CURRENT");

            // ── Verify the value actually stuck ──────────────────────────────────
            var (_, verifyOut) = RunPowercfg("/query SCHEME_CURRENT SUB_SLEEP HIBERNATEIDLE");
            uint actual = ParseAcSettingSeconds(verifyOut);
            if (actual != (uint)seconds)
            {
                string msg =
                    $"Sleep → Hibernate (AC): value did not apply. " +
                    $"Expected {seconds}s ({minutes} min) but powercfg reports {actual}s. " +
                    $"Your power plan may be controlled by a group policy or OEM tool.";
                Log.Error("SystemStability", msg);
                return TweakResult.Fail(msg);
            }

            Log.Info("SystemStability",
                $"Sleep-to-Hibernate (AC) enabled: {minutes} min on AC " +
                $"(HYBRIDSLEEP=0, HIBERNATEIDLE={seconds}s) — verified.");
            return TweakResult.Ok(
                $"Sleep → Hibernate (AC) enabled: system will hibernate after " +
                $"{minutes} minute{(minutes == 1 ? "" : "s")} of sleep while plugged in.");
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", "EnableSleepToHibernateAc failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    /// <summary>
    /// Disables Sleep → Hibernate on AC power and restores Windows/OEM defaults:
    /// HYBRIDSLEEP=1, HIBERNATEIDLE=0 (never hibernate from sleep on AC).
    /// </summary>
    public Task<TweakResult> DisableSleepToHibernateAcAsync() => Task.Run(() =>
    {
        try
        {
            RunPowercfg("/setacvalueindex SCHEME_CURRENT SUB_SLEEP HYBRIDSLEEP 1");
            RunPowercfg("/setacvalueindex SCHEME_CURRENT SUB_SLEEP HIBERNATEIDLE 0");
            RunPowercfg("/setactive SCHEME_CURRENT");
            Log.Info("SystemStability",
                "Sleep-to-Hibernate (AC) disabled (HYBRIDSLEEP=1, HIBERNATEIDLE=0 restored)");
            return TweakResult.Ok(
                "Sleep → Hibernate (AC) disabled. Restored to Windows/OEM default.");
        }
        catch (Exception ex)
        {
            Log.Error("SystemStability", "DisableSleepToHibernateAc failed", ex);
            return TweakResult.FromException(ex);
        }
    });

    /// <summary>Re-asserts the user's saved Sleep → Hibernate choice when the live power state has drifted
    /// off. A Windows Update, a power-plan switch, an OEM tool — or Systema's own "Disable Fast Startup",
    /// which used to run <c>powercfg /hibernate off</c> — can leave the machine unable to hibernate while
    /// HIBERNATEIDLE still reads as set, which is why the toggle "shows on but stops working." We therefore
    /// re-apply when hibernate itself is unavailable, NOT just when HIBERNATEIDLE drifts — otherwise a
    /// hibernate-off machine looks healthy to the old check and never self-heals. EnableSleepToHibernate*
    /// runs <c>/hibernate on</c> + HYBRIDSLEEP=0 + HIBERNATEIDLE, so one re-apply restores the full state.
    /// Only ever re-applies an intent that is ON. Called on startup and every 30 min.</summary>
    public async Task ReinforceSleepToHibernateAsync(bool dcEnabled, int dcMinutes, bool acEnabled, int acMinutes)
    {
        try
        {
            // Hibernate being disabled machine-wide breaks BOTH the DC and AC variants, and the old
            // HIBERNATEIDLE-only check can't see it — so it's the first thing each branch re-checks.
            bool hibOff = !IsHibernateAvailable();

            if (dcEnabled && (hibOff || !IsSleepToHibernateEnabled() || GetSleepToHibernateMinutes() != dcMinutes))
            {
                var r = await EnableSleepToHibernateAsync(dcMinutes);
                Log.Info("SystemStability", $"Sleep → Hibernate (battery) reinforced on drift: {r.Message}");
            }
            if (acEnabled && (hibOff || !IsSleepToHibernateAcEnabled() || GetSleepToHibernateAcMinutes() != acMinutes))
            {
                var r = await EnableSleepToHibernateAcAsync(acMinutes);
                Log.Info("SystemStability", $"Sleep → Hibernate (AC) reinforced on drift: {r.Message}");
            }
        }
        catch (Exception ex) { Log.Warn("SystemStability", $"ReinforceSleepToHibernate failed: {ex.Message}"); }
    }

    /// <summary>
    /// Parses the "Current AC Power Setting Index: 0x..." line from powercfg /query output.
    /// Returns 0 on parse failure.
    /// </summary>
    // ── Reading "Hibernate after" without starting powercfg ──────────────────
    // Sleep → Hibernate is "Hibernate after" (SUB_SLEEP / HIBERNATEIDLE) on the active plan. The
    // System tweaks page asks every second while it's open (AC and DC, on and minutes: up to four
    // answers), and each answer used to start powercfg.exe. Windows' power API reads the same value
    // (the "Current AC/DC Power Setting Index" powercfg prints) in-process.
    private static readonly Guid SubSleepGuid      = new("238c9fa8-0aad-41ed-83f4-97be242c8f20");
    private static readonly Guid HibernateIdleGuid = new("9d7815a6-7ee4-497e-8888-515a05f02364");

    [System.Runtime.InteropServices.DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint value);

    [System.Runtime.InteropServices.DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint value);

    /// <summary>"Hibernate after" on the active plan in seconds: the power API, or powercfg if that fails.</summary>
    private static uint HibernateAfterSeconds(bool ac)
    {
        if (ReadHibernateAfterSeconds(ac) is uint seconds) return seconds;
        var (_, output) = RunPowercfg("/query SCHEME_CURRENT SUB_SLEEP HIBERNATEIDLE");
        return ac ? ParseAcSettingSeconds(output) : ParseDcSettingSeconds(output);
    }

    /// <summary>"Hibernate after" through Windows' power API, or null when it can't be read.</summary>
    private static uint? ReadHibernateAfterSeconds(bool ac)
    {
        try
        {
            if (!Guid.TryParse(PowerPlanService.ActiveSchemeGuid(), out var scheme)) return null;
            var sub     = SubSleepGuid;
            var setting = HibernateIdleGuid;
            uint value;
            uint rc = ac
                ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value)
                : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref setting, out value);
            return rc == 0 ? value : (uint?)null;
        }
        catch { return null; }   // powercfg answers instead
    }

    private static uint ParseAcSettingSeconds(string output)
    {
        const string marker = "Current AC Power Setting Index:";
        int idx = output.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 0;

        string afterColon = output.Substring(idx + marker.Length).TrimStart();
        string token = afterColon.Split(new[] { '\r', '\n', ' ', '\t' },
            StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

        string hex = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? token.Substring(2) : token;

        return uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint v)
            ? v : 0;
    }

    /// <summary>
    /// Parses the "Current DC Power Setting Index: 0x..." line from powercfg /query output
    /// and returns the value as unsigned seconds. Returns 0 on parse failure.
    /// </summary>
    private static uint ParseDcSettingSeconds(string output)
    {
        const string marker = "Current DC Power Setting Index:";
        int idx = output.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 0;

        string afterColon = output.Substring(idx + marker.Length).TrimStart();
        // Value is formatted as "0x00000000"
        string token = afterColon.Split(new[] { '\r', '\n', ' ', '\t' },
            StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";

        string hex = token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? token.Substring(2) : token;

        return uint.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out uint v)
            ? v : 0;
    }

    private static (int ExitCode, string Output) RunPowercfg(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = "powercfg.exe",
            Arguments              = args,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
        };
        using var proc = Process.Start(psi)!;
        string output = proc.StandardOutput.ReadToEnd();
        string error  = proc.StandardError.ReadToEnd();
        proc.WaitForExit(10_000);
        int code = proc.HasExited ? proc.ExitCode : -1;
        // powercfg writes rejection reasons (group policy, protected setting, bad alias) to stderr and a
        // non-zero exit code. Surfacing them turns a silent no-op into something we can see and report.
        if (code != 0 && !string.IsNullOrWhiteSpace(error))
            Log.Warn("SystemStability", $"powercfg {args} exited {code}: {error.Trim()}");
        return (code, output.Trim());
    }

    /// <summary>True when this PC can actually hibernate. If it can't, Sleep → Hibernate cannot work no
    /// matter what timeout we set (a firmware/driver limitation). Best-effort: never blocks on a parse
    /// failure, so a machine that CAN hibernate is never wrongly refused.</summary>
    private static bool IsHibernateAvailable()
    {
        try
        {
            var (_, output) = RunPowercfg("/availablesleepstates");
            if (string.IsNullOrWhiteSpace(output)) return true;
            int hibIdx = output.IndexOf("Hibernate", StringComparison.OrdinalIgnoreCase);
            if (hibIdx < 0) return true;   // word not present at all — don't block
            int notIdx = output.IndexOf("not available", StringComparison.OrdinalIgnoreCase);
            // "Hibernate" listed in the available section (before the "not available" heading) = supported.
            return notIdx < 0 || hibIdx < notIdx;
        }
        catch { return true; }
    }

    private static (int ExitCode, string Output) RunFsutil(string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName               = "fsutil.exe",
            Arguments              = args,
            UseShellExecute        = false,
            CreateNoWindow         = true,
            RedirectStandardOutput = true,
        };
        using var proc = Process.Start(psi)!;
        string output = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit(10_000);
        return (proc.HasExited ? proc.ExitCode : -1, output.Trim());
    }
}
