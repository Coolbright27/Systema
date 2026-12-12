// ════════════════════════════════════════════════════════════════════════════
// NvidiaGpuViewModel.cs  ·  NVIDIA dGPU control panel (NVIDIA-only sidebar section)
// ════════════════════════════════════════════════════════════════════════════
//
// Backs Views/NvidiaView.xaml. Detects the present NVIDIA adapter and resolves the
// PowerMizer power-management state against the LIVE registry. Writes target the
// PRESENT adapter only (see NvidiaGpuService). Mirrors IntelGpuViewModel's pattern.
// ════════════════════════════════════════════════════════════════════════════

using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Runtime.InteropServices;
using Systema.Core;
using Systema.Services;

namespace Systema.ViewModels;

/// <summary>One entry in the power management mode dropdown.</summary>
public sealed record PowerModeOption(uint Value, string Label, string Note);

public partial class NvidiaGpuViewModel : ObservableObject, IDisposable, IAutoRefreshable
{
    private readonly NvidiaGpuService _service;
    private readonly SettingsService  _settings;
    private readonly NvapiService     _nvapi = new();
    private static readonly LoggerService _log = LoggerService.Instance;

    private List<NvidiaAdapter> _adapters = new();
    private bool _loading;

    [ObservableProperty] private bool   _isNvidiaPresent;
    [ObservableProperty] private string _adapterName   = "";
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private bool   _showRebootHint;

    // GPU power management (PowerMizer). On = idle power saving (driver default / adaptive);
    // Off = prefer maximum performance. The Nvidia analog of Intel's RC6 render standby.
    [ObservableProperty] private bool   _powerSavingOn = true;
    [ObservableProperty] private string _powerSavingDetected = "";

    // Opt-in: re-apply the saved choice after NVIDIA driver updates (which wipe the values).
    [ObservableProperty] private bool   _reapplyAfterDriverUpdate;

    // ── NVENC encoding redirect (only visible when both NVIDIA + an iGPU are present) ──
    [ObservableProperty] private bool   _isNvencToggleAvailable;
    [ObservableProperty] private bool   _nvencEnabled;
    [ObservableProperty] private string _nvencDetected = "";
    [ObservableProperty] private string _iGpuName = "";

    // ── Max Frame Rate (FPS cap) via NVAPI DRS — the same limiter the NVIDIA app uses ──
    [ObservableProperty] private bool   _isFpsCapAvailable;
    [ObservableProperty] private int    _fpsCapInput;
    [ObservableProperty] private string _fpsCapCurrentText = "";
    private int  _lastLoadedCap = -1;   // last value read from the driver (guards input-box stomping)
    private bool _fpsRefreshing;         // re-entrancy guard for the periodic RefreshAsync

    private const string OnText  = "On — driver default (adaptive, saves power)";
    private const string OffText = "Off — prefer maximum performance";

    public NvidiaGpuViewModel(NvidiaGpuService service, SettingsService settings)
    {
        _service  = service;
        _settings = settings;

        _adapters = _service.DetectNvidiaAdapters();
        IsNvidiaPresent = _adapters.Count > 0;
        if (!IsNvidiaPresent) { StatusMessage = "No NVIDIA GPU detected."; return; }

        AdapterName = _adapters[0].DriverDesc;
        _reapplyAfterDriverUpdate = _settings.NvidiaGpuReapplyEnabled;
        LoadFromRegistry();   // from what Systema already knows: no driver call here
        LoadFpsCap();
        LoadNvenc();

        // Talking to the driver wakes a laptop's NVIDIA GPU, so it's read in the background only
        // when Core/NvidiaDriverRules.cs (read rules) asks for it: first run, a new driver, or
        // NVIDIA's settings changed since. Otherwise the page shows what Systema remembers.
        _ = RefreshFromDriverAsync();

        // The driver holds ONE global power mode, so a separate battery choice only exists if we
        // swap it when the plug goes in or out (Core/NvidiaDriverRules.cs, power-mode rules). No
        // timer: once after start, on plug/unplug, and when someone else changes NVIDIA's settings.
        if (IsLaptop)
        {
            _lastOnBattery = _power.IsOnBattery();
            _powerModeChanged = (_, e) =>
            {
                if (e.Mode != Microsoft.Win32.PowerModes.StatusChange) return;
                var trigger = PowerTrigger();   // plugged in or unplugged, or only the battery level
                _ = Task.Run(() => KeepSavedPowerMode(trigger));
            };
            Microsoft.Win32.SystemEvents.PowerModeChanged += _powerModeChanged;

            // Windows reports changes to NVIDIA's settings files: the NVIDIA app, or a driver update.
            _onNvidiaSettingsChanged = () => KeepSavedPowerMode(PowerModeTrigger.NvidiaSettingsChanged);
            NvidiaDriverState.WatchSettings(_onNvidiaSettingsChanged);

            // Once, when NVIDIA has finished starting at sign-in: the last session may have left the
            // other source's mode behind, or a driver update reset it while Systema was closed.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(15));
                KeepSavedPowerMode(PowerModeTrigger.Startup);
            });
        }
    }

    [RelayCommand]
    private void Detect()
    {
        if (!IsNvidiaPresent) return;
        _adapters = _service.DetectNvidiaAdapters();
        IsNvidiaPresent = _adapters.Count > 0;
        if (IsNvidiaPresent) { AdapterName = _adapters[0].DriverDesc; LoadFromRegistry(); }
        LoadFpsCap();
        _ = RefreshFromDriverAsync(userAsked: true);   // you asked: read the driver once, off the UI thread
        StatusMessage = "Re-read current NVIDIA settings.";
    }

    /// <summary>
    /// Opens NVIDIA's own Control Panel — the classic desktop client if installed, else the
    /// modern Microsoft Store app. Pure convenience: it launches NVIDIA's UI and changes
    /// nothing itself.
    /// </summary>
    [RelayCommand]
    private void OpenControlPanel()
    {
        try
        {
            string classic = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                @"NVIDIA Corporation\Control Panel Client\nvcplui.exe");
            if (System.IO.File.Exists(classic))
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(classic) { UseShellExecute = true });
            }
            else
            {
                // No classic client — launch the modern Store package by its AUMID
                // (PackageFamilyName!AppId). The AppId is "NVIDIACorp.NVIDIAControlPanel",
                // NOT just "NVIDIAControlPanel" — the old value silently opened nothing
                // because explorer.exe starts fine even with a bad AppsFolder target.
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                    @"shell:AppsFolder\NVIDIACorp.NVIDIAControlPanel_56jybvy8sckqj!NVIDIACorp.NVIDIAControlPanel")
                { UseShellExecute = true });
            }
            StatusMessage = "Opened the NVIDIA Control Panel.";
        }
        catch (Exception ex)
        {
            StatusMessage = "Could not open the NVIDIA Control Panel — try the Start menu or system-tray icon.";
            _log.Warn("NvidiaGpuViewModel", $"OpenControlPanel failed: {ex.Message}");
        }
    }

    private void LoadFromRegistry()
    {
        _loading = true;
        try
        {
            ReadPowerSaving();
            LoadPowerModes();

            StatusMessage = $"Loaded current settings for {AdapterName}.";
        }
        finally { _loading = false; }
    }

    // Caller sets _loading, so the toggle's change handler doesn't write the value straight back.
    private void ReadPowerSaving()
    {
        bool maxPerf = _service.IsMaxPerformance(_adapters[0].FullPath);
        PowerSavingOn = !maxPerf;
        PowerSavingDetected = maxPerf ? OffText : OnText;
        UpdateRebootHint();
    }

    // GPU power management (PowerMizer) is read when the driver starts, so a change waits for a
    // restart. What this boot started with is recorded the first time Systema looks after booting,
    // so the banner survives Systema restarting and goes away again if the change is undone. Uptime
    // carries on through a Fast Startup shutdown, which doesn't reload the driver either. The power
    // management mode is a live driver setting and never needs a restart.
    private void UpdateRebootHint()
    {
        bool now  = _service.IsMaxPerformance(_adapters[0].FullPath);
        long boot = (DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64)).Ticks;
        if (Math.Abs(boot - _settings.NvidiaBootTicks) > TimeSpan.TicksPerMinute)
        {
            _settings.NvidiaBootTicks          = boot;
            _settings.NvidiaBootMaxPerformance = now;
        }
        ShowRebootHint = now != _settings.NvidiaBootMaxPerformance;
    }

    // ── Power management mode (NVAPI PREFERRED_PSTATE) ───────────────────────
    //
    // The same dropdown as the NVIDIA app's global settings. It is a driver PROFILE setting and
    // applies IMMEDIATELY — no restart — which is the whole reason a separate battery choice is
    // possible: the driver keeps ONE global value, so Systema swaps it when the power source
    // changes rather than storing two values in the driver.

    private readonly PowerPlanService _power = new();
    public bool IsLaptop { get; } = new PowerPlanService().HasBattery();

    private readonly object _powerModeLock = new();
    private bool    _lastOnBattery;            // the power source at the last notification
    private Action? _onNvidiaSettingsChanged;  // registered with NvidiaDriverState.WatchSettings

    // Every mode NVIDIA defines, in the app's order. Naming and values confirmed on hardware:
    // 0 is Adaptive (0.7.284 wrongly labelled it "Optimal power"), 2 is the driver default the
    // app calls Normal, 1 is Prefer maximum performance.
    //
    // This is the CANDIDATE list. What the user actually sees is filtered to whatever the
    // installed driver reports as available — see LoadPowerModes.
    // THE NVIDIA APP'S OWN LIST, IN ITS OWN ORDER, WITH ITS OWN LABELS.
    //
    // Verified against the Power management mode dropdown in the NVIDIA app (T1200, 2026-08-12):
    //
    //     Optimal power                         → 5
    //     Prefer maximum performance            → 1
    //     Adaptive                              → 0
    //     NVIDIA driver-controlled (Default)    → 2
    //     Prefer consistent performance         → 3
    //
    // Value 4 (PREFER_MIN in NVAPI's headers) is deliberately absent — NVIDIA defines it but does
    // not offer it in the UI, so neither do we.
    //
    // Why this list is hardcoded rather than queried: NVAPI cannot report it. Probing a live
    // driver showed EnumAvailableSettingValues returns -160 for EVERY setting (Power management
    // mode, Frame Rate Limiter and Vertical Sync alike), and SetSetting accepts any value 0-8
    // without validation. The NVIDIA app builds its dropdown from its own resources. See the note
    // in NvapiService for the full probe results.
    private static readonly PowerModeOption[] AllPowerModes =
    {
        new(NvapiService.PStateOptimalPower,   "Optimal power",
            "lowest power, drops clocks hardest"),
        new(NvapiService.PStateMaxPerf,        "Prefer maximum performance",
            "holds full clocks"),
        new(NvapiService.PStateAdaptive,       "Adaptive",
            "clocks follow the load"),
        new(NvapiService.PStateDriverManaged,  "NVIDIA driver-controlled (Default)",
            "the driver decides"),
        new(NvapiService.PStateConsistentPerf, "Prefer consistent performance",
            "steadier clocks, less boosting"),
    };

    /// <summary>Only the modes this GPU and driver actually offer.</summary>
    public ObservableCollection<PowerModeOption> PowerModeOptions { get; } = new();

    [ObservableProperty] private uint _powerModeAc      = NvapiService.PStateDriverManaged;
    [ObservableProperty] private uint _powerModeBattery = NvapiService.PStateDriverManaged;

    /// <summary>
    /// Fills the mode list and both dropdowns. On a laptop a saved choice always wins; the driver's
    /// current mode only fills in a choice never made, which on a fresh install is the real state.
    /// </summary>
    private void LoadPowerModes()
    {
        // What Systema already knows about the driver: no driver call here. RefreshFromDriverAsync
        // reads it again when Core/NvidiaDriverRules.cs says so, and this runs again with the answer.
        var known = NvidiaDriverState.Peek().Known;
        uint live = known?.PowerMode ?? NvapiService.PStateOptimalPower;
        bool settingPresent = known?.PowerModePresent ?? false;   // a fallback is not evidence of anything
        bool onBattery = IsLaptop && _power.IsOnBattery();

        // Pre-Turing cards don't get "NVIDIA driver-controlled" or "Prefer consistent performance"
        // — NVIDIA's own app gates those on Turing and newer (see NvapiService.GetGpuArchitecture
        // for how that was established). Unknown architecture keeps the full list: showing an
        // extra mode is a smaller failure than hiding one the user actually has.
        uint arch = known?.Architecture ?? 0;
        bool turingPlus = arch == 0 || arch >= NvapiService.ArchTuring;

        var shown = (turingPlus
                ? AllPowerModes
                : AllPowerModes.Where(m => m.Value != NvapiService.PStateDriverManaged
                                        && m.Value != NvapiService.PStateConsistentPerf))
            .ToList();

        // Whatever the card is ACTUALLY set to must be selectable — the driver accepts values
        // outside NVIDIA's own enum, so a machine can genuinely be sitting on one and a blank box
        // would be worse. But only for a value read from the driver: on a GTX 1060 the "setting
        // not present" fallback was 2, this branch re-added 2, and the Turing gate that had just
        // excluded it was silently undone. A default is not evidence of anything.
        if (settingPresent && shown.All(m => m.Value != live))
        {
            var named = AllPowerModes.FirstOrDefault(m => m.Value == live);
            shown.Add(named ?? new PowerModeOption(live, $"Mode {live}", "reported by your driver"));
            _log.Warn("NvidiaGpuViewModel",
                      $"Driver is on mode {live}, which is not in the list for this GPU " +
                      $"(arch 0x{arch:X}) — adding it so the current state stays visible");
        }

        // Only rebuild when the list ACTUALLY changed. Clearing a collection a ComboBox is bound
        // to nulls its selection, and that null writes straight back through the TwoWay binding —
        // which is what made "Re-detect" look like it reset the power mode.
        if (!PowerModeOptions.Select(o => o.Value).SequenceEqual(shown.Select(o => o.Value)))
        {
            PowerModeOptions.Clear();
            foreach (var m in shown) PowerModeOptions.Add(m);
        }

        // DESKTOP: one mode, and the driver is the only source of truth — mirror it. Nothing
        // re-applies it afterwards (the power-source watcher is laptop-only), so picking a mode
        // here simply sets it once and that is the end of it.
        //
        // LAPTOP: the two SAVED choices are the truth. The driver's one value is a poor record of
        // either, because Systema itself swaps it on every plug and unplug: at launch it can be the
        // OTHER source's mode (shut down on battery, started plugged in), a driver update's reset,
        // another app's change, or the fallback for a failed read. Showing it for the source we
        // were on is how both dropdowns ended up on one mode and the user's choice got lost.
        if (!IsLaptop)
        {
            PowerModeAc = live;
        }
        else
        {
            uint? savedAc      = SavedMode(_settings.NvidiaPowerModeAc);
            uint? savedBattery = SavedMode(_settings.NvidiaPowerModeBattery);
            PowerModeAc      = savedAc      ?? live;
            PowerModeBattery = savedBattery ?? live;

            // Before 0.7.369 only the dropdown you changed was saved. Fill in the other one while
            // we're on its power source, where the driver's value is the best evidence of its state.
            // On the saved source the driver just holds the mode Systema applied, which proves nothing.
            bool onUnsavedSource = onBattery ? savedBattery is null : savedAc is null;
            if (settingPresent && (savedAc is null) != (savedBattery is null) && onUnsavedSource)
                SavePowerModes();
        }

        // Everything needed to action a "my NVIDIA app shows a different list" report without
        // another round of guessing: the card, its architecture, the driver, and what we chose to
        // show. NVIDIA gates this list themselves and we are mirroring their rule, so a mismatch
        // is a data point about their rule, not a bug we can reason our way to.
        _log.Info("NvidiaGpuViewModel",
                  $"Power modes — GPU='{AdapterName}' arch=0x{arch:X} driver={known?.DriverNumber ?? 0} " +
                  $"turingPlus={turingPlus} shown=[{string.Join(", ", shown.Select(m => $"{m.Value}:{m.Label}"))}] " +
                  $"live={live} AC={PowerModeAc} battery={PowerModeBattery} onBattery={onBattery}");
    }

    /// <summary>The saved choice for one power source, or null when it was never made.</summary>
    private static uint? SavedMode(string saved) => uint.TryParse(saved, out uint v) ? v : null;

    partial void OnPowerModeAcChanged(uint value)
    {
        if (_loading) return;
        lock (_powerModeLock)
        {
            SavePowerModes();
            if (!IsLaptop || !_power.IsOnBattery())
                Apply(_nvapi.SetPowerMode(value), "GPU power management mode");
        }
    }

    partial void OnPowerModeBatteryChanged(uint value)
    {
        if (_loading) return;
        lock (_powerModeLock)
        {
            SavePowerModes();
            if (IsLaptop && _power.IsOnBattery())
                Apply(_nvapi.SetPowerMode(value), "GPU power management mode");
        }
    }

    // Both are saved together. The one not being changed shows the real state until it's chosen,
    // and saving it now means there is always something to put back when the plug goes in or out.
    private void SavePowerModes()
    {
        _settings.NvidiaPowerModeAc = PowerModeAc.ToString();
        if (IsLaptop) _settings.NvidiaPowerModeBattery = PowerModeBattery.ToString();
    }

    /// <summary>A power notification: plugged in or unplugged, or only the battery level changed.</summary>
    private PowerModeTrigger PowerTrigger()
    {
        bool now     = _power.IsOnBattery();
        bool changed = now != _lastOnBattery;
        _lastOnBattery = now;
        return changed ? PowerModeTrigger.PowerSourceChanged : PowerModeTrigger.BatteryLevelOnly;
    }

    /// <summary>
    /// Puts the saved mode for the power source we're on back into the driver, only when
    /// Core/NvidiaDriverRules.cs (power-mode rules) says it's needed: never for a battery-level
    /// notification, never for a source the user never chose, and not when what Systema knows says
    /// the driver already holds it. The driver holds one global value, so "a different mode on
    /// battery" only exists because Systema swaps it. Laptops only.
    /// </summary>
    private void KeepSavedPowerMode(PowerModeTrigger trigger)
    {
        if (!IsNvidiaPresent) return;
        lock (_powerModeLock)
        {
            bool onBattery = _power.IsOnBattery();
            uint? want = SavedMode(onBattery ? _settings.NvidiaPowerModeBattery : _settings.NvidiaPowerModeAc);

            var d = DecideKeep(trigger, want);
            if (d.Action == PowerModeKeepAction.ReadThenDecide)
            {
                // Someone else changed NVIDIA's settings, or a new driver: one read, then decide on
                // what the driver really holds (a failed read reports Optimal power, never a match).
                NvidiaDriverState.Get();
                d = DecideKeep(trigger, want);
            }
            if (d.Action != PowerModeKeepAction.PutSavedModeBack) return;

            var r = _nvapi.SetPowerMode(want!.Value);   // one write; remembered by NvidiaDriverState
            string msg = $"Put the saved pstate {want} back on {(onBattery ? "battery" : "AC")} ({trigger}: {d.Rule}): {r.Message}";
            if (r.Success) _log.Info("NvidiaGpuViewModel", msg);
            else           _log.Warn("NvidiaGpuViewModel", msg);
        }
    }

    /// <summary>The power-mode rules on what Systema knows, without asking the driver.</summary>
    private PowerModeKeepDecision DecideKeep(PowerModeTrigger trigger, uint? want)
    {
        var (known, current) = NvidiaDriverState.Peek();
        return NvidiaDriverRules.DecideKeep(new PowerModeKeepFacts(
            Laptop:       IsLaptop,
            Trigger:      trigger,
            HasSavedMode: want is not null,
            KnownCurrent: current,
            KnownMatches: known is { PowerModePresent: true } && known.PowerMode == want));
    }

    partial void OnPowerSavingOnChanged(bool value)
    {
        if (_loading) return;
        PowerSavingDetected = value ? OnText : OffText;
        _settings.NvidiaGpuPreferMaxPerformance = !value;
        Apply(_service.SetPowerSaving(_adapters, on: value), "GPU power management");
        UpdateRebootHint();
    }

    private void Apply(TweakResult result, string what)
    {
        StatusMessage = result.Message;
        if (result.Success) _log.Info("NvidiaGpuViewModel", $"Applied {what}: {result.Message}");
        else                _log.Warn("NvidiaGpuViewModel", $"Apply {what} failed: {result.Message}");
    }

    [RelayCommand]
    private void ResetSetting(string? id)
    {
        if (!IsNvidiaPresent) return;
        _loading = true;
        try { PowerSavingOn = true; PowerSavingDetected = OnText; }
        finally { _loading = false; }
        _settings.NvidiaGpuPreferMaxPerformance = false;
        Apply(_service.RevertAll(_adapters), "Reset");
        UpdateRebootHint();
    }

    [RelayCommand]
    private void RevertAll()
    {
        if (!IsNvidiaPresent) return;
        var r = _service.RevertAll(_adapters);
        LoadFromRegistry();
        _settings.NvidiaGpuPreferMaxPerformance = false;
        StatusMessage = r.Message;
        _log.Info("NvidiaGpuViewModel", $"Revert all: {r.Message}");
    }

    partial void OnReapplyAfterDriverUpdateChanged(bool value)
    {
        _settings.NvidiaGpuReapplyEnabled = value;
        _log.Info("NvidiaGpuViewModel", $"Re-apply after driver update set to {value}.");
    }

    // ── Max Frame Rate (FPS cap) — reads/writes the SAME DRS setting the NVIDIA app uses ──

    /// <summary>The FPS cap from what Systema knows about the driver: no driver call.</summary>
    private void LoadFpsCap()
    {
        var known = NvidiaDriverState.Peek().Known;
        IsFpsCapAvailable = known?.Available ?? false;
        if (!IsFpsCapAvailable) { FpsCapCurrentText = ""; return; }
        int cur = known!.FpsCap;
        FpsCapInput = cur;                                  // reflect the REAL value (0 when off)
        _lastLoadedCap = cur;
        FpsCapCurrentText = cur > 0
            ? $"Currently capped at {cur} FPS"
            : "Currently: Off (no frame limit)";
    }

    /// <summary>
    /// Reads the driver off the UI thread only when Core/NvidiaDriverRules.cs (read rules) says so
    /// (you asked, nothing known yet, a new driver, NVIDIA's settings changed since), then shows it.
    /// When nothing changed this costs a file time and a registry read, and never wakes the GPU.
    /// The editable FPS box is only refilled when the user hasn't typed a different value.
    /// </summary>
    private async Task RefreshFromDriverAsync(bool userAsked = false)
    {
        if (!IsNvidiaPresent) return;
        var before = NvidiaDriverState.Peek().Known;
        var known  = await Task.Run(() => NvidiaDriverState.Get(userAsked));
        if (!userAsked && ReferenceEquals(known, before)) return;   // nothing new to show

        _loading = true;
        try { LoadPowerModes(); }
        finally { _loading = false; }

        IsFpsCapAvailable = known.Available;
        if (!known.Available) { FpsCapCurrentText = ""; return; }
        if (FpsCapInput == _lastLoadedCap) FpsCapInput = known.FpsCap;   // user hasn't edited → keep in sync
        _lastLoadedCap = known.FpsCap;
        FpsCapCurrentText = known.FpsCap > 0
            ? $"Currently capped at {known.FpsCap} FPS"
            : "Currently: Off (no frame limit)";
    }

    /// <summary>
    /// Periodic/on-navigate refresh (IAutoRefreshable). A change made elsewhere (Home's "Cap FPS to
    /// monitor refresh rate", or the NVIDIA app itself) shows here as soon as NVIDIA's settings files
    /// change, without asking the driver on every tick the way it used to (every 1 to 5 seconds kept
    /// a laptop's NVIDIA GPU awake the whole time this page was open).
    /// </summary>
    public async Task RefreshAsync()
    {
        // Keeps GPU power management and its restart banner true to the registry, e.g. after Home's
        // suggestion or the startup re-apply wrote it. A plain registry read, cheap enough every tick.
        if (IsNvidiaPresent)
        {
            _loading = true;
            try { ReadPowerSaving(); }
            finally { _loading = false; }
        }

        if (_fpsRefreshing) return;
        _fpsRefreshing = true;
        try { await RefreshFromDriverAsync(); }
        finally { _fpsRefreshing = false; }
    }

    [RelayCommand]
    private void ApplyFpsCap()
    {
        if (!IsFpsCapAvailable) return;
        int v = FpsCapInput;
        if (v <= 0) { ResetFpsCap(); return; }              // 0 (or blank) + Apply = reset
        v = Math.Clamp(v, 20, 999);                         // allowed range 20–999
        var r = _nvapi.SetMaxFrameRate(v);
        StatusMessage = r.Message;
        if (!r.Success) _log.Warn("NvidiaGpuViewModel", $"ApplyFpsCap failed: {r.Message}");
        LoadFpsCap();                                       // re-read so the box shows the real applied value
    }

    [RelayCommand]
    private void ResetFpsCap()
    {
        if (!IsFpsCapAvailable) return;
        var r = _nvapi.SetMaxFrameRate(0);                  // remove the override entirely
        StatusMessage = r.Message;
        LoadFpsCap();
    }

    [RelayCommand]
    private void UseMonitorRefresh()
    {
        int hz = GetPrimaryRefreshHz();
        if (hz <= 0) { StatusMessage = "Couldn't read your monitor's refresh rate."; return; }
        // Snap to the nearest multiple of 5 so a "59 Hz" panel becomes a clean 60, 74 -> 75, 76 -> 75.
        int rounded = Math.Clamp((int)(Math.Round(hz / 5.0) * 5), 20, 999);
        FpsCapInput = rounded;
        StatusMessage = $"Set to {rounded} FPS (your monitor runs at {hz} Hz) — click Apply to enforce it.";
    }

    /// <summary>Primary monitor's current refresh rate in Hz (0 if unreadable).</summary>
    private static int GetPrimaryRefreshHz()
    {
        try
        {
            var dm = new DEVMODE();
            dm.dmSize = (ushort)Marshal.SizeOf<DEVMODE>();
            return EnumDisplaySettings(null, ENUM_CURRENT_SETTINGS, ref dm) ? (int)dm.dmDisplayFrequency : 0;
        }
        catch { return 0; }
    }

    private const int ENUM_CURRENT_SETTINGS = -1;
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint   dmFields;
        public int    dmPositionX, dmPositionY;
        public uint   dmDisplayOrientation, dmDisplayFixedOutput;
        public short  dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint   dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint   dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    // ── NVENC encoding redirect ────────────────────────────────────────────────

    private void LoadNvenc()
    {
        bool nvencExists = NvidiaGpuService.IsNvencPresent();
        bool hasIgpu     = NvidiaGpuService.HasNonNvidiaGpu();
        IsNvencToggleAvailable = nvencExists && hasIgpu;
        if (!IsNvencToggleAvailable) return;

        _loading = true;
        try
        {
            NvencEnabled = NvidiaGpuService.IsNvencEnabled();
            NvencDetected = NvencEnabled ? "On" : "Off";
            IGpuName = DetectIGpuName();
        }
        finally { _loading = false; }
    }

    /// <summary>
    /// Called from App.xaml.cs on startup. If the user chose to disable NVENC but a driver
    /// update restored the DLLs, re-disable them automatically.
    /// </summary>
    public static void ReEnforceNvenc(SettingsService settings)
    {
        bool? saved = settings.NvencEncodingDisabled;
        if (saved != true) return;
        if (!NvidiaGpuService.IsNvencPresent()) return;
        if (!NvidiaGpuService.IsNvencEnabled()) return;   // already off, nothing to do
        var r = NvidiaGpuService.DisableNvenc();
        // A failure means encoding stays on against the user's choice: a warning, not a quiet info line.
        if (r.Success) _log.Info("NvidiaGpuViewModel", "Re-enforced NVENC disable after driver update.");
        else           _log.Warn("NvidiaGpuViewModel", $"NVENC re-enforce failed: {r.Message}");
    }

    partial void OnNvencEnabledChanged(bool value)
    {
        if (_loading) return;
        var r = value ? NvidiaGpuService.EnableNvenc() : NvidiaGpuService.DisableNvenc();
        StatusMessage = r.Message;
        if (r.Success)
        {
            _settings.NvencEncodingDisabled = !value;
            // What's really in effect: off is only "Off" once every layer holds.
            NvencDetected = NvidiaGpuService.IsNvencEnabled() ? "On" : "Off";
            _log.Info("NvidiaGpuViewModel", $"NVENC encoding: enabled={value}");
            if (!value) SayWhichAppsToRestart();
        }
        else
        {
            _loading = true;
            try { NvencEnabled = !value; }
            finally { _loading = false; }
        }
    }

    /// <summary>
    /// After turning encoding off: apps that loaded NVIDIA's encoder before keep it until they
    /// restart, so they're named on the page. Off the UI thread (it reads every app's loaded files).
    /// </summary>
    private async void SayWhichAppsToRestart()
    {
        try
        {
            string before = StatusMessage;
            var apps = await Task.Run(NvidiaGpuService.AppsHoldingNvidiaEncoder);
            string note = NvencWindowsEncoderRules.RestartNote(apps);
            if (note.Length > 0 && StatusMessage == before) StatusMessage = $"{before} {note}";
            if (apps.Count > 0) _log.Info("NvidiaGpuViewModel", $"Still holding NVIDIA's encoder until restarted: {string.Join(", ", apps)}");
        }
        catch (Exception ex) { _log.Warn("NvidiaGpuViewModel", $"Checking which apps hold NVIDIA's encoder failed: {ex.Message}"); }
    }

    [RelayCommand]
    private void ResetNvenc()
    {
        if (!IsNvencToggleAvailable) return;
        _loading = true;
        try
        {
            // Every layer comes back (the encoder files and Windows' encoder lists), whatever the
            // toggle showed: a partly-off state still needs the rest put back.
            var r = NvidiaGpuService.EnableNvenc();
            StatusMessage = r.Success ? "NVIDIA video encoding restored to default." : r.Message;
            _settings.NvencEncodingDisabled = null;
            NvencEnabled = true;
            NvencDetected = "On";
        }
        finally { _loading = false; }
    }

    private static string DetectIGpuName()
    {
        try
        {
            using var s = new System.Management.ManagementObjectSearcher(
                "SELECT Name FROM Win32_VideoController");
            foreach (System.Management.ManagementObject mo in s.Get())
            {
                string name = mo["Name"]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (name.IndexOf("nvidia", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (name.IndexOf("Microsoft Basic", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                if (name.IndexOf("Microsoft Remote", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                return name;
            }
        }
        catch { }
        return "integrated GPU";
    }

    private Microsoft.Win32.PowerModeChangedEventHandler? _powerModeChanged;

    public void Dispose()
    {
        if (_onNvidiaSettingsChanged != null)
        {
            NvidiaDriverState.UnwatchSettings(_onNvidiaSettingsChanged);
            _onNvidiaSettingsChanged = null;
        }
        if (_powerModeChanged != null)
        {
            Microsoft.Win32.SystemEvents.PowerModeChanged -= _powerModeChanged;
            _powerModeChanged = null;
        }
    }
}
