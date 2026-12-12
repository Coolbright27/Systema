// ════════════════════════════════════════════════════════════════════════════
// DashboardViewModel.cs  ·  Live status hub + Auto-Pilot optimizer
// ════════════════════════════════════════════════════════════════════════════
//
// The new dashboard shows three live status indicators (Task Sleep, Game Boost,
// Privacy), a list of apps currently being napped, an Auto-Pilot card that
// checks and applies the full recommended optimisation set in one click, and a
// system info footer (power plan, RAM usage).
//
// Auto-Pilot checks (and applies if needed):
//   1. Page file size         — configured to recommended MB based on installed RAM
//   2. Data collection        — telemetry services disabled
//   3. Power plan             — High Performance
//   4. Battery power (if any) — Balanced / 99% DC cap on battery
//   5. Game Boost             — master switch on
//   6. DNS                    — Cloudflare 1.1.1.1
//   7. Preview updates        — blocked
//   8. CPU core efficiency    — forced core parking enabled
//   9. Launch on startup      — Systema starts with Windows
//  10. SMBv1                  — left as it is (Core/SmbV1Rules.cs); removing it is a suggestion only
//
// The button is disabled (greyed) once all items are already applied.
// It shows "Optimizing…" with loading state while running.
//
// RELATED FILES
//   Views/DashboardView.xaml      — binds to all properties here
//   Services/GameBoosterService   — game boost status
//   ViewModels/TaskSleepViewModel — napped process list
//   Services/ServiceControlService — telemetry status + disable
// ════════════════════════════════════════════════════════════════════════════

using System.Collections.ObjectModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Systema.Core;
using Systema.Services;
using static Systema.Core.ThreadHelper;
using System.IO;

namespace Systema.ViewModels;

/// <summary>Single item in the Auto-Pilot checklist.</summary>
public class AutoPilotItem
{
    public string Label  { get; set; } = "";
    public bool   IsDone { get; set; }
    public string Detail { get; set; } = "";
}

/// <summary>A single "recommended change" card in the Auto Pilot feed. Built from a pending
/// checklist item; the Label is the join key to the apply meta in DashboardViewModel.</summary>
public class Recommendation
{
    public string Label  { get; init; } = "";
    public string Title  { get; init; } = "";
    public string Why    { get; init; } = "";
    public string Safety { get; init; } = "Safe · Reversible";

    /// <summary>The reasoning WITHOUT the trailing trade-off sentence.</summary>
    public string WhyBody    => Split(Why).Body;
    /// <summary>Just the trade-off / caveat, so the card can show it as its own callout
    /// instead of burying it at the end of a paragraph. Empty when there isn't one.</summary>
    public string Tradeoff   => Split(Why).Trade;
    public bool   HasTradeoff => Tradeoff.Length > 0;

    // The recommendation copy marks its caveat with one of these three openers.
    private static readonly string[] TradeoffMarkers = { "Cons:", "Tradeoff:", "Possible issue:" };

    private static (string Body, string Trade) Split(string why)
    {
        if (string.IsNullOrEmpty(why)) return ("", "");
        foreach (string marker in TradeoffMarkers)
        {
            int i = why.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (i >= 0) return (why[..i].TrimEnd(), why[(i + marker.Length)..].Trim());
        }
        return (why, "");
    }
}

public partial class DashboardViewModel : ObservableObject, IAutoRefreshable
{
    // ── Services ──────────────────────────────────────────────────────────────
    private readonly GameBoosterService         _gameBooster;
    private readonly TaskSleepViewModel         _taskSleepVm;
    private readonly ServiceControlService      _serviceControl;
    private readonly MemoryService              _memoryService;
    private readonly DnsService                 _dnsService;
    private readonly PowerPlanService           _powerPlan;
    private readonly WindowsUpdateTweaksService _wuTweaks;
    private readonly CoreParkingService         _corePark;
    private readonly SettingsService            _settings;
    private readonly OptionalFeaturesService    _optFeatures;
    private readonly SystemStabilityService     _stability;
    private readonly GraphicsTweaksService      _graphics;
    private readonly ThermalManagementService   _thermal;
    private static readonly LoggerService _log = LoggerService.Instance;

    // ── Header badges ───────────────────────────────────────────────────────
    // Reflects the actual elevation state of the running process rather than a
    // hardcoded label. The app gates launch on elevation (see AdminCheckService),
    // so in practice this is true — but binding it keeps the badge honest.
    public bool   IsAdministrator   => AdminCheckService.IsAdmin();
    public string AdminBadgeText    => IsAdministrator ? "Administrator" : "Standard User";

    // ── Status pills ──────────────────────────────────────────────────────────
    [ObservableProperty] private bool   _taskSleepActive;
    [ObservableProperty] private int    _nappedAppCount;
    [ObservableProperty] private string _taskSleepStatus = "Off";

    [ObservableProperty] private bool   _gameBoostActive;
    [ObservableProperty] private bool   _gamesDetected;
    [ObservableProperty] private bool   _gameBoostEnabled;
    [ObservableProperty] private string _gameBoostStatus = "Idle";

    [ObservableProperty] private bool   _dataCollectionBlocked;
    [ObservableProperty] private string _dataCollectionStatus = "Checking…";
    /// <summary>The line under "Data collection" on Home, saying why it reads what it reads.</summary>
    [ObservableProperty] private string _dataCollectionDetail = "What Windows sends Microsoft about your PC";

    /// <summary>
    /// Home's "Data collection" value and explanation. "Blocked" only when No Telemetry Pro is fully
    /// in effect (policies, telemetry services and the extra services), exactly what its switch on
    /// Cleanup &amp; Privacy shows; "Reduced" when just the telemetry services are off.
    /// </summary>
    internal static (string Status, string Detail) DescribeDataCollection(bool noTelemetryProOn, bool telemetryServicesOff) =>
        noTelemetryProOn     ? ("Blocked", "Stopped by No Telemetry Pro") :
        telemetryServicesOff ? ("Reduced", "Partly blocked. No Telemetry Pro stops the rest") :
                               ("On",      "Windows default. No Telemetry Pro can stop it");

    // System Health — single aggregate indicator across the modules. Optimal when the
    // app is elevated, telemetry is blocked, and Auto-Pilot's recommendations are applied.
    [ObservableProperty] private bool   _systemHealthOptimal = true;
    [ObservableProperty] private string _systemHealthStatus  = "Checking…";

    // ── Home: live status ─────────────────────────────────────────────────────
    // What the Home header says about the PC right now. Most of it reuses values this view model
    // already refreshes; the old page computed them and never showed them.
    [ObservableProperty] private string _homeHeadline = "Checking your PC…";
    [ObservableProperty] private string _homeSubline  = "";
    /// <summary>True when the headline is flagging something to fix (shows the attention icon).</summary>
    [ObservableProperty] private bool   _hasHomeIssues;

    /// <summary>What Home's headline is built from. Plain values, so the wording is testable.</summary>
    internal readonly record struct HomeFacts(
        bool GameBoost, string? GameName, bool AutoPilotOn, bool IsAdmin, bool EngineOn,
        string DataCollection, int Applied, int Total, int Resting);

    /// <summary>
    /// Home's headline and the line under it. Anything worth fixing is named, most important
    /// first, with where to fix it: not running as administrator, the Systema Engine off, Windows
    /// collecting data (No Telemetry Pro off or partly undone), and recommended optimizations
    /// still off while Auto Pilot is off. A running game boost takes the headline instead, and
    /// only a PC with nothing to flag is called in good shape.
    /// </summary>
    internal static (string Headline, string Subline, bool HasIssues) ComposeHomeStatus(HomeFacts f)
    {
        string resting = f.EngineOn && f.Resting > 0
            ? $" {f.Resting} background app{(f.Resting == 1 ? " is" : "s are")} resting right now."
            : "";

        if (f.GameBoost)
            return ($"Game Boost is running for {f.GameName ?? "your game"}.",
                    "Background apps are resting and Windows is staying out of the way until the game closes.",
                    false);

        // (title, what to do) pairs, most important first.
        var issues = new List<(string Title, string Fix)>();
        if (!f.IsAdmin)
            issues.Add(("Systema isn't running as administrator",
                        "Restart it as administrator so it can change system settings."));
        if (!f.EngineOn)
            issues.Add(("The Systema Engine is off",
                        "Background apps aren't being rested. Turn it on in Systema Engine."));
        if (f.DataCollection == "On")
            issues.Add(("Windows is collecting data about how you use your PC",
                        "Turn on No Telemetry Pro in Cleanup & privacy to stop it."));
        else if (f.DataCollection == "Reduced")
            issues.Add(("Windows data collection is only partly blocked",
                        "Turn on No Telemetry Pro in Cleanup & privacy to block the rest."));
        int pending = f.Total - f.Applied;
        if (!f.AutoPilotOn && f.Total > 0 && pending > 0)
            issues.Add(($"{pending} recommended optimization{(pending == 1 ? " isn't" : "s aren't")} on",
                        "Turn on Auto Pilot, or apply them one at a time from Suggestions."));

        if (issues.Count == 1)
            return (issues[0].Title + ".", issues[0].Fix + resting, true);

        if (issues.Count > 1)
            return ($"{issues.Count} things need your attention.",
                    string.Join(" ", issues.Select(i => i.Title + ".")) + resting,
                    true);

        if (f.AutoPilotOn)
            return ("Your PC is tuned and staying that way.",
                    $"Auto Pilot is keeping {f.Applied} optimization{(f.Applied == 1 ? "" : "s")} in place and puts them back if anything changes them." + resting,
                    false);

        return f.Total > 0
            ? ("Your PC is in great shape.",
               $"All {f.Total} recommended optimizations are on. Turn on Auto Pilot to keep them that way." + resting,
               false)
            : ("Checking your PC…", "Checking which optimizations fit this PC…", false);
    }
    /// <summary>Every app Task Sleep is resting right now (NappedAppCount stops at 8).</summary>
    [ObservableProperty] private int    _restingAppCount;
    [ObservableProperty] private string _coresParkedText = "—";
    [ObservableProperty] private string _batteryText = "—";
    [ObservableProperty] private bool   _hasBatteryFact;

    /// <summary>Home's "Today" list. Shared with the feed, which fills it from the log.</summary>
    public ObservableCollection<ActivityEntry> Activity => ActivityFeed.Instance.Entries;

    // The card shows the newest 10, with "Show more" for the rest (the feed keeps 30), like the
    // lists in Windows Settings. A long day no longer turns Home into one endless card. The rows
    // past 10 are hidden in the view (PreviewRowVisibilityConverter), not removed, so the list
    // stays bound to the live feed and only a new entry fades in.
    internal const int ActivityPreviewCount = 10;

    /// <summary>True when there's more than the preview, so "Show more" has something to show.</summary>
    public bool HasMoreActivity => Activity.Count > ActivityPreviewCount;

    [ObservableProperty] private bool _showAllActivity;

    [RelayCommand]
    private void ToggleShowAllActivity() => ShowAllActivity = !ShowAllActivity;

    private void OnActivityChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => OnPropertyChanged(nameof(HasMoreActivity));

    // ── Home: device header (like Windows Settings > Home) ────────────────────
    // Read once, in the background, by LoadDeviceIdentity. Purely for display.
    [ObservableProperty] private string _deviceName  = Environment.MachineName;
    [ObservableProperty] private string _deviceModel = "";
    /// <summary>A small, decoded-down copy of the desktop wallpaper, or null to show the fallback tile.</summary>
    [ObservableProperty] private System.Windows.Media.ImageSource? _wallpaperImage;

    // Parked-core count comes from a performance counter. Reading it takes a few milliseconds,
    // so it runs off the UI thread and at most every few seconds.
    private DateTime _lastParkingRead = DateTime.MinValue;
    private int      _parkingReadInFlight;

    // ── Napping list ──────────────────────────────────────────────────────────
    /// <summary>Names of processes currently napped by Task Sleep (top 8).</summary>
    public ObservableCollection<string> NappedApps { get; } = new();

    // ── System info footer ────────────────────────────────────────────────────
    [ObservableProperty] private string _activePlan   = "—";
    [ObservableProperty] private string _ramUsageText = "—";
    [ObservableProperty] private string _statusMessage = "Loading…";

    // ── Status line (Core/StatusLineRules.cs) ─────────────────────────────────
    // Anything written to StatusMessage counts as a result to read; the 1-second refresh only
    // clears the line when the rules allow, so "Applied" and "Couldn't apply" stay long enough
    // to be seen (audit #19). Work in progress and failures are marked where they happen.
    private readonly StatusLine _statusLine = new();
    partial void OnStatusMessageChanged(string value) => _statusLine.Shown(StatusKind.Done);
    private void ShowStatus(string text, StatusKind kind) { StatusMessage = text; _statusLine.Shown(kind); }
    private void ShowRefreshStatus(string text) { if (_statusLine.RefreshMayReplace()) ShowStatus(text, StatusKind.Idle); }

    // ── Auto-Pilot ────────────────────────────────────────────────────────────
    [ObservableProperty] private bool   _isAutoPilotRunning;
    [ObservableProperty] private bool   _isAutoPilotApplied;
    [ObservableProperty] private int    _autoPilotPendingCount;
    [ObservableProperty] private string _autoPilotButtonText = "Checking…";

    /// <summary>
    /// Auto-Pilot Mode — when true, all Auto-Pilot-managed settings across every
    /// tab are locked (grayed out) and auto-healed every 30 s if they drift.
    /// Persisted to HKCU so the mode survives app updates and restarts.
    /// </summary>
    [ObservableProperty] private bool _autoPilotModeEnabled;

    // Throttle: re-check auto-pilot status at most once every 30s during refresh ticks
    private DateTime _lastAutoPilotCheck = DateTime.MinValue;
    private int      _autoPilotCheckInFlight; // Interlocked flag

    // ── Auto Pilot Mode: keeping each setting in place ────────────────────────
    // The promise is "puts them back if anything changes them". That used to live only in
    // Home's refresh, so it worked after a silent start (when nothing ever stopped that refresh)
    // and stopped for good once the window had been opened and closed. And ONE drifted item
    // re-ran the whole pass (services, DNS, DISM, gpupdate plus a Windows Update scan...), so an
    // item that could never read done looped all of it every 30 s.
    //
    // Now this timer checks every 5 minutes whatever the window is doing, only the items that
    // drifted are put back (each with its own apply, the same one the full pass uses), and an
    // item that won't stay put is retried after 30 min, then 2 h, then every 8 h.
    private static readonly TimeSpan KeeperInterval = TimeSpan.FromMinutes(5);
    private readonly DispatcherTimer _keeperTimer;
    // Per drifted item: how many times it has been put back since it last read done, and when.
    // UI thread only (the checks and heals all run there).
    private readonly Dictionary<string, (int Attempts, DateTime LastTry)> _healState = new();

    /// <summary>Live checklist shown inside the Auto-Pilot card.</summary>
    public ObservableCollection<AutoPilotItem> AutoPilotChecklist { get; } = new();

    // ── Auto Pilot redesign: status card + one-at-a-time suggestion queue ──────
    /// <summary>Every pending suggestion for this PC. The view shows ONE at a time
    /// (CurrentRecommendation) and the user steps through them with the arrows.</summary>
    public ObservableCollection<Recommendation> Recommendations { get; } = new();
    [ObservableProperty] private bool   _hasRecommendations;

    // Which suggestion the focus card is showing.
    private int _recIndex;
    [ObservableProperty] private Recommendation? _currentRecommendation;
    [ObservableProperty] private string _recPositionText = "";
    [ObservableProperty] private bool   _canGoPrevRec;
    [ObservableProperty] private bool   _canGoNextRec;
    [ObservableProperty] private bool   _autoPilotActive;            // drives the status dot colour
    [ObservableProperty] private string _autoPilotStatusLine = "Checking…";
    [ObservableProperty] private bool   _seeWhatsOnExpanded;

    /// <summary>The recommendations the user dismissed, shown in the Dismissed popup.</summary>
    public ObservableCollection<Recommendation> Dismissed { get; } = new();
    [ObservableProperty] private int  _dismissedCount;
    [ObservableProperty] private bool _hasDismissed;

    // Recommendations the user dismissed (persisted), and the per-item apply meta.
    private readonly HashSet<string> _dismissed = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, (string Title, string Why, Func<Task> Apply)> _recMeta = new();
    private const string DismissedRegKey = @"Software\Systema\AutoPilot";

    // Recommendation-ONLY items (Suggestions & nags, Start web search): surfaced in the feed so they
    // can be applied with one click, but deliberately NOT part of the Auto-Pilot checklist / Apply-all.
    private readonly Win11CleanupService _win11 = new();
    private readonly AudioService        _audio = new();
    private readonly NvapiService        _nvapi = new();
    private readonly NvidiaGpuService    _nvidiaGpu = new();
    private readonly IntelGpuService     _intelGpu = new();
    private readonly List<AutoPilotItem> _extraRecs = new();

    // ── Constructor ───────────────────────────────────────────────────────────

    public DashboardViewModel(
        GameBoosterService         gameBooster,
        TaskSleepViewModel         taskSleepVm,
        ServiceControlService      serviceControl,
        MemoryService              memoryService,
        DnsService                 dnsService,
        PowerPlanService           powerPlan,
        WindowsUpdateTweaksService wuTweaks,
        CoreParkingService         corePark,
        SettingsService            settings,
        OptionalFeaturesService    optFeatures,
        SystemStabilityService     stability,
        GraphicsTweaksService      graphics,
        ThermalManagementService   thermal)
    {
        _gameBooster    = gameBooster;
        _taskSleepVm    = taskSleepVm;
        _serviceControl = serviceControl;
        _memoryService  = memoryService;
        _dnsService     = dnsService;
        _powerPlan      = powerPlan;
        _wuTweaks       = wuTweaks;
        _corePark       = corePark;
        _settings       = settings;
        _optFeatures    = optFeatures;
        _stability      = stability;
        _graphics       = graphics;
        _thermal        = thermal;

        // Restore persisted mode — no PropertyChanged callback fires on field-init.
        _autoPilotModeEnabled = _settings.AutoPilotModeEnabled;

        _recMeta = BuildRecMeta();
        LoadDismissed();
        RebuildDismissed();

        // The feed lives for the whole app, as does this view model, so this never needs undoing.
        Activity.CollectionChanged += OnActivityChanged;

        LoadDeviceIdentity();

        // Auto Pilot Mode's keeper: runs whatever page is up and whether or not the window is open.
        // Off costs nothing (the tick returns at once). Skips the recommendation-only extras, which
        // only the Suggestions feed on Home needs.
        _keeperTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = KeeperInterval };
        _keeperTimer.Tick += (_, _) =>
        {
            if (_settings.AutoPilotModeEnabled) _ = CheckAndHealAsync(withExtras: false);
        };
        _keeperTimer.Start();

        _ = InitAsync();
    }

    // ── Home: device header ───────────────────────────────────────────────────

    private void LoadDeviceIdentity()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            string name  = ReadDeviceName();
            string model = ReadDeviceModel();
            var wallpaper = LoadWallpaperThumbnail();
            dispatcher?.BeginInvoke(new Action(() =>
            {
                DeviceName     = name;
                DeviceModel    = model;
                WallpaperImage = wallpaper;
            }));
        });
    }

    /// <summary>The name Windows Settings shows (DNS host name keeps its case; NetBIOS is all caps).</summary>
    internal static string ReadDeviceName()
    {
        try
        {
            string host = System.Net.Dns.GetHostName();
            if (!string.IsNullOrWhiteSpace(host)) return host;
        }
        catch { }
        return Environment.MachineName;
    }

    private static string ReadDeviceModel()
    {
        try
        {
            using var s = new System.Management.ManagementObjectSearcher("SELECT Manufacturer, Model FROM Win32_ComputerSystem");
            foreach (var item in s.Get())
            {
                string vendor = (item["Manufacturer"]?.ToString() ?? "").Trim();
                string model  = (item["Model"]?.ToString()        ?? "").Trim();
                return CleanModel(vendor, model);
            }
        }
        catch { }
        return "Windows PC";
    }

    /// <summary>
    /// The model line under the device name. Custom-built desktops report placeholder strings
    /// like "System Product Name"; show something human instead of those.
    /// </summary>
    internal static string CleanModel(string vendor, string model)
    {
        static bool Placeholder(string s) =>
            string.IsNullOrWhiteSpace(s) ||
            s.Contains("To Be Filled", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("System Product Name", StringComparison.OrdinalIgnoreCase) ||
            s.Contains("System manufacturer", StringComparison.OrdinalIgnoreCase) ||
            s.Equals("Default string", StringComparison.OrdinalIgnoreCase);

        if (!Placeholder(model)) return model;
        if (!Placeholder(vendor)) return vendor;
        return "Windows PC";
    }

    /// <summary>
    /// The current desktop wallpaper, decoded at thumbnail size (a 4K wallpaper would otherwise
    /// sit in memory at full size). Falls back to the copy Windows keeps for itself when the
    /// original file has moved. Null on any problem: the header then shows a plain tile.
    /// </summary>
    private static System.Windows.Media.ImageSource? LoadWallpaperThumbnail()
    {
        try
        {
            var candidates = new List<string>();
            using (var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop"))
                if (key?.GetValue("WallPaper") is string wp && !string.IsNullOrWhiteSpace(wp)) candidates.Add(wp);
            candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                        "Microsoft", "Windows", "Themes", "TranscodedWallpaper"));

            foreach (var path in candidates)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    using var stream = File.OpenRead(path);
                    var img = new System.Windows.Media.Imaging.BitmapImage();
                    img.BeginInit();
                    img.CacheOption      = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                    img.CreateOptions    = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreColorProfile;
                    img.DecodePixelWidth = 240;
                    img.StreamSource     = stream;
                    img.EndInit();
                    img.Freeze();
                    return img;
                }
                catch { /* not an image we can read; try the next one */ }
            }
        }
        catch { }
        return null;
    }

    private async Task InitAsync()
    {
        // RefreshAsync starts the first Auto-Pilot status check itself (its 30 s gate is open at
        // launch). Calling CheckAutoPilotStatusAsync here as well ran the whole check twice, side
        // by side, on every start.
        await RefreshAsync();
    }

    // ── IAutoRefreshable — called every 1 s / 5 s by MainViewModel timer ─────

    public Task RefreshAsync()
    {
        // Task Sleep ─────────────────────────────────────────────────
        TaskSleepActive = _taskSleepVm.IsEnabled;

        var throttled = _taskSleepVm.LiveProcesses
            .Where(p => p.IsThrottled)
            .Take(8)
            .Select(p => p.Name)
            .ToList();
        NappedAppCount = throttled.Count;

        TaskSleepStatus = TaskSleepActive
            ? (NappedAppCount > 0
                ? $"Active · Napping {NappedAppCount} app{(NappedAppCount == 1 ? "" : "s")}"
                : "Active · All apps behaving")
            : "Off — enable in Task Sleep tab";

        // Sync the NappedApps observable collection (add/remove only what changed)
        var toRemove = NappedApps.Except(throttled).ToList();
        var toAdd    = throttled.Except(NappedApps).ToList();
        foreach (var r in toRemove) NappedApps.Remove(r);
        foreach (var a in toAdd)    NappedApps.Add(a);

        // Game Boost ─────────────────────────────────────────────────
        GameBoostEnabled = _gameBooster.IsEnabled;
        GameBoostActive  = _gameBooster.BoostActive;
        GamesDetected    = _gameBooster.GamesInstalled;
        GameBoostStatus  = !GameBoostEnabled
            ? "Disabled"
            : GameBoostActive
                ? $"Boosting: {_gameBooster.ActiveGameName ?? "Game"}"
                : GamesDetected ? "Ready · Games detected" : "Idle · No game running";

        // Privacy ────────────────────────────────────────────────────
        // Mirrors the Cleanup & Privacy page. This used to look only at the DiagTrack and
        // dmwappushservice services, so it said "Protected" whenever those two were disabled (by
        // Auto Pilot's privacy step, say) even with No Telemetry Pro off or partly undone by a
        // Windows update. Now it reads the same full check the No Telemetry Pro switch shows.
        try
        {
            bool servicesOff = _serviceControl.AreTelemetryServicesDisabled();
            bool noTelPro    = servicesOff && _serviceControl.IsNoTelemetryProEnabled();
            DataCollectionBlocked = servicesOff;
            (DataCollectionStatus, DataCollectionDetail) = DescribeDataCollection(noTelPro, servicesOff);
        }
        catch (Exception ex) { _log.Warn("DashboardViewModel", $"Telemetry status check failed: {ex.Message}"); DataCollectionStatus = "Unknown"; }

        // System Health — coarse aggregate the user can read at a glance.
        bool healthy = IsAdministrator && DataCollectionBlocked && IsAutoPilotApplied;
        SystemHealthOptimal = healthy;
        SystemHealthStatus  = healthy ? "All systems optimal" : "Some items need attention";

        // RAM ────────────────────────────────────────────────────────
        try
        {
            var (total, avail) = _memoryService.GetRamStats();
            long used   = total - avail;
            RamUsageText = $"{used / 1024.0:F1} / {total / 1024.0:F1} GB";
        }
        catch (Exception ex) { _log.Warn("DashboardViewModel", $"RAM stats failed: {ex.Message}"); RamUsageText = "—"; }

        // Idle filler used to be "Systema is running · HH:mm", which was just the clock. Home now
        // shows real live status, so the line stays empty until there's an actual message. It
        // used to be blanked here every second, so a message was gone before it could be read;
        // now it's cleared only once the status-line rules say it has been up long enough.
        ShowRefreshStatus(string.Empty);

        RefreshHomeStatus();

        // Re-check Auto Pilot every 30 s while Home is on screen, so the checklist reflects changes
        // made on other pages. The 5-minute keeper covers every other moment. Both run on the UI
        // thread and CheckAndHealAsync lets only one in at a time.
        if (!IsAutoPilotRunning && (DateTime.Now - _lastAutoPilotCheck).TotalSeconds >= 30)
        {
            _lastAutoPilotCheck = DateTime.Now;
            _ = CheckAndHealAsync(withExtras: true);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// One Auto Pilot check: refreshes the checklist and, in Auto Pilot Mode, puts back only what
    /// drifted. Never two at once and never during a full pass. UI thread (the heals touch view
    /// models); the checks themselves run on workers inside CheckAutoPilotStatusAsync.
    /// </summary>
    private async Task CheckAndHealAsync(bool withExtras)
    {
        if (IsAutoPilotRunning) return;
        if (Interlocked.CompareExchange(ref _autoPilotCheckInFlight, 1, 0) != 0) return;
        try
        {
            var items = (await CheckAutoPilotStatusAsync(withExtras))?.Items;
            if (items == null || !_settings.AutoPilotModeEnabled || IsAutoPilotRunning) return;
            if (await HealDriftedItemsAsync(items))
                await CheckAutoPilotStatusAsync(withExtras: false);   // show what stuck
        }
        catch (Exception ex) { _log.Warn("DashboardViewModel", $"Auto Pilot check failed: {ex.Message}"); }
        finally { Interlocked.Exchange(ref _autoPilotCheckInFlight, 0); }
    }

    /// <summary>How long to wait before putting an item back again when the last try didn't stick.</summary>
    internal static TimeSpan HealRetryDelay(int attempts) => attempts switch
    {
        <= 0 => TimeSpan.Zero,
        1    => TimeSpan.FromMinutes(30),
        2    => TimeSpan.FromHours(2),
        _    => TimeSpan.FromHours(8),
    };

    /// <summary>
    /// Which drifted items to put back now. An item seen drifted for the first time is due at once;
    /// one that is still drifted after being put back waits out <see cref="HealRetryDelay"/>, so
    /// something that can never read done (a service Windows protects, a full drive) is retried a
    /// few times a day instead of every check. An item that reads done again is forgotten.
    /// Updates <paramref name="state"/> for the items it returns.
    /// </summary>
    internal static List<string> DueForHeal(IEnumerable<(string Label, bool IsDone)> items,
        IDictionary<string, (int Attempts, DateTime LastTry)> state, DateTime now)
    {
        var due = new List<string>();
        foreach (var (label, done) in items)
        {
            if (done) { state.Remove(label); continue; }
            state.TryGetValue(label, out var st);
            if (st.Attempts > 0 && now - st.LastTry < HealRetryDelay(st.Attempts)) continue;
            due.Add(label);
            state[label] = (st.Attempts + 1, now);
        }
        return due;
    }

    /// <summary>Puts back the drifted items that are due, each with its own apply. True if any ran.</summary>
    private async Task<bool> HealDriftedItemsAsync(IReadOnlyList<AutoPilotItem> items)
    {
        var due = DueForHeal(items.Select(i => (i.Label, i.IsDone)), _healState, DateTime.UtcNow);
        bool ran = false;
        foreach (string label in due)
        {
            if (!_recMeta.TryGetValue(label, out var meta))
            {
                _log.Warn("DashboardViewModel", $"Auto Pilot: no apply action for '{label}', so it can't be put back");
                continue;
            }
            int attempt = _healState[label].Attempts;
            if (attempt == 1)
                _log.Info("DashboardViewModel", $"Auto Pilot: '{label}' changed — putting it back");
            else
                _log.Warn("DashboardViewModel",
                    $"Auto Pilot: '{label}' didn't stay put (try {attempt}); trying again in {HealRetryDelay(attempt).TotalHours:0.#} h if it still hasn't");
            try { await meta.Apply(); ran = true; }
            catch (Exception ex) { _log.Warn("DashboardViewModel", $"Auto Pilot: putting '{label}' back failed: {ex.Message}"); }
        }
        return ran;
    }

    // ── Auto-Pilot status check ───────────────────────────────────────────────

    /// <summary>The profile loaded at startup, or a fresh detection if a check runs before it
    /// lands. Worker threads only: detection queries WMI.</summary>
    private static PcProfile CurrentPc() => Recommend.Instance.Profile ?? PcProfile.Detect();

    /// <summary>SMBv1's state for Core/SmbV1Rules.cs: a file check and a registry read.</summary>
    private SmbV1Facts SmbV1Now() => new(
        Installed:              _optFeatures.IsSMBv1Present(),
        RemovalWaitsForRestart: _optFeatures.IsSMBv1RemovalPendingRestart());

    /// <summary>One Auto Pilot check: the checklist items, and the suggestion-only extras when
    /// they were read (null when they weren't).</summary>
    private sealed record AutoPilotCheck(List<AutoPilotItem> Items, List<AutoPilotItem>? Extras);

    /// <summary>
    /// Checks every Auto Pilot item and refreshes the checklist. Returns what it found (null if the
    /// check failed); healing is the caller's job (CheckAndHealAsync). <paramref name="withExtras"/>
    /// also reads the recommendation-only suggestions, which only Home's feed needs; the background
    /// keeper skips them (they include a slow Dell BIOS query) and the feed keeps its last copy.
    /// </summary>
    private async Task<AutoPilotCheck?> CheckAutoPilotStatusAsync(bool withExtras)
    {
        try
        {
            var items   = new List<AutoPilotItem>();
            int pending = 0;
            PcProfile pc = null!;

            // Run all checks on a background thread (some hit the registry / powercfg)
            await RunOnLargeStackAsync(() =>
            {
                // Which checks apply depends on the PC (laptop or desktop, which GPUs). Same rules
                // the Recommended pills on each page use, so the two never disagree.
                pc = CurrentPc();

                // 1. Page file (Core/PagefileRules.cs). One on another drive is left where it was put,
                //    and so is one that wouldn't fit; the same rules decide the pass and the suggestion.
                var pageFile = PagefileRules.Decide(_memoryService.GetPagefileFacts());
                if (!pageFile.IsDone) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Page file",
                    IsDone = pageFile.IsDone,
                    Detail = pageFile.Detail,
                });

                // 2. Privacy & background services — merged check: telemetry services
                //    must be disabled AND every Recommended optional service for this PC
                //    (skips Xbox if games are installed, skips BITS, etc.).
                bool gamesInstalled = _gameBooster.GamesInstalled;
                bool telOk        = _serviceControl.AreTelemetryServicesDisabled();
                var  remaining    = _serviceControl.GetRemainingRecommendedServices(gamesInstalled);
                bool recOk        = remaining.Count == 0;
                bool privacyOk    = telOk && recOk;
                if (!privacyOk) pending++;

                // Build a useful detail line that names the offending services rather
                // than the old generic "Some recommended services are still running."
                // The list comes from the SAME helper the toggle uses, so the two
                // views can no longer disagree about whether the cleanup is complete.
                string detail;
                if (privacyOk)
                    detail = "Telemetry blocked, background services start only when needed";
                else if (!telOk && !recOk)
                    detail = $"Telemetry active, and {remaining.Count} service(s) not yet set to start only when needed: {Truncate(remaining)}";
                else if (!telOk)
                    detail = "Telemetry services are active";
                else
                    detail = $"Not yet set to start only when needed: {Truncate(remaining)}";

                items.Add(new AutoPilotItem
                {
                    Label  = "Privacy & background services",
                    IsDone = privacyOk,
                    Detail = detail,
                });

                // 2b. No Telemetry Pro — the maximal telemetry kill: the registry policy layer
                //     (tells Windows not to collect at all) on top of the telemetry services,
                //     error reporting, and scheduled data-collection tasks. Broader than the
                //     service cleanup above, so it stays a distinct item.
                bool noTelProOk = _serviceControl.IsNoTelemetryProEnabled();
                if (!noTelProOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "No Telemetry Pro",
                    IsDone = noTelProOk,
                    Detail = noTelProOk
                        ? "All Windows telemetry off (policies, services, error reporting, tasks)"
                        : "Windows telemetry policies are still active",
                });

                // 3. Power plan — Performance Mode (High Performance) is a DESKTOP-only item.
                //    Laptops get NO power item in Auto Pilot at all: forcing High Performance drains
                //    the battery, and battery optimization is a manual choice on the Performance tab.
                string plan  = _powerPlan.GetActivePlan();
                ActivePlan = plan;

                if (RecommendationRules.WantsHighPerformancePlan(pc))
                {
                    // Desktop: High Performance is the target plan. Judged by GUID, not the plan's
                    // name: on non-English Windows an Ultimate copy's name never contains "Ultimate",
                    // so this item never read done and Auto Pilot re-ran every 30 s, each time
                    // making another copy (older versions).
                    bool isHighPerf = _powerPlan.IsHighPerformanceActive();
                    if (!isHighPerf) pending++;
                    items.Add(new AutoPilotItem
                    {
                        Label  = "Power plan",
                        IsDone = isHighPerf,
                        Detail = isHighPerf ? "High Performance" : $"Currently: {plan}",
                    });
                }

                // 5. Game Boost
                bool gbOk = _settings.GameBoosterEnabled;
                if (!gbOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Game Boost",
                    IsDone = gbOk,
                    Detail = gbOk ? "Enabled" : "Disabled",
                });

                // 6. DNS — Cloudflare. Judged on the SAME real adapters, with the SAME rules, as the
                //    apply: a VPN or virtual adapter never counts, and DNS the user set themselves,
                //    a network that needs its own DNS, or a work-domain PC counts as done (Systema
                //    rightly leaves those alone), so none of them can keep the item pending forever.
                var cf       = DnsService.Profiles.First(p => p.Primary == "1.1.1.1");
                var dnsCheck = _dnsService.CheckForAutoPilot(cf);
                bool dnsOk   = dnsCheck.IsDone;
                if (!dnsOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "DNS",
                    IsDone = dnsOk,
                    Detail = dnsCheck.Detail,
                });

                // 7. Preview updates
                bool prevOk = _wuTweaks.IsPreviewUpdatesBlocked();
                if (!prevOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Preview updates",
                    IsDone = prevOk,
                    // Blocking needs a restore point first (Core/PreviewBlockRules.cs): when Windows
                    // couldn't make one, say so rather than "allowed".
                    Detail = prevOk ? "Blocked" : WindowsUpdateTweaksService.WhyNotBlocked ?? "Preview updates allowed",
                });

                // 8. CPU core efficiency
                bool coreOk = _corePark.IsCoreParkingEnforced();
                if (!coreOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "CPU core efficiency",
                    IsDone = coreOk,
                    Detail = coreOk ? "Active" : "Not enforced",
                });

                // 9. Launch on startup
                bool startOk = _settings.StartWithWindows;
                if (!startOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Launch on startup",
                    IsDone = startOk,
                    Detail = startOk ? "Enabled" : "Disabled",
                });

                // 10. SMBv1 (Core/SmbV1Rules.cs). Auto Pilot never removes it: Windows already does
                //     that when nothing uses it, so one that's still here is probably needed by
                //     something on the network. Every answer counts as done; while it's installed,
                //     Home suggests removing it instead ("Remove SMBv1" below).
                var smb1 = SmbV1Rules.Decide(SmbV1Now());
                items.Add(new AutoPilotItem
                {
                    Label  = "SMBv1",
                    IsDone = true,
                    Detail = smb1.Detail,
                });

                // 11. NTFS last-access timestamps disabled
                bool ntfsOk = _stability.IsNtfsLastAccessDisabled();
                if (!ntfsOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "NTFS last-access timestamps",
                    IsDone = ntfsOk,
                    Detail = ntfsOk ? "Disabled — reduces unnecessary disk writes" : "Enabled (default) — click Optimize to disable",
                });

                // 12. Foreground priority boost
                bool fgBoostOk = _stability.IsForegroundBoostEnabled();
                if (!fgBoostOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Foreground priority boost",
                    IsDone = fgBoostOk,
                    Detail = fgBoostOk ? "Active window gets boosted CPU priority" : "Off (default) — click Optimize to enable",
                });

                // 13. Launch Boost (newly launched apps get a temporary priority boost)
                bool launchBoostOk = _taskSleepVm.IsEnabled && _taskSleepVm.LaunchBoostEnabled;
                if (!launchBoostOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Launch Boost",
                    IsDone = launchBoostOk,
                    Detail = launchBoostOk ? "Apps get a priority boost when they launch" : "Off (default) — click Optimize to enable",
                });

                // 14. Disable MPO — steadier frame timing on systems with poor MPO
                //     driver integration (fixes flicker / stutter). Restart to apply.
                //     Skipped entirely on NVIDIA, where it breaks VSync (see IsMpoAutoDisableUnsafe).
                //     There it becomes the opposite item: MPO must be ON.
                bool mpoUnsafe = !RecommendationRules.WantsMpoDisabled(pc);
                bool mpoOk     = mpoUnsafe ? !_graphics.IsMpoDisabled() : _graphics.IsMpoDisabled();
                if (!mpoOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = mpoUnsafe ? "Keep Multi-Plane Overlay on" : "Disable MPO",
                    IsDone = mpoOk,
                    Detail = mpoUnsafe
                        ? (mpoOk
                            ? "On — NVIDIA needs it for VSync and Independent Flip"
                            : "Off — this breaks VSync on NVIDIA. Click Optimize to turn it back on (restart to apply)")
                        : (mpoOk
                            ? "Multi-Plane Overlay disabled — steadier frame timing"
                            : "Enabled (default) — click Optimize to disable (restart to apply)"),
                });

                // 15. Extend GPU recovery timeout (TdrDelay) — fewer "driver stopped
                //     responding" black-screen GPU resets.
                bool tdrOk = _graphics.IsTdrDelayExtended();
                if (!tdrOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Extend GPU recovery timeout",
                    IsDone = tdrOk,
                    Detail = tdrOk
                        ? "Extended to 10s — fewer black-screen GPU resets"
                        : "Default (~2s) — click Optimize to extend (restart to apply)",
                });

                // 16. Maximum system responsiveness (MMCSS SystemResponsiveness = 10, the fastest
                //     Windows honours: below 10 it uses 20) — hands the CPU quanta Windows reserves
                //     for background work to multimedia/foreground apps for steadier frame pacing.
                //     Restart to apply.
                bool maxRespOk = _stability.IsMaxResponsivenessEnabled();
                if (!maxRespOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Maximum system responsiveness",
                    IsDone = maxRespOk,
                    Detail = maxRespOk
                        ? "SystemResponsiveness 10, the fastest Windows allows"
                        : "Not set yet (Windows' default is 20). Takes effect after a restart",
                });

                // 17. Stable timer resolution — forces a global 0.5 ms timer, DESKTOPS ONLY. On a
                //     laptop a forced high-resolution timer keeps the CPU out of deep idle states,
                //     hurting battery and thermals, so it's not offered (checklist or feed) there.
                if (RecommendationRules.WantsTimerResolution(pc))
                {
                    bool timerOk = _graphics.IsTimerResolutionForced();
                    if (!timerOk) pending++;
                    items.Add(new AutoPilotItem
                    {
                        Label  = "Stable timer resolution",
                        IsDone = timerOk,
                        Detail = timerOk
                            ? "Forced 0.5 ms system timer for steadier frame pacing"
                            : "Not forced — click Optimize to enable (restart to apply)",
                    });
                }

                // 18. Priority graphics scheduling — raise the MMCSS graphics/DWM tasks to high.
                bool gfxSchedOk = _graphics.IsGraphicsSchedulingBoosted();
                if (!gfxSchedOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Priority graphics scheduling",
                    IsDone = gfxSchedOk,
                    Detail = gfxSchedOk
                        ? "Graphics and desktop compositor run at high MMCSS priority"
                        : "Default priority — click Optimize to raise (restart to apply)",
                });

                // 19. Priority audio scheduling — raise the MMCSS Audio task to high.
                bool audioSchedOk = _audio.IsAudioSchedulingBoosted();
                if (!audioSchedOk) pending++;
                items.Add(new AutoPilotItem
                {
                    Label  = "Priority audio scheduling",
                    IsDone = audioSchedOk,
                    Detail = audioSchedOk
                        ? "Audio task runs at high MMCSS priority"
                        : "Default priority — click Optimize to raise (restart to apply)",
                });
            });

            // Recommendation-only checks. These never touch `pending`; they're feed suggestions,
            // not Auto-Pilot checklist items.
            //
            // They MUST run on a worker thread too. The comment that used to sit here claimed the
            // code after the await above already ran on the thread pool, but an await without
            // ConfigureAwait(false) resumes on the UI thread. So the Dell BIOS thermal query (WMI,
            // ~2.4 s), the NVIDIA/Intel reads and the rest ran on the UI thread: the window sat
            // frozen for 5.5 s after launch (two overlapping checks), and Home hitched every 30 s.
            var extras = new List<AutoPilotItem>();
            if (withExtras) await RunOnLargeStackAsync(() =>
            {
            extras.AddRange(new List<AutoPilotItem>
            {
                new() { Label = "Disable Suggestions & nags",  IsDone = _win11.IsConsumerContentDisabled() },
                new() { Label = "Disable web search in Start", IsDone = _win11.IsWebSearchDisabled() },
                new() { Label = "Turn off Game Bar capture",  IsDone = _graphics.IsGameDvrDisabled() },
                // Removing SMBv1 is the user's call (Core/SmbV1Rules.cs), so it's a suggestion only,
                // shown while it's installed and not already removed this boot.
                new() { Label = "Remove SMBv1",                IsDone = !SmbV1Rules.Decide(SmbV1Now()).SuggestRemoving },
                // DLSS Frame Generation needs GPU scheduling, so on a card that has it Home asks
                // only about windowed optimizations (RecommendationRules.WantsHagsOn).
                RecommendationRules.WantsHagsOn(pc)
                    ? new AutoPilotItem { Label = "Windowed game optimizations",
                                          IsDone = !_graphics.IsWindowedOptimizationsEnabled() }
                    : new AutoPilotItem { Label = "GPU scheduling & windowed optimizations",
                                          IsDone = !_graphics.IsHagsEnabled() && !_graphics.IsWindowedOptimizationsEnabled() },
            });

            // What Systema knows about the NVIDIA driver. Asking the driver wakes a laptop's NVIDIA
            // GPU, and this check runs every 30 s while Home is open, so it only reads the driver when
            // Core/NvidiaDriverRules.cs (read rules) says something changed. Only on NVIDIA PCs.
            NvidiaKnown? nv = RecommendationRules.WantsFpsCap(pc) || RecommendationRules.WantsNvidiaMaxPerformanceMode(pc)
                ? NvidiaDriverState.Get()
                : null;

            // NVIDIA LAPTOPS ONLY: cap FPS to the monitor's refresh rate. On a laptop, every frame
            // rendered above the panel's refresh rate is thrown away before it's ever shown — pure
            // wasted GPU work that costs heat, fan noise, and battery. Desktops don't get this in
            // the feed (they're plugged in), and it's Recommended-only, never in the Apply-all pass.
            if (RecommendationRules.WantsFpsCap(pc) && nv is { Available: true })
            {
                int target = NvapiService.GetRefreshRateFpsTarget();   // refresh Hz snapped to a clean cap
                if (target > 0)
                {
                    // Already "done" once any effective cap at or below the refresh rate is in place —
                    // the wasted above-refresh frames are gone, so there's nothing left to recommend.
                    int cap = nv.FpsCap;
                    extras.Add(new() { Label = "Cap FPS to monitor refresh", IsDone = cap > 0 && cap <= target });
                }
            }

            // NVIDIA DESKTOPS ONLY: turn OFF GPU power management (PowerMizer) so the dGPU holds full
            // clocks ("prefer maximum performance"). Desktops have the power and cooling headroom to
            // make that a free win; on a laptop it causes thermal throttling (which is why laptops keep
            // it On), so this is Recommended-only and desktop-only, never in the Apply-all pass.
            if (RecommendationRules.WantsNvidiaFullClocks(pc))
            {
                var nvAdapters = _nvidiaGpu.DetectNvidiaAdapters();
                if (nvAdapters.Count > 0)
                    extras.Add(new() { Label = "GPU max performance",
                                       IsDone = _nvidiaGpu.IsMaxPerformance(nvAdapters[0].FullPath) });
            }

            // NVIDIA DESKTOPS ONLY: set the driver's Power management mode to Prefer maximum
            // performance. This is the NVIDIA app's own setting (DRS PREFERRED_PSTATE), applied
            // live with no restart, and it is SEPARATE from the PowerMizer registry item above.
            // Desktops have the cooling and the mains power to hold full clocks; on a laptop the
            // same change mostly makes heat and drains the battery, so it stays desktop-only.
            // Recommended-only, deliberately NOT in the Apply-all pass — holding full clocks
            // around the clock is a trade the user should opt into, not something Auto-Pilot does
            // to them.
            if (RecommendationRules.WantsNvidiaMaxPerformanceMode(pc) && nv is { Available: true })
            {
                extras.Add(new() { Label = "NVIDIA power mode: maximum performance",
                                   IsDone = nv.PowerMode == NvapiService.PStateMaxPerf });
            }

            // INTEL iGPU, DESKTOPS ONLY: recommend the Max Performance Power Policy so the
            // integrated graphics hold full clocks instead of the driver's power-saving default.
            //
            // Not offered on laptops. Holding full clocks means more heat and more battery drain,
            // and on a thin chassis the extra heat can cost more performance than the higher
            // clocks gain once the package starts throttling. A desktop has the cooling and the
            // wall power to spend, so the trade only makes sense there.
            //
            // Writes ONLY the single documented PowerPolicy flag (=2), which Reset removes, and
            // never any of the PSR2/DPST/DRRS/MSI values. Recommended-only, never in Apply-all.
            var intelAdapters = _intelGpu.DetectIntelAdapters();
            if (RecommendationRules.WantsIntelMaxPerformance(pc) && intelAdapters.Count > 0)
            {
                string ip = intelAdapters[0].FullPath;
                var pp = _intelGpu.ResolveFeature(ip, new[] { IntelGpuService.PowerPolicy });
                extras.Add(new() { Label = "Intel GPU max performance", IsDone = pp.Value == 2 });

                // INTEL iGPU DESKTOPS ONLY: turn off the power-saving features (RC6 render standby,
                // and where the panel has them DPST + Dynamic Refresh Switching) so the iGPU stays
                // fully awake. Fires the SAME setters the Intel tab's switches use (per the user's
                // explicit choice), and every value they write is in ManagedValueNames, so the tab's
                // Reset fully heals it. Desktop-only: DPST/DRRS are laptop panel features, and a
                // desktop has no battery to preserve.
                if (RecommendationRules.WantsIntelMaxPerformance(pc))
                {
                    bool rc6Off  = _intelGpu.ResolveFeature(ip, new[] { IntelGpuService.RC6 }).Value == 0;
                    bool dpstOff = _intelGpu.ResolveFeature(ip, new[] { IntelGpuService.DpstEnable }).Value == 0;
                    bool drrsOff = _intelGpu.ResolveFeature(ip, new[] { IntelGpuService.DrrsEnabled }).Value == 0;
                    extras.Add(new() { Label = "Intel GPU power saving off", IsDone = rc6Off && dpstOff && drrsOff });
                }
            }

            // DELL LAPTOPS with a BIOS thermal profile ONLY: recommend the "Ultra Performance"
            // thermal mode for the plugged-in (AC) profile. Only surfaces when the Dell BIOS
            // actually exposes the thermal attribute (DetectSupport == Supported) and lists an
            // UltraPerformance mode. Battery profile is left untouched. Recommended-only.
            if (_powerPlan.HasBattery() && _thermal.DetectSupport() == ThermalSupport.Supported)
            {
                bool hasUltra = _thermal.AvailableModes.Any(m => string.Equals(m, "UltraPerformance", StringComparison.OrdinalIgnoreCase));
                if (hasUltra)
                {
                    bool acIsUltra = string.Equals(_settings.ThermalModeAc, "UltraPerformance", StringComparison.OrdinalIgnoreCase);
                    extras.Add(new() { Label = "Dell Ultra Performance on AC", IsDone = acIsUltra });
                }
            }
            });   // end of the worker-thread recommendation checks

            // ObservableCollection mutations and UI-property writes must be marshalled
            // back to the UI thread — otherwise WPF raises InvalidOperationException.
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                AutoPilotPendingCount = pending;
                IsAutoPilotApplied    = pending == 0;
                AutoPilotButtonText   = pending == 0
                    ? "All settings applied"
                    : $"Apply settings once  ({pending} item{(pending == 1 ? "" : "s")})";

                AutoPilotChecklist.Clear();
                foreach (var item in items)
                    AutoPilotChecklist.Add(item);

                // A check without extras keeps the feed's last copy rather than emptying it.
                if (withExtras)
                {
                    _extraRecs.Clear();
                    _extraRecs.AddRange(extras);
                }

                RebuildRecommendationsFromChecklist();
                RunAutoPilotCommand.NotifyCanExecuteChanged();

                // (Auto Pilot Mode's re-apply moved to CheckAndHealAsync: per item, with back-off,
                // instead of a full pass every time anything drifted.)
            });
            return new AutoPilotCheck(items, withExtras ? extras : null);
        }
        catch (Exception ex)
        {
            _log.Warn("DashboardViewModel", $"CheckAutoPilotStatus: {ex.Message}");
            return null;
        }
    }

    // ── Auto-Pilot Mode toggle ────────────────────────────────────────────────

    /// <summary>
    /// Fires when the user toggles Auto-Pilot Mode on or off.
    /// ON  → persists, broadcasts to all ViewModels, immediately runs a full AutoPilot
    ///        pass so settings are applied right away.
    /// OFF → persists and broadcasts; no further action (settings stay as-is, just unlocked).
    /// </summary>
    partial void OnAutoPilotModeEnabledChanged(bool value)
    {
        _settings.AutoPilotModeEnabled = value;
        // The SettingsService.AutoPilotModeEnabled setter fires AutoPilotModeChanged automatically,
        // which propagates IsAutoPilotActive to VisualVm / ToolsVm / GameBoosterVm / SettingsVm.
        _log.Info("DashboardViewModel",
            value ? "Auto-Pilot Mode ON — applying settings and locking controls"
                  : "Auto-Pilot Mode OFF — controls unlocked");

        RebuildRecommendationsFromChecklist();   // mode on hides Auto Pilot's own items; off resurfaces them
        RefreshHomeStatus();                     // header answers the click now, not next tick
        _healState.Clear();                      // a fresh start for the keeper's back-off

        if (value)
            _ = RunAutoPilotAsync();
    }

    // ── Auto-Pilot run ────────────────────────────────────────────────────────

    [RelayCommand(CanExecute = nameof(CanRunAutoPilot))]
    private async Task RunAutoPilotAsync()
    {
        // Guard against concurrent invocations (relay command CanExecute + direct calls).
        if (IsAutoPilotRunning) return;
        IsAutoPilotRunning  = true;
        AutoPilotButtonText = "Optimizing…";
        RunAutoPilotCommand.NotifyCanExecuteChanged();

        try
        {
            _log.Info("DashboardViewModel", "Auto-Pilot started");
            var pc = await Task.Run(CurrentPc);

            // 1. Page file: only what Core/PagefileRules.cs says. It used to be rewritten on every run
            //    (a 32 GB page file the user chose became 16 GB), and then a page file on another
            //    drive was replaced with one on C:, which could fill a small C:.
            var pageFile = await Task.Run(() => PagefileRules.Decide(_memoryService.GetPagefileFacts()));
            if (pageFile.Action == PagefileAction.Apply)
            {
                var r = await _memoryService.ConfigurePagefileAsync(pageFile.SizeMb, pageFile.SizeMb);
                _log.Info("DashboardViewModel", $"Page file: {pageFile.Detail}: {r.Message}");
            }
            else
            {
                _log.Info("DashboardViewModel", $"Page file left as it is ({pageFile.Rule}): {pageFile.Detail}");
            }

            // 2. Privacy cleanup — telemetry services + tasks AND every "Recommended"
            //    background service in one pass. Replaces the old telemetry-only step.
            //    Auto-Pilot Mode (toggle ON) re-applies this whenever drift is detected;
            //    a one-shot "Apply settings" click runs it once and stops.
            var gamesInstalled = _gameBooster.GamesInstalled;
            await _serviceControl.DisablePrivacyAndRecommendedAsync(gamesInstalled);
            _log.Info("DashboardViewModel", "Privacy cleanup applied (telemetry + recommended services)");

            // 2b. No Telemetry Pro — the registry policy layer + error reporting + scheduled
            //     tasks, on top of the telemetry services the privacy cleanup already handles.
            await _serviceControl.SetNoTelemetryProAsync(true);
            _log.Info("DashboardViewModel", "No Telemetry Pro applied (telemetry policies + tasks + error reporting)");

            // 3. High Performance power plan — DESKTOPS ONLY. On a laptop, forcing High
            //    Performance drains the battery; the Balanced-on-battery step below manages
            //    laptop power instead. Persisting PerformanceModeEnabled lets VisualViewModel
            //    re-apply HP at every subsequent startup (desktop only).
            if (RecommendationRules.WantsHighPerformancePlan(pc))
            {
                await _powerPlan.SetHighPerformanceAsync();
                _settings.PerformanceModeEnabled = true;
                _log.Info("DashboardViewModel", "Power plan → High Performance (desktop)");
            }

            // 4. (Battery optimization was removed from Auto-Pilot. It's a laptop-specific power
            //     choice the user makes manually on the Performance tab, not something Auto-Pilot
            //     forces — so laptops get no power step here at all.)

            // 5. Game Boost master switch on
            _settings.GameBoosterEnabled = true;
            _gameBooster.SetEnabled(true);
            _log.Info("DashboardViewModel", "Game Boost enabled");

            // 6. Cloudflare DNS
            var cloudflare = DnsService.Profiles.FirstOrDefault(p => p.Primary == "1.1.1.1");
            if (cloudflare != null)
            {
                var dnsResult = await _dnsService.ApplyProfileAsync(cloudflare, fromAutoPilot: true);
                _log.Info("DashboardViewModel", $"DNS → Cloudflare: {dnsResult.Message}");
            }

            // 7. Block Windows preview updates
            await _wuTweaks.BlockPreviewUpdatesAsync();
            _log.Info("DashboardViewModel", "Preview updates blocked");

            // 8. CPU core efficiency (forced core parking)
            await _corePark.EnableForcedCoreParking();
            _log.Info("DashboardViewModel", "CPU core efficiency enabled");

            // 9. Launch on startup
            _settings.StartWithWindows = true;
            _log.Info("DashboardViewModel", "Start with Windows enabled");

            // 10. SMBv1 is left as it is (Core/SmbV1Rules.cs): Windows removes it by itself when
            //     nothing uses it, so one that's still here is probably needed by an old NAS drive or
            //     a printer. Removing it is a Home suggestion instead, never part of this pass.
            _log.Info("DashboardViewModel", $"SMBv1 left as it is: {SmbV1Rules.Decide(SmbV1Now()).Rule}");

            // 11. Disable NTFS last-access timestamps
            if (!_stability.IsNtfsLastAccessDisabled())
            {
                await _stability.DisableNtfsLastAccessAsync();
                _log.Info("DashboardViewModel", "NTFS last-access timestamps disabled");
            }

            // 12. Foreground priority boost — keeps the active app responsive under load.
            if (!_stability.IsForegroundBoostEnabled())
            {
                await _stability.EnableForegroundBoostAsync();
                _settings.ForegroundBoostEnabled = true;
                _log.Info("DashboardViewModel", "Foreground priority boost enabled");
            }

            // 13. Launch Boost — newly launched apps get a temporary priority boost
            // so they open faster. Requires Task Sleep to be enabled.
            if (!_taskSleepVm.IsEnabled || !_taskSleepVm.LaunchBoostEnabled)
            {
                _taskSleepVm.EnableLaunchBoost();
                _log.Info("DashboardViewModel", "Launch Boost enabled");
            }

            // 14. Disable MPO — steadier frame timing where the GPU driver integrates
            // Multi-Plane Overlay poorly. Takes effect on the next restart.
            //
            // NOT ON NVIDIA. NVIDIA's VSync and Independent Flip are built on MPO; turning it off
            // there causes tearing that no in-game VSync toggle can fix. Auto-Pilot used to apply
            // this on every machine, which is exactly how it broke VSync. Auto-Pilot owns this
            // value, so on NVIDIA it now restores MPO rather than merely skipping it — otherwise
            // the machines it already broke would stay broken.
            if (!RecommendationRules.WantsMpoDisabled(pc))
            {
                if (_graphics.IsMpoDisabled())
                {
                    _graphics.SetMpoDisabled(false);
                    _settings.GraphicsMpoDisabled = false;
                    _log.Info("DashboardViewModel",
                        "MPO restored (Auto-Pilot) — NVIDIA GPU present, disabling it breaks VSync and Independent Flip");
                }
            }
            else if (!_graphics.IsMpoDisabled())
            {
                _graphics.SetMpoDisabled(true);
                _log.Info("DashboardViewModel", "MPO disabled (Auto-Pilot)");
            }

            // 15. Extend GPU recovery timeout — gives the GPU 10s to recover from a
            // brief stall instead of a hard reset, cutting black-screen flashes.
            if (!_graphics.IsTdrDelayExtended())
            {
                _graphics.SetTdrDelayExtended(true);
                _log.Info("DashboardViewModel", "GPU recovery timeout extended (Auto-Pilot)");
            }

            // 16. Maximum system responsiveness — set MMCSS SystemResponsiveness to 10 (the
            // fastest Windows honours). Persist the opt-in so GameBooster's VSync self-heal keeps
            // it instead of reverting it to 20. Takes effect on the next restart.
            if (!_stability.IsMaxResponsivenessEnabled())
            {
                await _stability.EnableMaxResponsivenessAsync();
                _settings.MaxResponsivenessEnabled = true;
                _log.Info("DashboardViewModel", "Maximum system responsiveness enabled (Auto-Pilot)");
            }

            // 17. Stable timer resolution — DESKTOPS ONLY (a forced high-res timer keeps a laptop CPU
            //     out of deep idle, hurting battery/thermals). Restart to take effect.
            if (RecommendationRules.WantsTimerResolution(pc) && !_graphics.IsTimerResolutionForced())
            {
                _graphics.SetTimerResolution(true);
                _log.Info("DashboardViewModel", "Stable timer resolution enabled (Auto-Pilot, desktop)");
            }

            // 18. Priority graphics scheduling — MMCSS graphics/DWM tasks to high. Restart to apply.
            if (!_graphics.IsGraphicsSchedulingBoosted())
            {
                _graphics.SetGraphicsSchedulingBoosted(true);
                _log.Info("DashboardViewModel", "Priority graphics scheduling enabled (Auto-Pilot)");
            }

            // 19. Priority audio scheduling — MMCSS Audio task to high. Restart to apply.
            if (!_audio.IsAudioSchedulingBoosted())
            {
                _audio.SetAudioSchedulingBoosted(true);
                _log.Info("DashboardViewModel", "Priority audio scheduling enabled (Auto-Pilot)");
            }

            _log.Info("DashboardViewModel", "Auto-Pilot completed successfully");
            StatusMessage = "Auto-Pilot complete. Your PC is fully optimized.";
        }
        catch (Exception ex)
        {
            _log.Error("DashboardViewModel", "Auto-Pilot failed", ex);
            ShowStatus($"Auto Pilot applied only part of it. A step failed: {ex.Message}", StatusKind.Problem);
        }
        finally
        {
            IsAutoPilotRunning = false;
            // Re-check all settings so the checklist and button state update
            await CheckAutoPilotStatusAsync(withExtras: true);
            // Notify ViewModels that depend on post-run state (e.g. ServicesViewModel
            // refreshing the merged Privacy & Background Services toggle reflection).
            SettingsService.RaiseOptimizationsApplied();
        }
    }

    /// <summary>
    /// Renders the "still running" list for the Privacy & background services
    /// checklist detail. Shows up to 3 names so the line stays scannable; anything
    /// beyond gets a "+N more" suffix.
    /// </summary>
    private static string Truncate(List<string> names)
    {
        if (names.Count <= 3) return string.Join(", ", names);
        return $"{string.Join(", ", names.Take(3))} +{names.Count - 3} more";
    }

    // "Apply settings once" is always available — never gated on IsAutoPilotApplied.
    private bool CanRunAutoPilot() => !IsAutoPilotRunning;

    // The only gate property is IsAutoPilotRunning — notify when it changes.
    partial void OnIsAutoPilotRunningChanged(bool value) =>
        RunAutoPilotCommand.NotifyCanExecuteChanged();

    // ── Recommended feed (two-zone Auto Pilot) ────────────────────────────────

    /// <summary>The "why" + per-item apply action for each optimization, keyed by the SAME
    /// Label the checklist uses. Each Apply mirrors the matching step in RunAutoPilotAsync, so
    /// applying one recommendation does exactly what the full pass would do for that item.</summary>
    private Dictionary<string, (string Title, string Why, Func<Task> Apply)> BuildRecMeta() => new()
    {
        ["Page file"] = ("Set an optimized page file",
            "A fixed page file sized to your RAM stops Windows resizing it on the fly, which avoids stutters when memory fills up.",
            async () => { var d = await Task.Run(() => PagefileRules.Decide(_memoryService.GetPagefileFacts()));
                          if (d.Action == PagefileAction.Apply) await _memoryService.ConfigurePagefileAsync(d.SizeMb, d.SizeMb); }),
        ["Privacy & background services"] = ("Turn off data collection and bloat services",
            "Turns off telemetry and sets background services you rarely use to start only when something needs them. Scanning, Mobile Hotspot, casting and the touch keyboard still work when you use them.",
            async () => await _serviceControl.DisablePrivacyAndRecommendedAsync(_gameBooster.GamesInstalled)),
        ["No Telemetry Pro"] = ("Turn off all Windows telemetry",
            "Goes beyond the service cleanup and switches off Windows' telemetry policies, error reporting, and scheduled data-collection tasks, so the OS stops gathering and sending usage data.",
            async () => await _serviceControl.SetNoTelemetryProAsync(true)),
        ["Power plan"] = ("Switch to the High Performance power plan",
            "The High Performance plan stops Windows down-clocking the CPU on light load, so your PC responds the instant you ask it to.",
            async () => { await _powerPlan.SetHighPerformanceAsync(); _settings.PerformanceModeEnabled = true; }),
        ["Game Boost"] = ("Turn on Game Boost",
            "Game Boost frees up CPU and quiets background apps while you play, for steadier frame rates.",
            () => { _settings.GameBoosterEnabled = true; _gameBooster.SetEnabled(true); return Task.CompletedTask; }),
        ["DNS"] = ("Use Cloudflare DNS (1.1.1.1)",
            "Cloudflare's 1.1.1.1 resolver is usually faster and more private than your default DNS, so pages and games connect quicker.",
            async () => { var cf = DnsService.Profiles.FirstOrDefault(p => p.Primary == "1.1.1.1"); if (cf != null) await _dnsService.ApplyProfileAsync(cf, fromAutoPilot: true); }),
        ["Preview updates"] = ("Block Windows preview updates",
            "Keeps you on stable Windows releases instead of the buggy preview and insider builds.",
            async () => await _wuTweaks.BlockPreviewUpdatesAsync()),
        ["CPU core efficiency"] = ("Enable CPU core parking",
            "Lets Windows park idle CPU cores across all your power plans, so the processor draws less power and runs cooler and quieter when the machine isn't under load. Systema keeps it applied across restarts.",
            async () => await _corePark.EnableForcedCoreParking()),
        ["Launch on startup"] = ("Start Systema with Windows",
            "Lets Systema start with Windows so your optimizations stay applied and maintained from the moment you log in.",
            () => { _settings.StartWithWindows = true; return Task.CompletedTask; }),
        // Auto Pilot's SMBv1 line always reads done (Core/SmbV1Rules.cs): it never removes SMBv1.
        ["SMBv1"] = ("Leave SMBv1 as it is",
            "Auto Pilot doesn't remove SMBv1. Windows removes it by itself when nothing uses it, so if it's still here, something on your network probably needs it.",
            () => Task.CompletedTask),
        ["NTFS last-access timestamps"] = ("Stop NTFS last-access writes",
            "Stops Windows writing a timestamp every time a file is read, which cuts needless disk writes and wear.",
            async () => { if (!_stability.IsNtfsLastAccessDisabled()) await _stability.DisableNtfsLastAccessAsync(); }),
        ["Foreground priority boost"] = ("Boost the app you're using",
            "Gives the active window a bigger share of CPU, so it stays responsive even when something heavy runs in the background.",
            // Through the Systema Engine page, like Launch Boost, so its switch shows it.
            () => _taskSleepVm.TurnOnForegroundBoostAsync()),
        ["Launch Boost"] = ("Speed up app launches",
            "Gives apps a quick priority boost the moment they launch so they open faster, then hands control back to Windows.",
            () => { if (!_taskSleepVm.IsEnabled || !_taskSleepVm.LaunchBoostEnabled) _taskSleepVm.EnableLaunchBoost(); return Task.CompletedTask; }),
        // NVIDIA counterpart of "Disable MPO" — same registry value, opposite direction.
        ["Keep Multi-Plane Overlay on"] = ("Turn Multi-Plane Overlay back on",
            "Your NVIDIA card uses Multi-Plane Overlay to hand games a direct path to the screen. With it turned off, Windows composites the frames instead, your game's own VSync setting stops having any effect, and you get tearing. Turning it back on restores normal VSync. An older version of Systema turned this off on every PC, including NVIDIA ones, which was a mistake. Takes effect after a restart.",
            () => { if (_graphics.IsMpoDisabled()) { _graphics.SetMpoDisabled(false); _settings.GraphicsMpoDisabled = false; } return Task.CompletedTask; }),
        ["Disable MPO"] = ("Disable Multi-Plane Overlay",
            "Some GPU drivers handle Multi-Plane Overlay poorly, which causes flicker, stutter, and uneven frame pacing, so turning it off is Microsoft's own fix and usually steadies frames. Takes effect after a restart.",
            () => { if (!_graphics.IsMpoDisabled()) _graphics.SetMpoDisabled(true); return Task.CompletedTask; }),
        ["Extend GPU recovery timeout"] = ("Extend the GPU recovery timeout",
            "Gives the GPU a moment longer to recover from a hang before Windows resets the driver, which avoids black screens under heavy load.",
            () => { if (!_graphics.IsTdrDelayExtended()) _graphics.SetTdrDelayExtended(true); return Task.CompletedTask; }),
        ["Maximum system responsiveness"] = ("Maximize system responsiveness",
            "Hands the CPU time Windows reserves for background work over to your foreground and multimedia apps, for steadier frame pacing.",
            // Through the Systema Engine page, so its switch shows it.
            () => _taskSleepVm.TurnOnMaxResponsivenessAsync()),
        ["Stable timer resolution"] = ("Force a stable 0.5 ms system timer",
            "Pins Windows to a steady high-resolution timer so frame pacing and input timing stay consistent instead of drifting. Best on a desktop, and it takes effect after a restart.",
            () => { if (!_graphics.IsTimerResolutionForced()) _graphics.SetTimerResolution(true); return Task.CompletedTask; }),
        ["Priority graphics scheduling"] = ("Raise graphics scheduling priority",
            "Bumps the Windows multimedia scheduler priority for graphics and the desktop compositor, so rendering gets CPU time sooner for steadier frames. Takes effect after a restart.",
            () => { if (!_graphics.IsGraphicsSchedulingBoosted()) _graphics.SetGraphicsSchedulingBoosted(true); return Task.CompletedTask; }),
        ["Priority audio scheduling"] = ("Raise audio scheduling priority",
            "Bumps the Windows audio task's scheduler priority so sound gets CPU time promptly, cutting crackles and dropouts when the system is busy. Takes effect after a restart.",
            () => { if (!_audio.IsAudioSchedulingBoosted()) _audio.SetAudioSchedulingBoosted(true); return Task.CompletedTask; }),

        // Recommendation-only (not in Auto-Pilot) — see _extraRecs.
        ["Disable Suggestions & nags"] = ("Turn off Windows suggestions and nags",
            "Stops Windows 11's tips, app suggestions, lock-screen spotlight ads, and the setup and finish-setup nags, for a quieter, less cluttered desktop.",
            async () => await _win11.DisableConsumerContentAsync()),
        ["Disable web search in Start"] = ("Turn off web results in Start search",
            "Removes Bing web results from Start menu search so it only searches your PC, which makes Start search quicker and more private.",
            async () => await _win11.DisableWebSearchAsync()),
        ["Remove SMBv1"] = ("Remove SMBv1 if nothing on your network needs it",
            "SMBv1 is an old file-sharing protocol with known security holes. Windows removes it by itself once nothing has used it for a while, so if it's still here, something might: an old NAS drive, a router's USB storage, or a printer that scans to a shared folder. Remove it only if none of those are on your network. It finishes after a restart.",
            async () => { if (SmbV1Rules.Decide(SmbV1Now()).SuggestRemoving) await _optFeatures.RemoveSMBv1Async(); }),
        ["Turn off Game Bar capture"] = ("Turn off Game Bar background capture",
            "Stops Windows' Game Bar and Game DVR from recording in the background, removing the constant CPU and disk overhead it adds while you game. Restart any open games to apply.",
            () => { if (!_graphics.IsGameDvrDisabled()) _graphics.SetGameDvrDisabled(true); return Task.CompletedTask; }),
        ["Dell Ultra Performance on AC"] = ("Set the Dell thermal profile to Ultra Performance (plugged in)",
            "Dell laptops hold back their fans and clocks by default to stay quiet and cool. Ultra Performance lets the machine run the fans harder and hold higher clocks while it's plugged in, for noticeably more sustained CPU and GPU performance. This changes ONLY the plugged-in profile, so your on-battery runtime and behavior are untouched. Cons: plugged in it runs warmer and the fans get louder under load. It applies as soon as you're plugged in, and you can change it any time on the Dell page.",
            async () => { string ultra = _thermal.AvailableModes.FirstOrDefault(m => string.Equals(m, "UltraPerformance", StringComparison.OrdinalIgnoreCase)) ?? "UltraPerformance";
                          _settings.ThermalModeAc = ultra;                                   // persist the plugged-in preference
                          if (!_powerPlan.IsOnBattery()) await Task.Run(() => _thermal.SetMode(ultra)); }),   // apply now only if actually on AC
        ["Intel GPU power saving off"] = ("Turn off Intel graphics power saving",
            "Turns off the Intel integrated graphics power-saving features (RC6 render standby, plus DPST display power saving and Dynamic Refresh Switching where the panel has them) so the chip stays fully awake for the most consistent performance. This is meant for desktops, where there's no battery to preserve. Cons: it uses a little more power at idle and runs a touch warmer. Takes effect after a restart, and you can undo it any time with Reset on the Intel graphics page.",
            () => { var a = _intelGpu.DetectIntelAdapters();
                    if (a.Count > 0) { _intelGpu.SetRc6(a, on: false); _intelGpu.SetDpst(a, on: false); _intelGpu.SetDrrs(a, on: false); }
                    return Task.CompletedTask; }),
        ["Intel GPU max performance"] = ("Set the Intel graphics to maximum performance",
            "By default the Intel graphics chip favors power saving and lets its clocks drop, which can make the desktop and light games feel less smooth. Setting the Power Policy to Max Performance keeps the graphics running at full speed for a snappier, more consistent feel. Cons: on a laptop running on battery it uses a bit more power, so if battery life matters more to you than smoothness, leave it on the driver default. Takes effect after a restart.",
            () => { var a = _intelGpu.DetectIntelAdapters();
                    if (a.Count > 0) { var pp = _intelGpu.ResolveFeature(a[0].FullPath, new[] { IntelGpuService.PowerPolicy });
                                       _intelGpu.WriteValue(a, pp.Name ?? IntelGpuService.PowerPolicy, 2); }
                    return Task.CompletedTask; }),
        ["NVIDIA power mode: maximum performance"] = ("Set the NVIDIA power mode to maximum performance",
            "This is the Power management mode setting from the NVIDIA app, and it's separate from the PowerMizer one above. Prefer maximum performance keeps the graphics card at its full clock speeds instead of dropping them whenever it thinks it can, which removes the brief moment where it has to spin back up and makes frame timing steadier. Cons: it uses more power sitting idle and runs warmer, so it's only suggested on desktops where you have the cooling for it and aren't running off a battery. It applies straight away with no restart, and you can change it any time on the NVIDIA graphics page.",
            () => { _nvapi.SetPowerMode(NvapiService.PStateMaxPerf); return Task.CompletedTask; }),
        ["GPU max performance"] = ("Set the NVIDIA GPU to maximum performance",
            "By default the NVIDIA GPU idles its clocks down to save power (PowerMizer). On a desktop you have the power and cooling headroom to skip that, so this holds the GPU at full clocks for the best and most consistent performance. Cons: it draws a little more power at idle, and it's not recommended on laptops (there it can cause thermal throttling), which is why this only shows on desktops. Takes effect after a restart.",
            () => { var a = _nvidiaGpu.DetectNvidiaAdapters(); if (a.Count > 0) { _nvidiaGpu.SetPowerSaving(a, on: false); _settings.NvidiaGpuPreferMaxPerformance = true; } return Task.CompletedTask; }),
        ["Cap FPS to monitor refresh"] = ("Cap FPS to your monitor's refresh rate",
            "On a laptop, any frame your GPU renders above your screen's refresh rate is thrown away before you ever see it, so it's wasted work. Capping frames at your refresh rate (with NVIDIA's own limiter, the same one the NVIDIA app uses) cuts GPU load, heat, fan noise, and battery drain, and often makes frame pacing feel steadier. Cons: it adds a very tiny bit of input lag versus running fully uncapped, and it won't help games that already run below your refresh rate. You can change or remove the cap any time on the NVIDIA graphics page.",
            async () => { int t = NvapiService.GetRefreshRateFpsTarget(); if (t > 0) await Task.Run(() => _nvapi.SetMaxFrameRate(t)); }),
        ["GPU scheduling & windowed optimizations"] = ("Turn off GPU scheduling and windowed game optimizations",
            "Turns off Hardware-accelerated GPU scheduling and Optimizations for windowed games. How it helps: both add an extra layer to how frames are scheduled and presented, so turning them off keeps the graphics path simpler with fewer moving parts to glitch, which is more stable on many setups. Possible issue: on some capable GPUs these features can actually lower latency and smooth frame delivery, so if your games felt better with them on, you can re-enable them on the Graphics page. GPU scheduling needs a PC restart, and open games need restarting.",
            () => {
                if (_graphics.IsHagsEnabled()) { _graphics.SetHags(false); _settings.GraphicsHagsPref = 0; }
                if (_graphics.IsWindowedOptimizationsEnabled()) { _graphics.SetWindowedOptimizations(false); _settings.GraphicsWindowedOptPref = 0; }
                return Task.CompletedTask;
            }),
        // The same suggestion on a card with DLSS Frame Generation, which needs GPU scheduling on.
        ["Windowed game optimizations"] = ("Turn off windowed game optimizations",
            "Turns off Optimizations for windowed games, which adds an extra layer to how frames are presented, so the graphics path stays simpler and more stable on many setups. Hardware-accelerated GPU scheduling stays on, because DLSS Frame Generation on your NVIDIA card needs it. If your games felt better with this on, you can turn it back on from the Graphics page. Open games need restarting.",
            () => {
                if (_graphics.IsWindowedOptimizationsEnabled()) { _graphics.SetWindowedOptimizations(false); _settings.GraphicsWindowedOptPref = 0; }
                return Task.CompletedTask;
            }),
    };

    /// <summary>
    /// Home's live header. Runs on every refresh tick (UI thread), so it only reads cheap values:
    /// counts this view model already has, the battery state (one GetSystemPowerStatus call), and
    /// a parked-core count that is read in the background at most every 3 seconds.
    /// </summary>
    private void RefreshHomeStatus()
    {
        try
        {
            RestingAppCount = _taskSleepVm.LiveProcesses.Count(p => p.IsThrottled);

            // Desktops report "no system battery", so the battery tile simply isn't shown there.
            var ps = System.Windows.Forms.SystemInformation.PowerStatus;
            bool hasBattery = (ps.BatteryChargeStatus & System.Windows.Forms.BatteryChargeStatus.NoSystemBattery) == 0;
            HasBatteryFact = hasBattery;
            if (hasBattery)
            {
                int pct = (int)Math.Round(ps.BatteryLifePercent * 100);
                bool plugged = ps.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
                BatteryText = $"{pct}%, {(plugged ? "plugged in" : "on battery")}";
            }

            var status = ComposeHomeStatus(new HomeFacts(
                GameBoost:      GameBoostActive,
                GameName:       GameBoostActive ? ActivityFeed.PrettyGame(_gameBooster.ActiveGameName ?? "your game") : null,
                AutoPilotOn:    AutoPilotModeEnabled,
                IsAdmin:        IsAdministrator,
                EngineOn:       TaskSleepActive,
                DataCollection: DataCollectionStatus,
                Applied:        AutoPilotChecklist.Count(i => i.IsDone),
                Total:          AutoPilotChecklist.Count,
                Resting:        RestingAppCount));
            HomeHeadline  = status.Headline;
            HomeSubline   = status.Subline;
            HasHomeIssues = status.HasIssues;

            QueueParkingRead();
        }
        catch (Exception ex) { _log.Warn("DashboardViewModel", $"Home status refresh failed: {ex.Message}"); }
    }

    private void QueueParkingRead()
    {
        if (DateTime.UtcNow - _lastParkingRead < TimeSpan.FromSeconds(3)) return;
        if (Interlocked.Exchange(ref _parkingReadInFlight, 1) == 1) return;
        _lastParkingRead = DateTime.UtcNow;
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            try
            {
                var (parked, total) = ReadParkedCores();
                string text = total > 0 ? $"{parked} of {total}" : "—";
                dispatcher?.BeginInvoke(new Action(() => CoresParkedText = text));
            }
            catch { /* informational tile; leave the last value */ }
            finally { Interlocked.Exchange(ref _parkingReadInFlight, 0); }
        });
    }

    /// <summary>
    /// Logical processors Windows has parked right now, from the same "Parking Status" counter
    /// Resource Monitor uses. One category snapshot rather than a counter per core.
    /// </summary>
    internal static (int Parked, int Total) ReadParkedCores()
    {
        var data = new System.Diagnostics.PerformanceCounterCategory("Processor Information").ReadCategory();
        if (!data.Contains("Parking Status")) return (0, 0);
        int parked = 0, total = 0;
        foreach (System.Diagnostics.InstanceData d in data["Parking Status"].Values)
        {
            if (d.InstanceName.Contains("_Total", StringComparison.OrdinalIgnoreCase)) continue;
            total++;
            if (d.RawValue != 0) parked++;
        }
        return (parked, total);
    }

    /// <summary>Rebuilds the status line + the visible recommendation feed from the current
    /// checklist (already computed by the background pass). UI thread only. When Auto Pilot Mode
    /// is on, its own items are left to it and only the extras it never applies show
    /// (Core/SuggestionQueueRules.cs).</summary>
    private void RebuildRecommendationsFromChecklist()
    {
        int applied = AutoPilotChecklist.Count(i => i.IsDone);
        int total   = AutoPilotChecklist.Count;
        // The dot is green only when Auto Pilot is actually on. It used to go green whenever
        // anything was applied, which put a green "all good" dot next to a switch that was off.
        AutoPilotActive     = AutoPilotModeEnabled;
        AutoPilotStatusLine = AutoPilotModeEnabled
            ? $"On · {applied} optimization{(applied == 1 ? "" : "s")} active · re-checked automatically"
            : (total > 0 ? $"Off · {applied} of {total} optimizations applied" : "Checking…");

        Recommendations.Clear();
        // Auto-Pilot checklist items first, then the recommendation-only extras (Suggestions &
        // nags, Start web search). Which show is Core/SuggestionQueueRules.cs: with Auto Pilot on,
        // its own items are left to it but the extras it never applies still show (the whole feed
        // used to go empty, so those were never seen). The view shows one at a time, so there is
        // no cap: the whole pending set is queued up and the user steps through it with the arrows.
        var queue = AutoPilotChecklist.Select(item => (Item: item, IsAutoPilotItem: true))
                    .Concat(_extraRecs.Select(item => (Item: item, IsAutoPilotItem: false)));
        foreach (var (item, isAutoPilotItem) in queue)
        {
            var decision = SuggestionQueueRules.Decide(new SuggestionQueueFacts(
                IsDone:          item.IsDone,
                Dismissed:       _dismissed.Contains(item.Label),
                IsAutoPilotItem: isAutoPilotItem,
                AutoPilotOn:     AutoPilotModeEnabled));
            if (!decision.Show) continue;

            // INVARIANT: everything Auto-Pilot does must also appear in Suggestions.
            // That is held together by a Label string matching across three places (the
            // checklist, BuildRecMeta, and the dismissed set), so a one-word rename in
            // either place drops the item out of Suggestions silently. Log it rather than
            // continuing quietly, so the break is visible instead of invisible.
            if (!_recMeta.TryGetValue(item.Label, out var meta))
            {
                _log.Warn("DashboardViewModel",
                          $"No suggestion metadata for '{item.Label}' - it will not appear in " +
                          "Suggestions. Every Auto-Pilot item needs a BuildRecMeta entry.");
                continue;
            }
            Recommendations.Add(new Recommendation { Label = item.Label, Title = meta.Title, Why = meta.Why });
        }
        HasRecommendations = Recommendations.Count > 0;
        AllSetText = SuggestionQueueRules.AllSetText(AutoPilotModeEnabled);
        SyncCurrentRec();
    }

    /// <summary>What "You're all set" says: Auto Pilot only gets the credit while it's on.</summary>
    [ObservableProperty] private string _allSetText = SuggestionQueueRules.AllSetText(false);

    /// <summary>Points the focus card at the current queue position, clamping the index after the
    /// list changes (apply/dismiss/re-check shrink it) so the card always lands on a real item.</summary>
    private void SyncCurrentRec()
    {
        int count = Recommendations.Count;
        if (count == 0)
        {
            _recIndex = 0;
            CurrentRecommendation = null;
            RecPositionText = "";
            CanGoPrevRec = false;
            CanGoNextRec = false;
            return;
        }
        _recIndex = Math.Clamp(_recIndex, 0, count - 1);
        CurrentRecommendation = Recommendations[_recIndex];
        RecPositionText = $"{_recIndex + 1} of {count}";
        CanGoPrevRec = _recIndex > 0;
        CanGoNextRec = _recIndex < count - 1;
    }

    /// <summary>Step back one suggestion (no change is applied).</summary>
    [RelayCommand]
    private void PrevRec()
    {
        if (_recIndex <= 0) return;
        _recIndex--;
        SyncCurrentRec();
    }

    /// <summary>Step forward one suggestion (no change is applied).</summary>
    [RelayCommand]
    private void NextRec()
    {
        if (_recIndex >= Recommendations.Count - 1) return;
        _recIndex++;
        SyncCurrentRec();
    }

    /// <summary>
    /// Applies a single recommendation, then runs its own check again and says what really
    /// happened (Core/SuggestionResultRules.cs). It used to say "Applied" whatever happened, and a
    /// failure only went to the log (audit #20). One that didn't stick comes back into the list,
    /// because the re-check still reads it as not done.
    /// </summary>
    [RelayCommand]
    private async Task ApplyRecommendation(Recommendation? rec)
    {
        if (rec == null || !_recMeta.TryGetValue(rec.Label, out var meta)) return;
        Recommendations.Remove(rec);                       // snappy: drop it right away
        HasRecommendations = Recommendations.Count > 0;
        SyncCurrentRec();                                  // advance the card before the slow apply
        ShowStatus($"Applying: {rec.Title}...", StatusKind.Working);

        string? error = null;
        try { await meta.Apply(); }
        catch (Exception ex)
        {
            error = ex.Message;
            _log.Warn("DashboardViewModel", $"ApplyRecommendation '{rec.Label}' failed: {ex.Message}");
        }

        // Refresh state + surface the next item, and read this one's own check again.
        var check = await CheckAutoPilotStatusAsync(withExtras: true);
        bool? doneNow = null;
        if (check != null)
            doneNow = check.Items.Concat(check.Extras ?? new List<AutoPilotItem>())
                                 .FirstOrDefault(i => i.Label == rec.Label)?.IsDone;
        var decision = SuggestionResultRules.Decide(new SuggestionFacts(error, doneNow));
        var (text, kind) = SuggestionResultRules.Message(decision, rec.Title, error);
        ShowStatus(text, kind);
        _log.Info("DashboardViewModel", $"Recommendation '{rec.Label}': {decision.Rule}");
    }

    /// <summary>Dismisses a recommendation (persisted) and surfaces the next one.</summary>
    [RelayCommand]
    private void DismissRecommendation(Recommendation? rec)
    {
        if (rec == null) return;
        _dismissed.Add(rec.Label);
        SaveDismissed();
        RebuildDismissed();
        RebuildRecommendationsFromChecklist();
    }

    /// <summary>Un-dismisses a recommendation so it can appear in the feed again.</summary>
    [RelayCommand]
    private void RestoreRecommendation(Recommendation? rec)
    {
        if (rec == null) return;
        _dismissed.Remove(rec.Label);
        SaveDismissed();
        RebuildDismissed();
        RebuildRecommendationsFromChecklist();
    }

    /// <summary>Rebuilds the dismissed list + its count from the persisted dismissed keys.</summary>
    private void RebuildDismissed()
    {
        Dismissed.Clear();
        foreach (var label in _dismissed)
            if (_recMeta.TryGetValue(label, out var meta))
                Dismissed.Add(new Recommendation { Label = label, Title = meta.Title, Why = meta.Why });
        DismissedCount = Dismissed.Count;
        HasDismissed   = Dismissed.Count > 0;
    }

    [RelayCommand]
    private void ToggleSeeWhatsOn() => SeeWhatsOnExpanded = !SeeWhatsOnExpanded;

    private void LoadDismissed()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(DismissedRegKey);
            if (k?.GetValue("Dismissed") is string s)
                foreach (var part in s.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    _dismissed.Add(part);
        }
        catch (Exception ex) { _log.Warn("DashboardViewModel", $"LoadDismissed failed: {ex.Message}"); }
    }

    private void SaveDismissed()
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(DismissedRegKey, writable: true);
            k?.SetValue("Dismissed", string.Join("\n", _dismissed), RegistryValueKind.String);
        }
        catch (Exception ex) { _log.Warn("DashboardViewModel", $"SaveDismissed failed: {ex.Message}"); }
    }
}
