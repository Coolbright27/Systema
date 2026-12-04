// ════════════════════════════════════════════════════════════════════════════
// GameBoosterService.cs  ·  Auto-detects games, anti-cheats, and game-related services
// ════════════════════════════════════════════════════════════════════════════
//
// Monitors running processes on a DispatcherTimer to detect game launches and
// exits. On game launch, applies boost (kills configured services, raises process
// priority); on exit, restores everything. Ships with a built-in list of 20+
// known game executables. Auto-boost can be toggled; state is persisted via
// SettingsService.
//
// RELATED FILES
//   ServiceControlService.cs   — kills and restores the service kill list
//   SettingsService.cs         — persists auto-boost enabled flag
//   Models/KillListEntry.cs    — game process entry for kill/restore list
//   GameBoosterViewModel.cs    — UI binding and per-game enable/disable
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Win32;
using Systema.Core;
using static Systema.Core.ThreadHelper;

namespace Systema.Services;

/// <summary>
/// Smart Game Booster — detects games, boosts while gaming, auto-restores after.
/// </summary>
public sealed class GameBoosterService : IDisposable
{
    private static readonly LoggerService _log = LoggerService.Instance;

    private readonly ServiceControlService _serviceControl;
    private readonly SettingsService       _settings;
    private readonly ProcessLassoService   _processLasso;
    private readonly BatteryPauseService   _batteryPause;

    private DispatcherTimer? _gameCheckTimer;
    // Fast foreground poll (see FastForegroundGameCheck). The slow timer above stays as the safety
    // net for anything the foreground path can't see — a borderless game that never takes focus,
    // an anti-cheat launching before its game, or a title that exits without a focus change.
    private DispatcherTimer? _fastGameTimer;
    private string? _lastForegroundName;
    private TrayService?     _tray;

    // ── Boost from the game's start (0.7.398, Core/GameStartRules.cs) ──
    // Windows' "a process started" event: a game Game Boost knows starts its boost right then,
    // instead of when its window comes to the front 15 to 35 s later. The window checks above stay
    // as the fallback, and the log says, as an error, when the fallback was what caught a game.
    private System.Management.ManagementEventWatcher? _gameStartWatcher;
    /// <summary>When the start watcher began listening (UTC), or null while it isn't.</summary>
    private DateTime? _watchingGameStartsSince;
    /// <summary>The running boost started with its game, which hasn't come up on screen yet.</summary>
    private volatile bool _waitingForLaunchedGame;
    /// <summary>When that game's process started (UTC). Read and written under <see cref="_lock"/>.</summary>
    private DateTime _launchedGameStartedAt;
    /// <summary>Games the watcher saw start (pid → when), boosted or not, so the fallback can tell a
    /// game the watcher missed from one it saw but held back. Kept as long as the longest boost.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, DateTime> _gameStartsSeen = new();

    // ── State ──────────────────────────────────────────────────────────────────
    private bool _boostActive;
    private bool _manualBoostActive;
    // Game the user explicitly switched boost OFF for. Auto-boost stays suppressed for the rest of
    // THAT game's session, then re-arms on its own: the monitor clears this as soon as the detected
    // game changes or the game exits, so the next session boosts normally without the user having to
    // remember anything. Turning boost back on manually also clears it.
    private string? _autoBoostSuppressedFor;
    private DateTime _manualBoostStartedAt;
    private DispatcherTimer? _manualBoostTimeoutTimer;
    private readonly List<string> _killedServices  = new();
    private readonly object _lock = new();
    private string? _boostedProcessName;
    /// <summary>True when the active boost is for a real, named game process whose priority we
    /// raised — so DeactivateBoost knows to restore it without re-parsing the display name.</summary>
    private bool _boostedRealGame;
    /// <summary>The match the active boost was started for — keeps the session alive across alt-tab.</summary>
    private GameMatch? _activeMatch;
    /// <summary>
    /// Longest an auto-started boost may run. Real sessions get long, so this is deliberately
    /// generous — it exists to catch detection latching onto something that is not a game, not to
    /// interrupt anyone. Manual boost has its own 6-hour timeout.
    /// </summary>
    private static readonly TimeSpan MaxAutoBoostDuration = TimeSpan.FromHours(12);
    // pid → the process's CPU priority class BEFORE we boosted it, so RestoreGameProcess
    // hands back the real original instead of blindly forcing Normal. A game launched at
    // (say) High by its launcher, or already adjusted by another tool, would otherwise be
    // demoted to Normal when the boost ends — the same "lost original priority" bug the
    // Task Sleep / Launch Boost path had.

    // ── P/Invoke: Sleep prevention (kernel32) ─────────────────────────────────
    // Kept only as a FALLBACK for machines where PowerCreateRequest is refused, and it must be
    // called from a long-lived thread (the dispatcher) if it is used at all.
    //
    // A comment here used to claim ES_CONTINUOUS made the request "persistent (survives thread
    // death)". That is wrong, and it is the reason "Keep the PC awake" never worked: ES_CONTINUOUS
    // means the request stands until cleared INSTEAD of being a one-shot nudge of the idle timer,
    // but the state is still owned by the calling THREAD and Windows drops it the moment that
    // thread exits. The real work happens in ApplyPreventSleep via a power request.
    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private const uint ES_CONTINUOUS      = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;
    private const uint ES_DISPLAY_REQUIRED = 0x00000002;

    // ── P/Invoke: IO priority ──────────────────────────────────────────────────
    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(
        IntPtr processHandle, int processInformationClass,
        ref int processInformation, int processInformationLength);

    private const int IoPriorityNormal = 2;

    // ── P/Invoke: Working set trim (for free-memory-on-boost) ─────────────────
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess,
        IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwAccess, bool bInherit, int dwPid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    // SeDebugPrivilege — needed to OpenProcess(PROCESS_SUSPEND_RESUME) on SearchIndexer, which
    // runs as NT AUTHORITY\SYSTEM. Elevation alone isn't enough; without this privilege enabled
    // the open is access-denied and the pause silently no-ops. Admins have the privilege in their
    // token but it's disabled by default — we enable it once, best-effort.
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr h, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? host, string name, out LUID luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, uint len, IntPtr prev, IntPtr retLen);

    [StructLayout(LayoutKind.Sequential)] private struct LUID { public uint LowPart; public int HighPart; }
    [StructLayout(LayoutKind.Sequential)] private struct TOKEN_PRIVILEGES { public uint Count; public LUID Luid; public uint Attributes; }
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020, TOKEN_QUERY = 0x0008, SE_PRIVILEGE_ENABLED = 0x0002;
    private static bool _debugPrivilegeEnabled;

    private void EnsureDebugPrivilege()
    {
        if (_debugPrivilegeEnabled) return;
        _debugPrivilegeEnabled = EnablePrivilege("SeDebugPrivilege");
        if (!_debugPrivilegeEnabled)
            _log.Warn("GameBoosterService", "SeDebugPrivilege not granted (indexer pause may not work)");
    }

    /// <summary>Turns on one named privilege in our own token. True when it actually took.</summary>
    private bool EnablePrivilege(string privilegeName)
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
                return false;
            try
            {
                if (!LookupPrivilegeValue(null, privilegeName, out LUID luid)) return false;

                var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                // AdjustTokenPrivileges returns true even on partial success — verify via last error.
                return Marshal.GetLastWin32Error() == 0;
            }
            finally { CloseHandle(token); }
        }
        catch (Exception ex)
        {
            _log.Warn("GameBoosterService", $"EnablePrivilege({privilegeName}) failed: {ex.Message}");
            return false;
        }
    }

    // There used to be a standby-list purge here (NtSetSystemInformation) after the trim. It never
    // ran: it needs SeProfileSingleProcessPrivilege, which nothing turns on, so it failed silently
    // while the log said "System standby list purged". Its command values were wrong too: 1 is
    // "capture and reset accessed bits" and 2 is MemoryEmptyWorkingSets, which trims EVERY
    // process, dwm and the game included. Made to work, it would only throw away Windows' file
    // cache, the game's just-loaded files with it, for nothing: standby memory is already given
    // to the game the moment it asks. So it's gone, and the trim reports only what it did.

    // Used to measure ullAvailPhys before and after the trim so the log reports
    // an actual MB-freed number instead of just "trimmed N processes" — diagnostics
    // are directly comparable with MemoryService.FreeRam now.
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private sealed class MEMORYSTATUSEX
    {
        public uint  dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint  dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    /// <summary>Returns currently-available physical RAM in MB. 0 on failure.</summary>
    private static long GetAvailableRamMb()
    {
        try
        {
            var info = new MEMORYSTATUSEX();
            return GlobalMemoryStatusEx(info) ? (long)(info.ullAvailPhys / (1024 * 1024)) : 0;
        }
        catch { return 0; }
    }

    /// <summary>Windows' memory load: the percent of physical memory in use, as Task Manager's
    /// "In use" shows it. 0 on failure.</summary>
    private static int GetMemoryInUsePercent()
    {
        try
        {
            var info = new MEMORYSTATUSEX();
            return GlobalMemoryStatusEx(info) ? (int)info.dwMemoryLoad : 0;
        }
        catch { return 0; }
    }

    private const uint PROCESS_SET_INFORMATION   = 0x0200;
    /// <summary>Enough to read a protected process's basics; PROCESS_QUERY_INFORMATION is not.</summary>
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    // EmptyWorkingSet and SetProcessWorkingSetSize require BOTH of the rights
    // below (per psapi.dll docs). Using PROCESS_SET_INFORMATION alone made every
    // call silently fail with ERROR_ACCESS_DENIED — the loop still incremented
    // its counter and logged "Trimmed N processes", but Task Manager showed
    // zero RAM actually freed. Bug fixed v0.7.9.
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_SET_QUOTA         = 0x0100;
    private const uint PROCESS_TRIM_WORKING_SET  = PROCESS_QUERY_INFORMATION | PROCESS_SET_QUOTA;

    // ── VSync-critical processes (NEVER trim these) ──────────────────────────
    // Trimming dwm/audiodg/svchost/GPU-vendor working sets forces them to page
    // memory from disk next time they run, which causes the compositor thread to
    // miss its 60/144/240 Hz presentation deadlines and NVIDIA MPO / Independent
    // Flip to fall back to composed mode — causing the very tearing this Game
    // Booster is supposed to prevent. Keep in sync with
    // MemoryService.VsyncCriticalProcessNames.
    private static readonly HashSet<string> VsyncCriticalProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm",                    // Desktop Window Manager — THE VSync killer when trimmed
        "audiodg",                // Audio Device Graph Isolation — feeds MMCSS boost to DWM
        "svchost",                // hosts DWM helpers, Themes, UxSms, AudioSrv, etc.
        "nvcontainer",            // NVIDIA user-mode GPU scheduler / telemetry
        "nvdisplay.container",    // NVIDIA display container
        "nvwmi64",                // NVIDIA WMI
        "RadeonSoftware",         // AMD driver user-mode
        "amdow",                  // AMD overlay
        "atieclxx", "atiesrxx",   // AMD kernel-mode helpers
        "igfxEM", "igfxCUIService", // Intel GPU helpers
        "csrss",                  // Client/Server Runtime — critical session manager
        "services",               // SCM
        "lsass",                  // credential manager — memory corruption risk if trimmed
        "winlogon",               // session / DWM parent
        "wininit", "smss",        // early-boot session managers
        "System", "Registry", "Idle", "Secure System", "Memory Compression",
    };

    // ── Registry paths for new boost options ──────────────────────────────────
    private const string NotificationKey  = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings";
    private const string HighPerfPlanGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string BalancedPlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string GameDvrKey       = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";
    private const string GameConfigKey    = @"System\GameConfigStore";
    private const string MmProfileKey     = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
    private const string MmGamesKey       = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
    private const string TcpipIfacesKey   = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
    private const string NicClassKey      = @"SYSTEM\CurrentControlSet\Control\Class\{4D36E972-E325-11CE-BFC1-08002BE10318}";

    // ── Saved pre-boost state for restore ─────────────────────────────────────
    private int?   _savedNotificationsEnabled; // null = notifications were already off — don't restore
    private string? _savedPowerPlanGuid;       // null = not changed
    // Sleep prevention — true if SetThreadExecutionState(ES_SYSTEM_REQUIRED) is currently active
    private bool _sleepPrevented;
    // Game Bar / DVR
    private int?   _savedAppCaptureEnabled;
    private int?   _savedGameDvrEnabled;
    // Multimedia profile
    private int?    _savedSystemResponsiveness;
    private int?    _savedMmPriority;
    private string? _savedSchedulingCategory;
    private string? _savedSfIoPriority;
    // Nagle / NIC power — list of (HKLM-relative path, value name, original value or null=delete)
    private List<(string path, string name, object? val)>? _nagleRestore;
    private List<(string path, string name, object? val)>? _nicPowerRestore;
    // Wi-Fi disable — true if we turned the software radio off via WLAN API
    private bool _wifiRadioDisabled;
    // Bluetooth disable — true if we turned the radio off (so we know to restore it)
    private bool _bluetoothRadioDisabled;
    // Search indexing — true if WSearch was running before boost and we stopped it
    private bool _searchIndexingWasRunning;
    // Battery pause snapshot — non-null if charging was paused via vendor BIOS hook
    private BatteryPauseSnapshot? _batteryPauseSnapshot;

    // Set by EndBoostForExit: Systema is closing (tray Exit, sign-out, restart, shutdown), so no
    // new boost may start and the restore skips anything that only matters to a running app.
    private volatile bool _exiting;

    // ── Crash-recovery persistence ───────────────────────────────────────────
    // On boost activation we write a JSON snapshot of all pre-boost originals.
    // On deactivation we delete it. If Systema starts and this file exists, the
    // previous session crashed mid-boost — we load the snapshot and restore.
    private static readonly string BoostStateDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Systema");
    private static readonly string BoostStatePath = Path.Combine(BoostStateDir, "boost_state.json");

    /// <summary>Serializable snapshot of pre-boost state for crash recovery.</summary>
    private sealed class BoostStateSnapshot
    {
        public string? GameName                   { get; set; }
        public List<string>? KilledServices       { get; set; }
        public int? NotificationsEnabled          { get; set; }
        public string? PowerPlanGuid              { get; set; }
        public bool SearchIndexingWasRunning      { get; set; }
        public int? AppCaptureEnabled             { get; set; }
        public int? GameDvrEnabled                { get; set; }
        public int? SystemResponsiveness          { get; set; }
        public int? MmPriority                    { get; set; }
        public string? SchedulingCategory         { get; set; }
        public string? SfIoPriority               { get; set; }
        public List<RegistryRestoreEntry>? NagleRestore    { get; set; }
        public List<RegistryRestoreEntry>? NicPowerRestore { get; set; }
        public bool WifiRadioDisabled             { get; set; }
        public bool BluetoothRadioDisabled        { get; set; }
        // Battery pause — vendor mode active before pause. Null if pause was not applied.
        public string? BatteryPauseMethod       { get; set; }
        public string? BatteryPauseVendor       { get; set; }
        public string? BatteryPauseOriginalMode { get; set; }
        public bool    BatteryPauseWasActive    { get; set; }
    }

    private sealed class RegistryRestoreEntry
    {
        public string Path { get; set; } = "";
        public string Name { get; set; } = "";
        public int? Val    { get; set; }  // null = delete value on restore
    }

    public bool IsEnabled             => _settings.GameBoosterEnabled;
    public bool BoostActive           => _boostActive;
    public bool ManualBoostActive     => _manualBoostActive;
    public DateTime ManualBoostStartedAt => _manualBoostStartedAt;
    public bool GamesInstalled
    {
        get
        {
            bool scanned;
            lock (_gamesScanLock) scanned = _gamesScanned;
            if (!scanned) ScanForInstalledGames(quick: true);   // the background scan follows with every drive
            lock (_gamesScanLock) return _gamesInstalled;
        }
    }
    public string? ActiveGameName     { get; private set; }

    // ── Session reporting ──────────────────────────────────────────────────────
    // Purely observational: these describe what ActivateBoost already did, so the tab can show a
    // real session (game, elapsed, what got applied) instead of a status string. Nothing here
    // changes behaviour.
    public DateTime? BoostStartedAt { get; private set; }
    /// <summary>Current battery %, or null on a desktop / when it can't be read.</summary>
    public int? BatteryPercent => _batteryPause.GetBatteryPercent();

    // ── Events ─────────────────────────────────────────────────────────────────
    public event Action<string>? BoostActivated;   // passes game name
    public event Action?         BoostDeactivated;
    public event Action<bool>?   GamesInstalledChanged;
    public event Action?         ManualBoostTimedOut;

    // ── Well-known game executables ────────────────────────────────────────────
    // A HashSet, not an array: this is probed once per running process on every detection
    // pass, so an O(1) lookup beats walking ~40 strings each time.
    private static readonly HashSet<string> GameNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Roblox
        "RobloxPlayerBeta", "RobloxPlayer",
        // Minecraft (the Java edition is handled by TitleQualifiedGames below, because its
        // process name on its own is not enough to call it a game)
        "Minecraft.Windows", // Minecraft Bedrock
        // CS2 / CS:GO
        "csgo", "cs2",
        // GTA
        "GTA5",
        // Tom Clancy's
        "RainbowSix",        // Rainbow Six Siege
        // Valorant / League
        "valorant",
        "LeagueOfLegends",
        // Escape From Tarkov
        "EscapeFromTarkov",
        // RPGs
        "BG3",               // Baldur's Gate 3
        "Cyberpunk2077",
        "eldenring",
        // Open-world / survival
        "DyingLightGame",
        "rust",              // Rust
        "ShooterGame",       // ARK: Survival Evolved / Ascended
        "Terraria",
        // Shooters
        "r5apex",            // Apex Legends
        "TslGame",           // PUBG: Battlegrounds
        "Overwatch",         // Overwatch 2
        "DeadByDaylight",
        // MMOs / online
        "ffxiv_dx11",        // Final Fantasy XIV
        "wow", "wow_classic",// World of Warcraft
        "GW2-64",            // Guild Wars 2
        // Strategy
        "sc2",               // StarCraft II
        "AoE2DE",            // Age of Empires 2 DE
        // Racing
        "ForzaHorizon5",
        // Other popular titles
        "Warframe.x64", "Warframe",
        "dota2",
        // Driving / sim
        "BeamNG.drive.x64", "BeamNG.drive",
        "ForzaHorizon4", "ForzaMotorsport",
        "AssettoCorsa", "acs",
        "DirtRally2",
        "eurotrucks2", "amtrucks",   // Euro Truck Simulator 2 / American Truck Simulator
        "MudRunner", "SnowRunner",
        // Shooters
        "cod",                        // modern Call of Duty launcher exe
        "BF2042", "bf1", "bf4",
        "destiny2",
        "helldivers2",
        "TheFinals",
        "PayDay3",
        "Warthunder", "aces",         // War Thunder
        // Survival / sandbox
        "DayZ_x64",
        "arma3_x64", "ArmaReforger",
        "Palworld",
        "Valheim",
        "ProjectZomboid64",
        "7DaysToDie",
        "SonsOfTheForest",
        "Stationeers",
        "factorio",
        "SpaceEngineers",
        "NMS",                        // No Man's Sky
        // RPG / action
        "RDR2",
        "Diablo IV",
        "PathOfExile_x64", "PathOfExileSteam", "PathOfExile", "PathOfExile_x64Steam",
        "sekiro", "DarkSoulsIII", "armoredcore6",
        "MonsterHunterWorld", "MonsterHunterWilds", "MonsterHunterRise",
        "nier automata", "SpaceMarine2",
        // Co-op / party
        "Lethal Company",
        "Phasmophobia",
        "REPO",
        "Among Us",
        "Content Warning",
        "Risk of Rain 2",
        // Racing / sports
        "RocketLeague",
        "FC25", "FC24",               // EA Sports FC
        "NBA2K25",
        // Gacha / anime
        "GenshinImpact", "YuanShen",
        "StarRail",
        "ZenlessZoneZero",
        // Strategy / management
        "Cities2",
        "Civ6", "Civ7",
        "Stellaris", "hoi4", "eu4", "ck3",
        "RimWorld", "RimWorldWin64",
        // Other
        "HaloInfinite",
        "SeaOfThieves",
        "TS4_x64",                    // The Sims 4
        "Stardew Valley",
        "balatro",
        "VampireSurvivors",
        "WorldOfTanks", "WorldOfWarships",
    };

    /// <summary>
    /// Suffixes that identify a packaged game build rather than one specific title.
    /// Unreal Engine ships every game as "&lt;Name&gt;-Win64-Shipping", so one entry here covers
    /// Fortnite, Valorant, Assetto Corsa Competizione and several hundred titles that would
    /// otherwise each need a line above (and would each be missed until someone added one).
    /// </summary>
    private static readonly string[] GameSuffixes =
    {
        "-Win64-Shipping",
        "-Win32-Shipping",
        "-WinGDK-Shipping",  // Game Pass / Microsoft Store packaging
    };

    /// <summary>
    /// Processes that are only a game when the window title says so.
    /// "javaw" is Minecraft Java — and also IntelliJ, Ghidra, JDownloader and every other Java
    /// desktop app. Boosting (switching the power plan, killing Wi-Fi) because an IDE is open is
    /// a worse failure than being slow to notice Minecraft, so the title has to confirm it.
    /// </summary>
    private static readonly (string Process, string TitleContains)[] TitleQualifiedGames =
    {
        ("javaw", "Minecraft"),
    };


    // ── "Does this PC have games?" signals ─────────────────────────────────────
    // Any one is enough. Launchers and libraries often live off C: and Program Files, so the
    // registry is checked first (it records them wherever they are), then the usual folders on
    // every fixed drive. Things Windows 11 preinstalls for everyone (the Xbox app, Game Bar,
    // Solitaire) deliberately don't count, or every PC would read as a gaming PC.

    /// <summary>Registry keys that exist only once a game launcher or game service is installed.</summary>
    private static readonly (bool Hklm, string Path, string What)[] GameRegistrySignals =
    {
        (false, @"Software\Valve\Steam",                                    "Steam"),
        (true,  @"SOFTWARE\WOW6432Node\Valve\Steam",                        "Steam"),
        (true,  @"SOFTWARE\WOW6432Node\Epic Games\EpicGamesLauncher",       "Epic Games"),
        (false, @"Software\Epic Games\EOS",                                 "Epic Online Services"),
        (true,  @"SOFTWARE\WOW6432Node\Blizzard Entertainment\Battle.net",  "Battle.net"),
        (false, @"Software\Blizzard Entertainment\Battle.net",              "Battle.net"),
        (true,  @"SOFTWARE\Electronic Arts\EA Desktop",                     "EA app"),
        (true,  @"SOFTWARE\WOW6432Node\Origin",                             "Origin"),
        (true,  @"SOFTWARE\WOW6432Node\Ubisoft\Launcher",                   "Ubisoft Connect"),
        (true,  @"SOFTWARE\WOW6432Node\GOG.com\GalaxyClient",               "GOG Galaxy"),
        (true,  @"SOFTWARE\WOW6432Node\Rockstar Games\Launcher",            "Rockstar Games Launcher"),
        (false, @"Software\Roblox Corporation",                             "Roblox"),
        // Gaming Services is what Game Pass and Xbox-app games install. Unlike the Xbox app, it
        // isn't preinstalled.
        (true,  @"SYSTEM\CurrentControlSet\Services\GamingServices",        "Gaming Services (Game Pass)"),
    };

    /// <summary>Launcher folders under Program Files and Program Files (x86), on whatever drive
    /// Windows is on.</summary>
    private static readonly string[] ProgramFilesGameFolders =
    {
        "Steam", "Epic Games", "Battle.net", "Roblox", "EA Games", @"Electronic Arts\EA Desktop",
        @"Ubisoft\Ubisoft Game Launcher", "GOG Galaxy", @"Rockstar Games\Launcher", "Riot Games",
        "Minecraft Launcher",
    };

    /// <summary>Folders installers create at a drive's root: Game Pass's default install folder,
    /// a Steam library, Riot's and Epic's defaults. Checked on every fixed drive.</summary>
    private static readonly string[] DriveRootGameFolders =
        { "XboxGames", "SteamLibrary", "Riot Games", "Epic Games" };

    /// <summary>
    /// True for a Store package that means games: Gaming Services, Minecraft (Bedrock) and the
    /// Minecraft Launcher. Not the Xbox app, Game Bar or Solitaire, which Windows preinstalls.
    /// </summary>
    internal static bool IsGamingPackage(string packageFullName) =>
        packageFullName.StartsWith("Microsoft.GamingServices_", StringComparison.OrdinalIgnoreCase) ||
        packageFullName.StartsWith("Microsoft.MinecraftUWP_",   StringComparison.OrdinalIgnoreCase) ||
        packageFullName.StartsWith("Microsoft.4297127D64EC6_",  StringComparison.OrdinalIgnoreCase);   // Minecraft Launcher

    /// <summary>True for an installed-programs entry that is a game launcher or a Steam game.</summary>
    internal static bool IsGameUninstallEntry(string keyName, string? displayName)
    {
        if (keyName.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase)) return true;   // every Steam game, any drive
        if (string.IsNullOrWhiteSpace(displayName)) return false;
        string n = displayName.Trim();
        return n is "Steam" or "Origin" or "Roblox Player" or "Riot Client" or "League of Legends" or "VALORANT"
            || n.StartsWith("Epic Games Launcher",     StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Battle.net",              StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("EA app",                  StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Ubisoft Connect",         StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("GOG GALAXY",              StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Rockstar Games Launcher", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Minecraft Launcher",      StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The first sign of games found on this PC, as a short description for the log, or null
    /// when there is none. Cheap checks first; the installed-programs list only on PCs where
    /// nothing else matched. <paramref name="includeOtherDrives"/> also looks at the root of
    /// every fixed drive, which can wake a sleeping hard disk, so the quick scan (which may run
    /// on the UI thread) leaves it to the background one. Never throws.
    /// </summary>
    internal static string? FindGamesSignal(bool includeOtherDrives = true)
    {
        foreach (var (hklm, path, what) in GameRegistrySignals)
        {
            try
            {
                using var key = (hklm ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(path);
                if (key != null) return what;
            }
            catch { }
        }

        try
        {
            using var packages = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            var hit = packages?.GetSubKeyNames().FirstOrDefault(IsGamingPackage);
            if (hit != null) return hit.Split('_')[0];
        }
        catch { }

        var folders = new List<string>();
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (!string.IsNullOrEmpty(root))
                folders.AddRange(ProgramFilesGameFolders.Select(f => Path.Combine(root, f)));
        folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Roblox"));
        folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".minecraft"));
        folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Riot Games"));
        if (includeOtherDrives)
        {
            try
            {
                foreach (var drive in System.IO.DriveInfo.GetDrives())
                {
                    // Fixed drives only: a network or removable drive can stall, and isn't where games live.
                    if (drive.DriveType != System.IO.DriveType.Fixed || !drive.IsReady) continue;
                    folders.AddRange(DriveRootGameFolders.Select(f => Path.Combine(drive.RootDirectory.FullName, f)));
                }
            }
            catch { }
        }
        foreach (var folder in folders)
        {
            try { if (Directory.Exists(folder)) return folder; }
            catch { }
        }

        foreach (var uninstall in new[]
        {
            (Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser,  @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
        })
        {
            try
            {
                using var root = uninstall.Item1.OpenSubKey(uninstall.Item2);
                if (root == null) continue;
                foreach (var name in root.GetSubKeyNames())
                {
                    using var entry = root.OpenSubKey(name);
                    string? display = entry?.GetValue("DisplayName") as string;
                    if (IsGameUninstallEntry(name, display)) return display ?? name;
                }
            }
            catch { }
        }
        return null;
    }

    // ── Anti-cheat / engine detection ─────────────────────────────────────────
    //
    // Used by FindRunningGame() to detect a gaming session via anti-cheat proxy
    // (when the game exe itself isn't in GameNames).
    //
    // ALSO used by the RAM trim rules (TrimSkipRules) to skip these processes during working-set
    // trim — kernel-mode AC drivers (Vanguard, EAC, BattlEye, etc.) can intercept
    // per-process memory API calls (OpenProcess, EmptyWorkingSet) and react with an
    // unrecoverable AccessViolation that terminates our process, or flag Systema in
    // the AC's telemetry and trigger a game ban. Never call memory trim APIs on them.
    private static readonly string[] AntiCheatNames =
    {
        "vgc",           // Valorant Vanguard (kernel service, always running)
        "EasyAntiCheat", // Easy Anti-Cheat  (Epic, many titles)
        "BEService",     // BattlEye         (PUBG, Rainbow Six, Arma, DayZ)
        "nProtect",      // nProtect GameGuard (Korean MMOs, Lost Ark)
        "GameMon",       // GameGuard monitor process
        "PnkBstrA",      // PunkBuster A     (Battlefield, legacy CoD)
        "PnkBstrB",      // PunkBuster B
        "FACEITClient",  // FACEIT AC        (CS2 competitive)
        "mhyprot",       // miHoYo AC        (Genshin Impact, Honkai: Star Rail)
        "xhunter1",      // XIGNCODE3        (Warface, Black Desert Online)
        "ESEAClient",    // ESEA             (CS2 competitive platform)
    };

    // ── Constructor ────────────────────────────────────────────────────────────

    public GameBoosterService(ServiceControlService serviceControl, SettingsService settings,
                              ProcessLassoService processLasso, BatteryPauseService batteryPause)
    {
        _serviceControl = serviceControl;
        _settings       = settings;
        _processLasso   = processLasso;
        _batteryPause   = batteryPause;

    }

    /// <summary>
    /// Exposes the BatteryPauseService so the UI can show vendor / support text
    /// without re-running detection. Read-only.
    /// </summary>
    public BatteryPauseService BatteryPause => _batteryPause;

    // ── Public API ─────────────────────────────────────────────────────────────

    public void StartMonitoring(TrayService tray)
    {
        _tray = tray;

        // VSync repair: normalize SystemResponsiveness if it's stuck at 0 from an older
        // Systema build. Runs unconditionally on every startup — it's a no-op unless
        // the value is actually 0, and it cannot harm a healthy system.
        RepairVSyncCriticalRegistryValues();

        // Crash recovery: if the previous session crashed while boost was active,
        // restore all settings to their pre-boost originals before doing anything else.
        RecoverBoostStateFromCrash();
        RestoreMultimediaProfile();   // crash-safe MMCSS restore (no-op unless a boost was left active)
        // "Raise game priority": a network policy a boost that never ended left (a WMI call, so
        // off this thread; nothing at all unless one was made).
        _ = Task.Run(GamePriorityService.RemoveLeftoverNetworkPolicies);
        ResumeIndexing();             // crash-safe: un-pause the Search indexer if a boost left it suspended

        // Screen off / sleep during a boost hands charging back (see StartAwayWatch).
        StartAwayWatch();

        // Initial game install scan (large-stack thread — Process.GetProcesses() needs it)
        _ = RunOnLargeStackAsync(ScanForInstalledGames);

        // Game process monitor (configurable, default 2 min — minimum 1 min to avoid spin)
        var intervalMin = Math.Max(1, _settings.GameCheckIntervalMinutes);
        _gameCheckTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMinutes(intervalMin)
        };
        _gameCheckTimer.Tick += (_, _) => _ = RunOnLargeStackAsync(CheckRunningGames);
        _gameCheckTimer.Start();

        // Fast path: boost now starts/stops within seconds of a game taking or losing the screen,
        // instead of waiting out the slow timer.
        _fastGameTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(4)
        };
        _fastGameTimer.Tick += (_, _) => FastForegroundGameCheck();
        _fastGameTimer.Start();

        // A game's boost starts the moment the game starts (Core/GameStartRules.cs); the two timers
        // above stay as the fallback.
        StartGameStartWatcher();

        _log.Info("GameBoosterService", $"Monitoring started (interval: {_settings.GameCheckIntervalMinutes} min)");
    }

    // ── Boost from the game's start (Core/GameStartRules.cs) ──────────────────

    /// <summary>
    /// Listens for Windows' "a process started" event (Win32_ProcessStartTrace, the event Launch
    /// Boost uses too) so a game's boost starts with the game. If Windows refuses it, the window
    /// checks carry on as before, and the log says so once, as an error.
    /// </summary>
    private void StartGameStartWatcher()
    {
        if (_gameStartWatcher != null) return;
        try
        {
            var watcher = new System.Management.ManagementEventWatcher(
                new System.Management.WqlEventQuery("SELECT * FROM Win32_ProcessStartTrace"));
            watcher.EventArrived += OnProcessStartedForGames;
            watcher.Start();
            _gameStartWatcher        = watcher;
            _watchingGameStartsSince = DateTime.UtcNow;
            _log.Info("GameBoosterService", "Watching for games starting, so a boost starts with the game");
        }
        catch (Exception ex)
        {
            _gameStartWatcher        = null;
            _watchingGameStartsSince = null;
            _log.Error("GameBoosterService",
                $"Can't watch for games starting ({ex.Message}), so a boost starts only once a game's window comes up");
        }
    }

    private void StopGameStartWatcher()
    {
        var watcher = _gameStartWatcher;
        _gameStartWatcher        = null;
        _watchingGameStartsSince = null;
        if (watcher == null) return;
        try { watcher.EventArrived -= OnProcessStartedForGames; watcher.Stop(); watcher.Dispose(); }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"Stopping the game start watcher failed: {ex.Message}"); }
    }

    /// <summary>
    /// A process started. When it's a game Game Boost knows (Core/GameStartRules.cs), boost it now,
    /// through the same CheckRunningGames as every other start, so opting out of a game's boost and
    /// every other check still apply. Runs on a WMI thread.
    /// </summary>
    private void OnProcessStartedForGames(object sender, System.Management.EventArrivedEventArgs e)
    {
        try
        {
            if (_exiting) return;
            var props = e.NewEvent.Properties;
            int pid = Convert.ToInt32(props["ProcessID"].Value);
            if (pid <= 4) return;

            // The event's name can be cut short (Windows keeps 15 characters, so
            // "FortniteClient-Win64-Shipping" arrives as "FortniteClient-"): read the real one.
            string? path = RunningApps.ImagePath(pid);
            string  raw  = path != null ? Path.GetFileName(path) : props["ProcessName"].Value?.ToString() ?? "";
            string  name = raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw[..^4] : raw;

            var start = GameStartRules.AtStart(new GameStartFacts(
                Name:             name,
                IsAntiCheat:      IsAntiCheat(name),
                KnownOnlyByTitle: IsKnownOnlyByTitle(name),
                KnownGame:        LooksLikeGame(name)));
            if (start.Action != GameStartAction.StartBoost) return;

            var now = DateTime.UtcNow;
            _gameStartsSeen[pid] = now;
            foreach (var (seenPid, seenAt) in _gameStartsSeen)
                if (now - seenAt > MaxAutoBoostDuration) _gameStartsSeen.TryRemove(seenPid, out _);

            if (!_settings.GameBoosterEnabled) return;   // seen, so the fallback won't call it missed
            var started = new GameMatch(name, IsKnownGame: true, Pid: pid);
            _ = RunOnLargeStackAsync(() => CheckRunningGames(started));
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"Game start check failed: {ex.Message}"); }
    }

    /// <summary>A name that's only a game when its window title says so (javaw: Minecraft and every
    /// other Java app). The window check decides those.</summary>
    private static bool IsKnownOnlyByTitle(string processName)
    {
        foreach (var (name, _) in TitleQualifiedGames)
            if (processName.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>When a process started (UTC), or null when it can't be read.</summary>
    private static DateTime? ProcessStartedUtc(int pid)
    {
        if (pid <= 0) return null;
        try { using var p = Process.GetProcessById(pid); return p.StartTime.ToUniversalTime(); }
        catch { return null; }
    }

    public void UpdateCheckInterval(int minutes)
    {
        if (_gameCheckTimer != null)
            _gameCheckTimer.Interval = TimeSpan.FromMinutes(Math.Max(1, minutes));
    }

    /// <summary>Force an immediate game scan + boost check.</summary>
    public async Task ForceCheckAsync()
    {
        await RunOnLargeStackAsync(ScanForInstalledGames);
        await RunOnLargeStackAsync(CheckRunningGames);
    }

    /// <summary>
    /// Manually activates game boost regardless of game detection.
    /// Auto-disables after 6 hours to prevent leaving services killed indefinitely.
    /// </summary>
    public async Task EnableManualBoostAsync()
    {
        if (!_settings.GameBoosterEnabled) return; // master switch

        // Re-apply the indexer throttle before anything else. The workers doing the actual file
        // crawling are transient, so one application at boost start does not hold for a whole
        // session — see PauseIndexing(reassert).
        if (_boostActive && _indexingPaused && _settings.GameBoosterPauseIndexing)
        {
            try { PauseIndexing(reassert: true); } catch { }
        }
        _manualBoostActive = true;
        _manualBoostStartedAt = DateTime.UtcNow;
        // Turning it back on cancels an opt-out from earlier in this game's session, so auto-boost
        // behaves normally again straight away.
        lock (_lock) _autoBoostSuppressedFor = null;

        if (!_boostActive)
        {
            // ActivateBoost kills services, writes registry, and flushes memory from 200+
            // processes — must NOT run on the UI thread or it will freeze the window.
            Action? postLockAction = await Task.Run(() =>
            {
                // IsKnownGame: false — "Manual Boost" is a label, not a process name.
                lock (_lock) return ActivateBoost(new GameMatch("Manual Boost", IsKnownGame: false));
            }).ConfigureAwait(true); // resume on UI thread for the DispatcherTimer below
            postLockAction?.Invoke();
        }

        // 6-hour auto-off timer — must be created on the UI thread (we're back on it after await)
        _manualBoostTimeoutTimer?.Stop();
        _manualBoostTimeoutTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromHours(6)
        };
        _manualBoostTimeoutTimer.Tick += async (_, _) =>
        {
            _manualBoostTimeoutTimer?.Stop();
            _log.Info("GameBoosterService", "Manual boost auto-disabled after 6 hours");
            await DisableManualBoostAsync();
            ManualBoostTimedOut?.Invoke();
            _tray?.ShowBalloon("Game Boost", "Manual boost auto-disabled after 6 hours.",
                System.Windows.Forms.ToolTipIcon.Info);
        };
        _manualBoostTimeoutTimer.Start();

        _log.Info("GameBoosterService", "Manual boost enabled (auto-off in 6 hours)");
    }

    /// <summary>
    /// Forces a clean deactivation of the boost before a Systema update installs.
    /// Unlike the normal paths, this deactivates regardless of whether a game is still
    /// running — we must restore system state before the installer replaces the exe.
    /// After deactivation, waits up to 8 s so OS service start commands can propagate
    /// (svc.Start() is fire-and-forget at the SCM level; without this pause the installer
    /// could replace DLLs while services are still transitioning to Running).
    /// On return the boost snapshot is deleted and the system is back to pre-boost state.
    /// </summary>
    public async Task DeactivateForUpdateAsync()
    {
        if (!_boostActive) return;

        _log.Info("GameBoosterService", "Pre-update: deactivating game boost before installer launches");

        // Stop the check timer so it cannot try to re-activate while we're restoring
        _gameCheckTimer?.Stop();
        _fastGameTimer?.Stop();
        StopGameStartWatcher();
        _manualBoostActive = false;
        _manualBoostTimeoutTimer?.Stop();
        _manualBoostTimeoutTimer = null;

        // DeactivateBoost() must run off the UI thread (restores services, writes registry)
        Action? postAction = await Task.Run(() =>
        {
            lock (_lock) return DeactivateBoost();
        }).ConfigureAwait(true);
        postAction?.Invoke();

        // Give the OS time for service start commands to take effect.
        // 8 s covers even slow services like WSearch / BITS (typically < 3 s).
        _log.Info("GameBoosterService", "Pre-update: boost deactivated — waiting for services to start");
        await Task.Delay(8_000);
        _log.Info("GameBoosterService", "Pre-update deactivation complete — installer may proceed");
    }

    /// <summary>Manually deactivates boost (also cancels the 6-hour timer).</summary>
    public async Task DisableManualBoostAsync()
    {
        _manualBoostActive = false;
        _manualBoostTimeoutTimer?.Stop();
        _manualBoostTimeoutTimer = null;

        // FindRunningGame calls Process.GetProcesses() and DeactivateBoost restores services —
        // both can block for several seconds, so run off the UI thread.
        if (_boostActive)
        {
            Action? postLockAction = await Task.Run(() =>
            {
                // Turning boost off is an explicit instruction, so honour it even while a game is
                // running. This used to bail out (`if (FindRunningGame() != null) return null;`),
                // which meant the tray toggle silently did nothing during an auto-started session —
                // boost stayed on and the menu flipped back. Remember which game the user opted out
                // of so the monitor doesn't just switch it straight back on a tick later.
                string? running = FindRunningGame()?.Name;
                lock (_lock)
                {
                    _autoBoostSuppressedFor = running;   // null when no game — nothing to suppress
                    return DeactivateBoost();
                }
            }).ConfigureAwait(true);
            postLockAction?.Invoke();
        }

        _log.Info("GameBoosterService", "Manual boost disabled");
    }

    /// <summary>
    /// Enables or disables the game booster master switch.
    /// Immediately deactivates any active boost (including manual) when disabling.
    /// </summary>
    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            // Cancel manual boost timer
            if (_manualBoostActive)
            {
                _manualBoostActive = false;
                _manualBoostTimeoutTimer?.Stop();
                _manualBoostTimeoutTimer = null;
            }
            // Deactivate any running boost
            if (_boostActive)
            {
                Action? postLockAction;
                lock (_lock) postLockAction = DeactivateBoost();
                postLockAction?.Invoke();
            }
        }
        _log.Info("GameBoosterService", $"Game Booster master switch → {(enabled ? "ON" : "OFF")}");
    }

    /// <summary>
    /// Public entry-point for Settings → Reset All Settings to force the VSync-critical
    /// registry repair (SystemResponsiveness normalization) without waiting for the next
    /// startup. Safe to call anytime — no-op unless the value is actually 0.
    /// </summary>
    public void RepairRegistryNow() => RepairVSyncCriticalRegistryValues();

    // ── Game Detection ─────────────────────────────────────────────────────────

    /// <summary>Display name used when anti-cheat proves a game is running but can't name it.</summary>
    private const string UnknownGameName = "Unknown Game (Anti-Cheat detected)";

    /// <summary>
    /// What detection found. <paramref name="IsKnownGame"/> is false for the anti-cheat fallback
    /// and for manual boost, where <paramref name="Name"/> is a label rather than a process — so
    /// nothing downstream has to infer that by reading the string.
    ///
    /// <paramref name="Pid"/> is the exact process that matched (0 when there isn't one). The
    /// boost used to throw this away and re-look-up by name, which was fragile in both directions:
    /// for Minecraft it meant boosting EVERY javaw on the machine including an open IDE, and if
    /// the name lookup came back empty the game was detected and then silently never boosted.
    /// </summary>
    private readonly record struct GameMatch(string Name, bool IsKnownGame, int Pid = 0);

    /// <summary>
    /// "Does this PC have games on it?" — a DIFFERENT question from "is a game running now", and
    /// it feeds something else entirely: ServiceControlService uses it to decide whether the Xbox
    /// and gaming services stay enabled when privacy tweaks run. That is why it survives while the
    /// rest of the old detection machinery is gone.
    ///
    /// Before 0.7.374 it only checked four launcher folders under C:\Program Files, so Game Pass,
    /// Minecraft, the EA app, Ubisoft, GOG, Riot and any Steam library on another drive read as
    /// "no games", and the Xbox services those games sign in with got disabled. It now uses
    /// <see cref="FindGamesSignal"/>, and when games are found it turns back on the Xbox services
    /// Systema itself had disabled for that reason.
    /// </summary>
    public bool ScanForInstalledGames() => ScanForInstalledGames(quick: false);

    private bool ScanForInstalledGames(bool quick)
    {
        string? signal = FindGamesSignal(includeOtherDrives: !quick);
        bool    found  = signal != null;
        bool    changed;
        lock (_gamesScanLock)
        {
            changed = !_gamesScanned || found != _gamesInstalled;
            _gamesInstalled = found;
            _gamesScanned   = true;
            _lastGamesScan  = DateTime.UtcNow;
        }

        if (changed)
        {
            _log.Info("GameBoosterService", found ? $"Games installed: true ({signal})" : "Games installed: false");
            GamesInstalledChanged?.Invoke(found);
        }
        // Not when the user has said they manage the Xbox services themselves (Settings).
        if (found && !_settings.XboxServicesUserOverride)
        {
            // Off the caller's thread: the quick scan can run on the UI thread, and this may fall
            // back to sc.exe. Idempotent, so an overlapping run does nothing twice.
            _ = Task.Run(() =>
            {
                try { _serviceControl.RestoreXboxServicesDisabledForNoGames(); }
                catch (Exception ex) { _log.Warn("GameBoosterService", $"Xbox services fix-up failed: {ex.Message}"); }
            });
        }
        return found;
    }

    // Read before the first scan finishes (Auto Pilot's first check can be), GamesInstalled scans
    // right there instead of answering "no games", which was enough to disable the Xbox services.
    private readonly object _gamesScanLock = new();
    private bool     _gamesInstalled;
    private bool     _gamesScanned;
    private DateTime _lastGamesScan;
    private static readonly TimeSpan GamesRescanInterval = TimeSpan.FromMinutes(30);

    // ── Running Game Detection ─────────────────────────────────────────────────

    private void CheckRunningGames() => CheckRunningGames(startedGame: null);

    /// <param name="startedGame">A game the start watcher just saw start, whose window may not be up
    /// yet (Core/GameStartRules.cs). Null for the timers' checks.</param>
    private void CheckRunningGames(GameMatch? startedGame)
    {
        // A game installed while Systema runs is noticed within half an hour, not at the next
        // start. Ahead of the master switch: the Xbox-services decision needs it either way.
        bool rescanDue;
        lock (_gamesScanLock) rescanDue = DateTime.UtcNow - _lastGamesScan > GamesRescanInterval;
        if (rescanDue) ScanForInstalledGames();

        if (!_settings.GameBoosterEnabled) return; // master switch

        try
        {
            // FindRunningGame runs outside the lock (Process.GetProcesses is expensive),
            // but the shouldActivate/shouldDeactivate decision is made inside the lock
            // to avoid racing with ActivateBoost/DeactivateBoost from concurrent callers.
            GameMatch? detected = FindRunningGame();

            // A game that just started, its window not up yet: boost it now, so its whole load is
            // boosted, instead of when it comes to the front. A game already on screen comes first.
            bool startingNow = false;
            if (detected == null && startedGame is { } justStarted && IsProcessAlive(justStarted.Pid))
            {
                detected    = justStarted;
                startingNow = true;
            }

            // A boost that started with its game: has the game come up on screen yet? It's kept while
            // the game loads, and ends if the game never comes up (Core/GameStartRules.cs).
            bool gaveUp = false;
            if (_waitingForLaunchedGame && _boostActive && !startingNow && _activeMatch is { } launched)
            {
                bool onScreen = detected is { } seen &&
                                (seen.Pid == launched.Pid || seen.Name.Equals(launched.Name, StringComparison.OrdinalIgnoreCase));
                TimeSpan sinceStart;
                lock (_lock) sinceStart = DateTime.UtcNow - _launchedGameStartedAt;
                switch (GameStartRules.Watch(onScreen, sinceStart))
                {
                    case LaunchWatch.CameUp:
                        _waitingForLaunchedGame = false;
                        _log.Info("GameBoosterService",
                            $"{launched.Name} came up on screen {sinceStart.TotalSeconds:F1} s after it started, boosted the whole time");
                        break;
                    case LaunchWatch.NeverCameUp:
                        _waitingForLaunchedGame = false;
                        gaveUp   = true;
                        detected = null;
                        _log.Warn("GameBoosterService",
                            $"{launched.Name} started but hadn't come up on screen after " +
                            $"{GameStartRules.ComeUpWithin.TotalMinutes:0} minutes, so its boost ended");
                        break;
                }
            }

            // SESSION STICKINESS. Detection answers "is a game on screen right now", which is the
            // right question for STARTING a boost and the wrong one for ending it: a fullscreen
            // game minimises the moment you alt-tab, so the honest answer becomes "no game" while
            // the user is very much still playing. Boost would drop, then come back when they
            // tabbed in — churning the power plan, Wi-Fi and battery pause every time.
            //
            // Once a boost is running for a real, named game, the only thing that ends it is that
            // game exiting. The anti-cheat tier in FindRunningGame already covers the alt-tab case
            // for protected titles; this covers everything else.
            if (!gaveUp && detected == null && _boostActive && _activeMatch is { IsKnownGame: true } active
                && IsProcessAlive(active.Pid))
            {
                // ...but "the process is alive" is not the same as "you are still playing". A
                // helper can outlive the game (an Epic overlay renderer kept a boost running for
                // 19 hours after Fortnite closed). The detection fix for that specific process is
                // in NotAGameFragments; this cap is the backstop, so the next mis-detection ends
                // itself instead of waiting to be noticed.
                if (BoostStartedAt is { } startedAt &&
                    DateTime.UtcNow - startedAt > MaxAutoBoostDuration)
                {
                    _log.Warn("GameBoosterService",
                              $"Boost for '{active.Name}' has run {(DateTime.UtcNow - startedAt).TotalHours:0.#}h, " +
                              $"past the {MaxAutoBoostDuration.TotalHours:0}h limit — ending it. The process is " +
                              "still running but this is almost certainly not a live game session.");
                }
                else
                {
                    detected = active;
                }
            }

            string? detectedGame = detected?.Name;

            // Events and tray calls are captured as actions and fired OUTSIDE the lock
            // to prevent deadlocks if UI event handlers call back into this service.
            Action? postLockAction = null;
            lock (_lock)
            {
                // Re-arm the moment the session the user opted out of is over: a different game,
                // or no game at all, means the suppression no longer applies.
                if (_autoBoostSuppressedFor != null &&
                    !string.Equals(detectedGame, _autoBoostSuppressedFor, StringComparison.OrdinalIgnoreCase))
                {
                    _log.Info("GameBoosterService",
                        $"Auto-boost re-armed — '{_autoBoostSuppressedFor}' session ended");
                    _autoBoostSuppressedFor = null;
                }

                bool suppressed = detectedGame != null &&
                    string.Equals(detectedGame, _autoBoostSuppressedFor, StringComparison.OrdinalIgnoreCase);

                bool shouldActivate = detectedGame != null && !_boostActive && !suppressed;
                // Never auto-deactivate while manual boost is on — user controls it explicitly
                bool shouldDeactivate = detectedGame == null && _boostActive && !_manualBoostActive;

                if (shouldActivate)
                {
                    postLockAction = ActivateBoost(detected!.Value);
                    if (_boostActive) NoteHowTheBoostStarted(detected!.Value, startingNow);
                }
                else if (shouldDeactivate)
                    postLockAction = DeactivateBoost();
            }
            postLockAction?.Invoke();
        }
        catch (Exception ex)
        {
            _log.Error("GameBoosterService", "Game check failed", ex);
        }
    }

    /// <summary>
    /// Right after a boost started, under <see cref="_lock"/>. One the start watcher started waits
    /// for its game to come up on screen. One the window checks started is held up against the
    /// watcher (Core/GameStartRules.cs): a game the watcher missed, or saw late, is an error in the
    /// log, so a fallback that keeps catching games shows up in the diagnostic report.
    /// </summary>
    private void NoteHowTheBoostStarted(GameMatch match, bool startedWithTheGame)
    {
        DateTime  now         = DateTime.UtcNow;
        DateTime? gameStarted = ProcessStartedUtc(match.Pid);

        if (startedWithTheGame)
        {
            _waitingForLaunchedGame = true;
            _launchedGameStartedAt  = gameStarted ?? now;
            TimeSpan after = now - _launchedGameStartedAt;
            if (GameStartRules.SeenLate(after))
                _log.Error("GameBoosterService",
                    $"Game Boost was late for {match.Name}: Windows reported it starting {after.TotalSeconds:F0} s after it did, " +
                    "so the boost only started then");
            else
                _log.Info("GameBoosterService",
                    $"Boost started with {match.Name} as it launched, {after.TotalSeconds:F1} s after it started (its window isn't up yet)");
            return;
        }

        if (!match.IsKnownGame || match.Pid <= 0) return;   // a Manual Boost, or a game only its anti-cheat gave away
        var verdict = GameStartRules.AtFallback(new FallbackFacts(
            WatchingSince:    _watchingGameStartsSince,
            SeenStarting:     _gameStartsSeen.ContainsKey(match.Pid),
            GameStarted:      gameStarted,
            BoostStarted:     now,
            KnownOnlyByTitle: IsKnownOnlyByTitle(match.Name)));
        switch (verdict.Verdict)
        {
            case FallbackVerdict.Missed:
                _log.Error("GameBoosterService",
                    $"Game Boost missed {match.Name} starting: the boost began {(now - gameStarted!.Value).TotalSeconds:F0} s " +
                    "after the game started, once its window came up (the fallback caught it)");
                break;
            case FallbackVerdict.Note:
                _log.Info("GameBoosterService", $"Boost for {match.Name} started when its window came up ({verdict.Rule})");
                break;
        }
    }


    /// <summary>
    /// Unreal's "-Shipping" suffix also catches the ENGINE'S OWN helper processes. They are not
    /// games, and they routinely OUTLIVE the game you were playing.
    ///
    /// This is the case that bit: Fortnite was closed, its Epic Online Services overlay renderer
    /// (EOSOverlayRenderer-Win64-Shipping) stayed resident, and because it satisfied both the
    /// suffix match and the "process is still alive" session rule, the boost ran for 19 hours
    /// against something nobody was playing.
    ///
    /// Checked against the SUFFIX match only — the exact-name list above is hand-curated, so a
    /// real game called "…Launcher" would still be honoured if someone added it deliberately.
    /// </summary>
    private static readonly string[] NotAGameFragments =
    {
        "Overlay",      // EOSOverlayRenderer — the 19-hour boost
        "CrashReport",  // CrashReportClient ships with every Unreal title
        "Launcher",
        "Helper",
        "Updater",
        "Installer",
        "Setup",
        "Redist",
        "Benchmark",
        "Editor",       // UnrealEditor — developing a game is not playing one
        "Server",       // dedicated servers — hosting is not playing
    };
    // ── Is this process a game? ──────────────────────────────────────────────
    //
    // Two questions, two methods, and that is the whole matcher:
    //   LooksLikeGame(name)  — name only. Cheap enough for the every-few-seconds poll.
    //   IsGame(process)      — the same check plus a window-title confirmation for the handful
    //                          of names that are ambiguous on their own.
    //
    // It used to be four methods that each answered a slightly different question, and the fast
    // path and the full pass called different combinations of them — which is how a name could be
    // a game to one caller and not the other.

    /// <summary>True when the process NAME alone is enough to call it a game (or a candidate that
    /// needs its title checked — see <see cref="IsGame"/>).</summary>
    private static bool LooksLikeGame(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        if (GameNames.Contains(processName)) return true;

        foreach (var suffix in GameSuffixes)
        {
            if (!processName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;

            // An engine suffix is weak evidence: the engine's own helpers carry it too, and they
            // outlive the game. See NotAGameFragments.
            foreach (var fragment in NotAGameFragments)
                if (processName.Contains(fragment, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        foreach (var (name, _) in TitleQualifiedGames)
            if (processName.Equals(name, StringComparison.OrdinalIgnoreCase)) return true;

        return false;
    }

    /// <summary>
    /// The authoritative check. Same as <see cref="LooksLikeGame"/>, plus the window-title
    /// confirmation for names that are shared with non-games ("javaw" is Minecraft AND every other
    /// Java app, so boosting on the name alone meant an open IDE triggered a boost).
    /// </summary>
    private static bool IsGame(Process proc)
    {
        if (!LooksLikeGame(proc.ProcessName)) return false;

        foreach (var (name, titleFragment) in TitleQualifiedGames)
        {
            if (!proc.ProcessName.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            try { return proc.MainWindowTitle.Contains(titleFragment, StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }
        return true;
    }

    /// <summary>Cheap "is this PID still around?" used to keep a session alive across alt-tab.</summary>
    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    /// <summary>
    /// True when the name looks like a known anti-cheat. Substring, so "EasyAntiCheat_EOS" matches
    /// "EasyAntiCheat" and Vanguard's "vgc" matches wherever it appears.
    /// </summary>
    private static bool IsAntiCheat(string processName)
    {
        foreach (var ac in AntiCheatNames)
            if (processName.Contains(ac, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
    /// <summary>
    /// Cheap foreground check, run every few seconds. The full CheckRunningGames pass calls
    /// Process.GetProcesses() and cannot run at this rate, so it stayed on a 2-minute timer —
    /// which meant boost could arrive two minutes into a match and linger two minutes after it.
    ///
    /// This costs one window handle, one PID and one process name, and only does anything when the
    /// FOREGROUND APP CHANGES, which is the natural trigger for both "a game came up" and "the game
    /// went away". When it sees a transition worth acting on it hands off to the real pass, so all
    /// activation/deactivation logic (and its locking) stays in exactly one place.
    /// </summary>
    private void FastForegroundGameCheck()
    {
        if (!_settings.GameBoosterEnabled) return;

        try
        {
            // A boost that started with its game is waiting for the game to come up on screen:
            // the full check runs every tick (4 s) until it does, or the wait runs out.
            if (_waitingForLaunchedGame)
            {
                _ = RunOnLargeStackAsync(CheckRunningGames);
                return;
            }

            var (fgPid, fgName) = GetForegroundProcess();
            if (fgPid == 0) return;

            if (string.Equals(fgName, _lastForegroundName, StringComparison.OrdinalIgnoreCase))
                return;                                          // nothing changed — stay cheap
            _lastForegroundName = fgName;

            // Title-qualified names (javaw) count as "maybe" here; the full pass reads the window
            // title to decide. Being generous costs one extra full pass, being strict would mean
            // Minecraft waits out the slow timer.
            bool fgIsGame = LooksLikeGame(fgName);

            // A game just came to the front and we're not boosting → confirm on the full pass.
            // Not boosting anything here directly: the suppression list, anti-cheat detection and
            // on-screen checks all live in CheckRunningGames and must not be duplicated.
            if (!_boostActive && fgIsGame)
            {
                _ = RunOnLargeStackAsync(CheckRunningGames);
                return;
            }

            // We're boosting and the user moved to something that isn't the game → let the full
            // pass decide whether the game actually exited (alt-tabbing must NOT drop the boost).
            if (_boostActive && !fgIsGame)
                _ = RunOnLargeStackAsync(CheckRunningGames);
        }
        catch { /* detection must never throw into the timer */ }
    }

    /// <summary>
    /// Answers one question: is a game on screen right now, and what is it called?
    ///
    /// The ordering is deliberate:
    ///   1. the FOREGROUND process, when it is a game — what the user is actually playing
    ///   2. any other on-screen game — a game on a second monitor, or a launcher in front of it
    ///   3. anti-cheat running plus a real app in front — a game we can't name but can still boost
    ///
    /// This used to be a single loop that returned whichever process Windows happened to enumerate
    /// first, with the anti-cheat check nested INSIDE that loop. With Vanguard, EAC or BattlEye
    /// installed, the anti-cheat service usually came first, so a perfectly recognisable game got
    /// reported as "Unknown Game" — and because ActivateBoost decided whether to raise the game's
    /// priority by substring-matching that display name, the main thing the boost does was silently
    /// skipped. <see cref="GameMatch"/> now carries that fact explicitly instead of encoding it in
    /// prose. The anti-cheat scan is also no longer re-run (with a foreground lookup) per process.
    /// </summary>
    private static GameMatch? FindRunningGame()
    {
        try
        {
            var onScreenPids    = GetOnScreenPids();
            var (fgPid, fgName) = GetForegroundProcess();

            // One pass, three buckets. Sorting as we go and deciding afterwards is easier to
            // follow than the old shape, where the decision was smeared across early-returns and
            // conditional assignments inside the loop.
            GameMatch? foreground = null;   // the game you are looking at
            GameMatch? visible    = null;   // a game with a window on screen
            GameMatch? running    = null;   // a game that is open but not showing
            bool antiCheat        = false;  // a known anti-cheat is loaded

            var procs = Process.GetProcesses();
            try
            {
                foreach (var proc in procs)
                {
                    try
                    {
                        // Anti-cheat is usually a windowless service, so it is checked for every
                        // process and never competes with a real game for the answer.
                        if (!antiCheat && IsAntiCheat(proc.ProcessName)) { antiCheat = true; continue; }
                        if (!IsGame(proc)) continue;

                        var match = new GameMatch(proc.ProcessName, IsKnownGame: true, Pid: proc.Id);
                        if (proc.Id == fgPid)                   foreground ??= match;
                        else if (onScreenPids.Contains(proc.Id)) visible   ??= match;
                        else                                     running   ??= match;
                    }
                    catch { }
                }
            }
            finally
            {
                foreach (var proc in procs) { try { proc.Dispose(); } catch { } }
            }

            // The rules, in order, stated once:
            //  1. You are looking at a game.
            //  2. A game is on screen (second monitor, or a launcher in front of it).
            //  3. A game is open but hidden AND its anti-cheat is loaded. A fullscreen game
            //     minimises the moment you alt-tab, so "hidden" is the normal state whenever the
            //     user looks at anything else — including Systema.
            //  4. Anti-cheat is loaded and something GAME-LIKE is in front that we can't name:
            //     it fills its monitor with no title bar (how games run) and isn't a browser,
            //     player, slideshow or launcher. This used to accept ANY app but Explorer, and
            //     several anti-cheats stay loaded with no game open (PunkBuster and FACEIT start
            //     with Windows, Vanguard stays after a match), so plain browsing got a full boost:
            //     Wi-Fi and Bluetooth off, charging paused, notifications silenced, for hours.
            if (foreground != null) return foreground;
            if (visible    != null) return visible;
            if (antiCheat && running != null) return running;
            if (antiCheat && fgPid != 0 && IsGameLikeForeground(fgName))
                return new GameMatch(UnknownGameName, IsKnownGame: false);
        }
        catch { }
        return null;
    }

    // ── On-screen / minimized detection ────────────────────────────────────────
    // Same window-state method Task Sleep uses (EnumWindows + IsWindowVisible + IsIconic) —
    // these are standard, ubiquitous user32 calls already present in the binary, so adding
    // them here introduces no new API surface.
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();

    /// <summary>PIDs that own at least one visible, non-minimized top-level window — i.e. apps
    /// actually on screen. Same EnumWindows + IsWindowVisible + IsIconic approach as Task Sleep.</summary>
    private static HashSet<int> GetOnScreenPids()
    {
        var pids = new HashSet<int>();
        try
        {
            EnumWindows((hWnd, _) =>
            {
                try
                {
                    if (IsWindowVisible(hWnd) && !IsIconic(hWnd))
                    {
                        GetWindowThreadProcessId(hWnd, out uint wpid);
                        if (wpid != 0) pids.Add((int)wpid);
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"GetOnScreenPids failed: {ex.Message}"); }
        return pids;
    }

    /// <summary>
    /// The PID and process name of whatever owns the foreground window, or (0, "") if that can't
    /// be determined. One helper for what used to be three near-identical copies of this same
    /// GetForegroundWindow → GetWindowThreadProcessId → GetProcessById dance.
    /// The old version also leaked a Process handle per call by never disposing it.
    /// </summary>
    private static (int Pid, string Name) GetForegroundProcess()
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return (0, "");
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return (0, "");
            using var proc = Process.GetProcessById((int)pid);
            return ((int)pid, proc.ProcessName);
        }
        catch { return (0, ""); }
    }

    // ── "Is what's in front a game?" (the anti-cheat rule) ─────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct WinRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public WinRect rcMonitor; public WinRect rcWork; public uint dwFlags; }

    [DllImport("user32.dll")] private static extern bool   GetWindowRect(IntPtr hWnd, out WinRect rect);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool   GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern bool   IsZoomed(IntPtr hWnd);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);
    private const int  GWL_STYLE                = -16;
    private const long WS_CAPTION               = 0x00C00000L;
    private const uint MONITOR_DEFAULTTONEAREST = 2;

    /// <summary>True when a window rectangle covers its whole monitor.</summary>
    internal static bool CoversMonitor(int left, int top, int right, int bottom,
                                       int monLeft, int monTop, int monRight, int monBottom) =>
        left <= monLeft && top <= monTop && right >= monRight && bottom >= monBottom;

    /// <summary>
    /// The window in front looks like a game being played: it covers its whole monitor (exclusive
    /// or borderless full screen), it isn't an ordinary window maximized, it has no title bar, and
    /// it isn't one of <see cref="GameProcesses.NotGamesInFront"/>. Pure, so the rule is testable.
    /// </summary>
    internal static bool LooksLikeGameWindow(bool coversMonitor, bool maximized, bool hasCaption, string processName) =>
        coversMonitor && !maximized && !hasCaption && !GameProcesses.NotGamesInFront.Contains(processName);

    private static bool IsGameLikeForeground(string processName)
    {
        try
        {
            IntPtr hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var w)) return false;
            IntPtr mon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (mon == IntPtr.Zero || !GetMonitorInfo(mon, ref mi)) return false;

            bool covers  = CoversMonitor(w.Left, w.Top, w.Right, w.Bottom,
                                         mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
            long style   = GetWindowLongPtr(hwnd, GWL_STYLE).ToInt64();
            bool caption = (style & WS_CAPTION) == WS_CAPTION;
            return LooksLikeGameWindow(covers, IsZoomed(hwnd), caption, processName);
        }
        catch { return false; }
    }

    /// <summary>
    /// For Launch Boost and the nap engine: true when a process name is a known game or
    /// anti-cheat. Systema must never change a game process (changing a protected game's
    /// priority is what anti-cheat reads as tampering: Fortnite, BeamNG and Roblox closed over
    /// it), so both ask this first. Names that are only a game with the right window title
    /// ("javaw" is Minecraft and every other Java app) don't count on the name alone.
    /// </summary>
    internal static bool IsGameOrAntiCheatName(string processName)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        if (IsAntiCheat(processName)) return true;
        if (!LooksLikeGame(processName)) return false;
        foreach (var (name, _) in TitleQualifiedGames)
            if (processName.Equals(name, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    // ── Who the boost's RAM trim leaves alone ──────────────────────────────────

    /// <summary>What the RAM trim rules know about one process.</summary>
    internal sealed record TrimFacts(
        int Pid,
        string Name,
        /// <summary>The boosted game's PID: 0 for a Manual Boost.</summary>
        int GamePid,
        /// <summary>The boosted game's name: "Manual Boost", or "Unknown Game" when anti-cheat
        /// found a game it can't name.</summary>
        string GameName,
        /// <summary>Whoever owns the window in front.</summary>
        int ForegroundPid,
        /// <summary>Its executable path. A lookup, so only the last rule reads it.</summary>
        Lazy<string?> ImagePath);

    private sealed record TrimRule(string Name, Func<TrimFacts, bool> Skips);

    /// <summary>
    /// The processes the boost's RAM trim never touches. FIRST MATCH WINS, and anything no rule
    /// names is trimmed. Systema never changes a game process (see ActivateBoost): EmptyWorkingSet
    /// on a protected game is what anti-cheat can read as tampering, and a game pushed out of memory
    /// stutters while it pages back in. The trim used to skip only a process with the boosted game's
    /// name, so a Manual Boost, or a game anti-cheat found but couldn't name ("Unknown Game"), had
    /// the game itself trimmed.
    /// </summary>
    private static readonly TrimRule[] TrimSkipRules =
    {
        new("System process",                       f => f.Pid <= 4),
        new("The game being boosted",               f => (f.GamePid > 0 && f.Pid == f.GamePid)
                                                       || f.Name.Equals(f.GameName, StringComparison.OrdinalIgnoreCase)),
        // A Manual Boost, or an unnamed game anti-cheat found: the game is what's in front.
        new("The app in front",                     f => f.ForegroundPid > 0 && f.Pid == f.ForegroundPid),
        // Trimming dwm makes the compositor page from disk and breaks NVIDIA MPO / Independent Flip
        // for the whole desktop: the tearing the boost is meant to prevent.
        new("Display, audio or graphics driver",    f => VsyncCriticalProcessNames.Contains(f.Name)),
        // Running next to the game on purpose. Trimmed at every game start, voice chat crackled and
        // a recording or stream dropped frames while they paged back in (audit #53). Browsers and
        // the like are still trimmed: that's what the trim is for.
        new("Voice chat, streaming or recording",   f => PlayedAlongsideNames.Contains(f.Name)),
        // Anti-cheat drivers can kill Systema with an AccessViolation for touching their process,
        // or flag it as a threat.
        new("A game or its anti-cheat",             f => IsGameOrAntiCheatName(f.Name)),
        // Everything a game brings along, by its install: a library folder, or a Store package that
        // ships as a game (0.7.396). The Store copy of Roblox runs RobloxCrashHandler next to the
        // player, which no name list knows; only the website copy's folder was on the list.
        new("Installed in a game library",          f => GameProcesses.IsGameInstall(f.ImagePath.Value)),
    };

    /// <summary>
    /// Apps people run alongside a game on purpose: voice chat, streaming and recording. The boost's
    /// RAM trim leaves them alone (process names, any case).
    /// </summary>
    internal static readonly HashSet<string> PlayedAlongsideNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Voice chat
        "Discord", "DiscordPTB", "DiscordCanary", "DiscordDevelopment", "Vesktop",
        "TeamSpeak", "ts3client_win64", "ts3client_win32", "mumble", "Guilded",
        // Streaming and recording
        "obs64", "obs32", "obs", "Streamlabs OBS", "Streamlabs Desktop",
        "XSplit.Core", "Medal", "MedalEncoder",
        "NVIDIA Share",                       // GeForce Experience / NVIDIA app overlay and recording
        "AMDRSServ",                          // AMD Software's recording (ReLive)
        "bcastdvr",                           // Windows' Game Bar recording
    };

    /// <summary>The trim rule names, in order (pinned by NeverTouchGamesTests).</summary>
    internal static IEnumerable<string> TrimSkipRuleNames => TrimSkipRules.Select(r => r.Name);

    /// <summary>Why the RAM trim leaves this process alone, or null to trim it.</summary>
    internal static string? TrimSkipReason(TrimFacts f)
    {
        foreach (var rule in TrimSkipRules)
            if (rule.Skips(f)) return rule.Name;
        return null;
    }

    // ── Raise game priority (on by default, warned) ───────────────────────────

    private readonly GamePriorityService _gamePriority = new();
    private static bool _basePriorityPrivilegeEnabled;

    /// <summary>
    /// "Raise game priority": asks Core/GamePriorityRules.cs whether to, then raises the real game
    /// process(es). A second pass 20 s later picks up processes the game starts while it loads, and
    /// GamePriorityService's keeper holds them at High until the boost ends.
    /// </summary>
    private void RaiseGamePriority(GameMatch match, string gameName)
    {
        var decision = GamePriorityRules.DecideSession(new GamePrioritySessionFacts(
            OptionOn: _settings.GameBoosterRaiseGamePriority,
            GamePid:  match.IsKnownGame ? match.Pid : 0));
        if (!decision.Raise)
        {
            if (_settings.GameBoosterRaiseGamePriority)
                _log.Info("GameBoosterService", $"Raise game priority: nothing raised for {gameName} ({decision.Rule}).");
            return;
        }

        // Disk (I/O) priority High needs "Increase scheduling priority" switched on in our own token.
        // Admins have it, but it's off until asked for: without it Windows refuses with 0xC0000061
        // (privilege not held), seen when testing the call on the dev PC. Once per run.
        if (!_basePriorityPrivilegeEnabled)
        {
            _basePriorityPrivilegeEnabled = EnablePrivilege("SeIncreaseBasePriorityPrivilege");
            if (!_basePriorityPrivilegeEnabled)
                _log.Warn("GameBoosterService", "Raise game priority: Windows didn't grant 'Increase scheduling priority', so disk priority may stay Normal.");
        }

        try { _gamePriority.BeginSession(); _gamePriority.Raise(match.Pid, gameName); }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"Raise game priority failed: {ex.Message}"); }

        int pid = match.Pid;
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(20));
            try
            {
                // Same session and still on: anything new the game started while it loaded.
                if (_boostActive && _activeMatch?.Pid == pid && _settings.GameBoosterRaiseGamePriority)
                    _gamePriority.Raise(pid, gameName);
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"Raise game priority (second pass) failed: {ex.Message}"); }
        });
    }

    // ── Boost Activation ──────────────────────────────────────────────────────

    /// <summary>
    /// Activates game boost. Must be called inside <see cref="_lock"/>.
    /// Returns an <see cref="Action"/> containing UI event and tray notifications that must be
    /// invoked AFTER releasing the lock to prevent deadlocks with UI event handlers.
    /// </summary>
    private Action? ActivateBoost(GameMatch match)
    {
        // Systema is on its way out (EndBoostForExit). A game still on screen must not start a
        // boost that nothing would be left to end.
        if (_exiting) return null;

        // Applying a boost is the busiest second of Systema's life and it lands while a game is
        // launching. Ghost Mode has us at Idle priority, which stretched this to nine seconds and
        // starved the UI heartbeat into a false crash report. Take Normal priority for the duration.
        using var priority = _tray?.BorrowNormalPriority();

        string gameName = match.Name;
        _activeMatch     = match;
        _boostedRealGame = match.IsKnownGame;
        _boostActive   = true;
        // Announce the session before applying anything, so other features stand down for its
        // whole duration rather than from whenever the first setting happened to land.
        BoostedGameRegistry.SessionActive = true;
        BoostStartedAt = DateTime.UtcNow;
        ActiveGameName = gameName;
        _killedServices.Clear();

        _log.Info("GameBoosterService", $"Boost activated for: {gameName}");

        // Service pausing removed (2026-06): modern Windows handles game prioritisation
        // (Game Mode + the scheduler), so stopping background services during boost is
        // unnecessary and disruptive. The boost now only adjusts priority, GPU, and power.
        // _killedServices stays empty; the restore/recovery paths below are kept so any
        // services paused by an OLDER Systema build still get restored on upgrade.
        CrashGuard.Mark($"Game Boost active for {gameName} (background services are no longer paused)");

        // THE GAME PROCESS IS ONLY CHANGED BY "RAISE GAME PRIORITY", AN OPT-IN (OFF BY DEFAULT).
        //
        // v0.7.281 raised every game's CPU, I/O, GPU and memory priority and it was actively
        // harmful: anti-cheat treats external manipulation of a protected game as tampering.
        // Fortnite (EAC), BeamNG and Roblox all force-closed, so 0.7.282 took it out. The user
        // asked for it back on 2026-11-29 as an option the Game Booster page warns about, aimed at
        // the real game process(es) only, never a launcher or anti-cheat (GamePriorityService,
        // Core/GamePriorityRules.cs). Everything else a boost does is SYSTEM-level (power plan,
        // indexing, network, notifications) and leaves the game alone.
        //
        // Process Lasso's ProBalance exclusion stays: it changes Lasso's own configuration, not
        // the game process.
        if (match.IsKnownGame)
        {
            _boostedProcessName = $"{gameName}.exe";
            if (_processLasso.IsInstalled())
                _processLasso.ExcludeFromProBalance(_boostedProcessName);
        }

        // WAL (write-ahead log) pattern: read all pre-boost originals into _saved* fields
        // BEFORE making any system changes, then persist them to disk immediately.
        // If the PC crashes or power-cuts anywhere during ApplyBoostOptions, the next
        // Systema startup finds boost_state.json and fully restores all settings — even
        // if the crash happened on the very first Apply call.
        ReadBoostOriginals();
        PersistBoostState();

        // Apply new boost options (memory, notifications, power plan)
        ApplyBoostOptions(gameName);

        // "Raise game priority" (on by default): only when it's on and the game's process is known.
        RaiseGamePriority(match, gameName);

        // All risky operations complete — clear the crash sentinel so a normal GC pause
        // during the boost session doesn't trigger a false crash report.
        CrashGuard.Clear();

        // Return UI/tray notifications as an action to fire outside the lock.
        // Firing events inside a lock risks deadlock if any UI handler calls back into this service.
        var capturedGameName = gameName;
        return () =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(() => BoostActivated?.Invoke(capturedGameName));
            else
                BoostActivated?.Invoke(capturedGameName);
            _tray?.SetTooltip($"Systema: boosting {capturedGameName}");
            _tray?.ShowBalloon("Game Boost Active",
                // Service pausing was removed in June 2026; the old wording claimed something
                // that no longer happens.
                $"Boosting {capturedGameName}. Everything goes back to normal when you quit.",
                System.Windows.Forms.ToolTipIcon.Info);
        };
    }

    /// <summary>
    /// Deactivates game boost. Must be called inside <see cref="_lock"/>.
    /// Returns an <see cref="Action"/> containing UI event and tray notifications that must be
    /// invoked AFTER releasing the lock to prevent deadlocks with UI event handlers.
    /// </summary>
    private Action? DeactivateBoost()
    {
        // Same reasoning as ActivateBoost: restoring the power plan, the Dell charge thresholds
        // and the network settings is real work that shouldn't crawl at Idle priority.
        using var priority = _tray?.BorrowNormalPriority();

        // Put back whatever "Raise game priority" changed on the game (nothing when it's off).
        try { _gamePriority.Restore(); }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"Putting the game's priority back failed: {ex.Message}"); }

        if (_boostedProcessName != null && _processLasso.IsInstalled())
        {
            _processLasso.RemoveProBalanceExclusion(_boostedProcessName);
            _boostedProcessName = null;
        }

        _boostedRealGame = false;
        _activeMatch   = null;
        _waitingForLaunchedGame = false;
        _boostActive   = false;
        BoostedGameRegistry.SessionActive = false;
        ActiveGameName = null;
        BoostStartedAt = null;

        // Restore new boost options before restoring services
        RestoreBoostOptions();

        // The plan is back to what it was when the boost started. If you plugged in or unplugged
        // since, the battery mode decides again now (VisualViewModel, PowerSourceRules).
        BoostedGameRegistry.HoldsPowerPlan = false;
        BoostedGameRegistry.RaiseSessionEnded();

        _log.Info("GameBoosterService", "Game session ended — restoring services");

        foreach (var svcName in _killedServices)
        {
            try
            {
                using var svc = new ServiceController(svcName);
                svc.Refresh();
                if (svc.Status == ServiceControllerStatus.Stopped)
                {
                    svc.Start();
                    _log.Info("GameBoosterService", $"Restored service: {svcName}");
                }
            }
            catch (Exception ex)
            {
                if (!ex.Message.Contains("was not found"))
                    _log.Warn("GameBoosterService", $"Could not restore {svcName}: {ex.Message}");
            }
        }
        _killedServices.Clear();

        // Clean deactivation — delete the persisted snapshot so next startup
        // doesn't try to restore again.
        ClearPersistedBoostState();

        CrashGuard.Clear();

        // Return UI/tray notifications as an action to fire outside the lock.
        return () =>
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                dispatcher.BeginInvoke(() => BoostDeactivated?.Invoke());
            else
                BoostDeactivated?.Invoke();
            _tray?.SetTooltip("Systema");
            // Boosts haven't paused services in a long time; this said "Services restored" anyway.
            _tray?.ShowBalloon("Game Boost ended", "Everything Game Boost changed is back to normal.", System.Windows.Forms.ToolTipIcon.Info);
        };
    }

    /// <summary>
    /// Polls service status in a flat loop rather than calling WaitForStatus,
    /// which uses kernel waits that can exhaust stack space on threadpool threads.
    /// </summary>
    private static void PollForStatus(ServiceController svc, ServiceControllerStatus target, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            svc.Refresh();
            if (svc.Status == target) return;
            Thread.Sleep(200);
        }
    }

    // ── Process Priority Boost ─────────────────────────────────────────────────

    /// <summary>
    /// Raises everything Windows lets us raise on the game itself.
    /// <paramref name="pid"/> is the process detection actually matched; it is used in preference
    /// to a name lookup, which both over-reaches (every javaw on the machine, IDE included) and
    /// can come back empty and leave a detected game unboosted.
    /// </summary>
    // ── New Boost Options ─────────────────────────────────────────────────────

    private void ApplyBoostOptions(string gameName)
    {
        // –1. Prevent system sleep — applied first so it covers the entire boost window,
        //     including any early exit if the game crashes right after launch.
        if (_settings.GameBoosterPreventSleep) ApplyPreventSleep();

        // –0.5. Pause battery charging on supported laptops. Vendor BIOS hook (Dell /
        //       Lenovo today). Snapshot the original mode so we can restore on a clean
        //       deactivation OR on next launch after a crash. Cheap WMI calls — runs
        //       inline. If the user opted in but the device isn't supported, this is a
        //       no-op.
        if (_settings.GameBoosterPauseCharging) ApplyBatteryPause();

        // 0. New network / system options (applied before the heavy RAM trim)
        if (_settings.GameBoosterDisableGameBar)   ApplyGameBarDisable();
        if (_settings.GameBoosterGpuProfile)       ApplyMultimediaProfile();
        if (_settings.GameBoosterPauseIndexing)    PauseIndexing();
        if (_settings.GameBoosterDisableNagle)          ApplyDisableNagle();
        if (_settings.GameBoosterFlushDns)              FlushDns();
        if (_settings.GameBoosterNicPowerSaving)        ApplyNicPowerSaving();
        // Wi-Fi and Bluetooth are switched here, in order, not on fire-and-forget workers. The
        // workers were there so a slow driver couldn't stall a timer tick, but every boost now
        // starts on a worker already (CheckRunningGames, EnableManualBoostAsync). Running them
        // inline is what lets each one be written to the crash-recovery file BEFORE it goes off
        // (see ApplyDisableWifi). Recorded afterwards, from a worker, a crash or power loss in
        // between left the radio off for good, and a boost that ended within seconds restored
        // before the worker had switched it off, leaving it off after the game.
        if (_settings.GameBoosterDisableWifiOnEthernet) ApplyDisableWifi();
        if (_settings.GameBoosterDisableBluetooth)      ApplyDisableBluetooth();

        // 1. Trim RAM from background processes: remove each one's working-set floor, then
        //    flush its pages to the standby list, where Windows hands them to the game the moment
        //    it asks. (No standby purge after it: see the note above GetAvailableRamMb.)
        //
        // VSYNC: we EXCLUDE dwm.exe, audiodg.exe, svchost.exe, and GPU vendor user-mode
        // processes. Trimming dwm's working set forces the compositor to page from disk
        // and breaks NVIDIA MPO / Independent Flip for the whole desktop — causing the
        // very tearing this Game Booster is trying to prevent. The list mirrors
        // MemoryService.VsyncCriticalProcessNames; keep them in sync.
        //
        // Only when memory is short (Core/MemoryTrimRules.cs, 0.7.398): with plenty free, Windows
        // already gives the game what it asks for, and the trim only made every app page back in.
        int memoryInUse = GetMemoryInUsePercent();
        var trimWhen    = MemoryTrimRules.Decide(new MemoryTrimFacts(memoryInUse, MemoryTrimRules.GameStartTrimAbovePercent));
        if (_settings.GameBoosterFreeMemory && !trimWhen.Trim)
            _log.Info("GameBoosterService",
                $"Memory not trimmed for {gameName}: {memoryInUse}% of memory is in use, and it only trims above " +
                $"{MemoryTrimRules.GameStartTrimAbovePercent}% ({trimWhen.Rule})");
        if (_settings.GameBoosterFreeMemory && trimWhen.Trim)
        {
            try
            {
                // Before/after measurement — without this we previously logged
                // "Trimmed N processes" but had no idea whether anything was
                // actually freed. Matches MemoryService.FreeRam's reporting so
                // diagnostic logs are directly comparable.
                long beforeAvailMb = GetAvailableRamMb();

                // Who is left alone is decided by TrimSkipRules, never here.
                int gamePid = _activeMatch?.Pid ?? 0;
                int fgPid   = GetForegroundProcess().Pid;
                var procs = Process.GetProcesses();
                int trimmed = 0, skipped = 0;
                foreach (var proc in procs)
                {
                    try
                    {
                        int pid = proc.Id;
                        var facts = new TrimFacts(pid, proc.ProcessName, gamePid, gameName, fgPid,
                                                  new Lazy<string?>(() => RunningApps.ImagePath(pid)));
                        if (TrimSkipReason(facts) != null)
                        {
                            skipped++;
                            continue;
                        }
                        // Open with the rights EmptyWorkingSet + SetProcessWorkingSetSize
                        // BOTH require: PROCESS_QUERY_INFORMATION | PROCESS_SET_QUOTA.
                        // The old code used PROCESS_SET_INFORMATION alone, which made
                        // every EmptyWorkingSet call return false with ERROR_ACCESS_DENIED
                        // — the loop counter still incremented and the log claimed
                        // success, but Task Manager showed zero RAM actually freed.
                        IntPtr h = OpenProcess(PROCESS_TRIM_WORKING_SET, false, proc.Id);
                        if (h == IntPtr.Zero) continue;
                        try
                        {
                            // Remove the working-set floor so the OS can trim to zero pages,
                            // then immediately flush remaining pages to the standby list.
                            SetProcessWorkingSetSize(h, (IntPtr)(-1), (IntPtr)(-1));
                            EmptyWorkingSet(h);
                            trimmed++;
                        }
                        finally { CloseHandle(h); }
                    }
                    catch { }
                    finally { try { proc.Dispose(); } catch { } }
                }

                // Brief pause so Windows reclaims the trimmed pages before we re-sample,
                // matching MemoryService.FreeRam (which sleeps 500ms for the same reason).
                System.Threading.Thread.Sleep(500);
                long afterAvailMb = GetAvailableRamMb();
                long freedMb      = Math.Max(0, afterAvailMb - beforeAvailMb);

                _log.Info("GameBoosterService",
                    $"Freed ~{freedMb:N0} MB by trimming {trimmed} background processes for {gameName}, with {memoryInUse}% of memory in use (left {skipped} alone: the game, the app in front, other games and anti-cheat, display and audio)");
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"FreeMemory failed: {ex.Message}"); }
        }

        // 3. Suppress notifications (disable toast notifications) — only if they're currently ON.
        //    If the user already had them off, we must not restore to ON when the boost ends.
        if (_settings.GameBoosterSuppressNotifications)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(NotificationKey, writable: true)
                             ?? Registry.CurrentUser.CreateSubKey(NotificationKey, writable: true);
                if (key != null)
                {
                    var currentValue = key.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") as int?;
                    // null = key absent = notifications ON by default; 1 = explicitly ON; 0 = already OFF
                    bool alreadyOff = currentValue.HasValue && currentValue.Value == 0;
                    if (!alreadyOff)
                    {
                        _savedNotificationsEnabled = currentValue ?? 1; // treat missing-key as ON
                        key.SetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", 0, RegistryValueKind.DWord);
                        _log.Info("GameBoosterService", "Notifications suppressed");
                    }
                    else
                    {
                        _savedNotificationsEnabled = null; // already off — nothing to restore
                        _log.Info("GameBoosterService", "Notifications already off — skipping suppress");
                    }
                }
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"SuppressNotifications failed: {ex.Message}"); }
        }

        // 4. Search-indexing pause removed (2026-06): Systema no longer stops the WSearch
        // service during boost — not needed on modern Windows. The restore path below is
        // kept so a session paused by an older build still gets WSearch back.
        _searchIndexingWasRunning = false;

        // 5. Switch to High Performance power plan
        if (_settings.GameBoosterHighPerfPowerPlan)
        {
            try
            {
                // Save current active scheme
                var getActive = new System.Diagnostics.ProcessStartInfo("powercfg", "/getactivescheme")
                {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
                };
                using var getProc = System.Diagnostics.Process.Start(getActive);
                if (getProc == null)
                {
                    _log.Warn("GameBoosterService", "powercfg /getactivescheme failed to start — skipping power plan switch");
                }
                else
                {
                    string? output = getProc.StandardOutput.ReadToEnd();
                    getProc.WaitForExit();
                    // Output: "Power Scheme GUID: 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c  (High performance)"
                    if (output != null)
                    {
                        var match = System.Text.RegularExpressions.Regex.Match(
                            output, @"GUID:\s+([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})");
                        if (match.Success) _savedPowerPlanGuid = match.Groups[1].Value;
                    }

                    // Switch to High Performance
                    var set = new System.Diagnostics.ProcessStartInfo(
                        "powercfg", $"/setactive {HighPerfPlanGuid}")
                    {
                        UseShellExecute = false, CreateNoWindow = true
                    };
                    System.Diagnostics.Process.Start(set)?.WaitForExit();
                    // The boost holds the plan now: plugging in or unplugging waits for it to end.
                    BoostedGameRegistry.HoldsPowerPlan = true;
                    _log.Info("GameBoosterService", $"Switched to High Performance power plan (was: {_savedPowerPlanGuid ?? "unknown"})");
                }
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"HighPerfPowerPlan failed: {ex.Message}"); }
        }

        // Save the crash-recovery file again now that everything is applied. The first save ran
        // before any change, so it can't hold what applying learned: the original Dell charge mode
        // read by the pause, and every value the Nagle and NIC steps actually changed.
        PersistBoostState();
    }

    private void RestoreBoostOptions()
    {
        // –1. Remove sleep prevention first — system is free to sleep again immediately
        //     once the boost ends, regardless of how long the other restores take.
        RestorePreventSleep();

        // –0.5. Resume battery charging if we paused it. Always best-effort; never
        //       throws even if the snapshot is null or the vendor hook is gone. (If the user was
        //       away it's already resumed; writing the same original again is harmless.)
        _chargingResumedForAway = false;
        RestoreBatteryPause();

        // 0. Restore new options (order: reverse of apply)
        RestoreBluetooth();
        RestoreWifi();
        RestoreNicPowerSaving();
        RestoreNagle();
        RestoreMultimediaProfile();
        ResumeIndexing();   // always best-effort — no-op if we didn't pause it
        if (_savedAppCaptureEnabled.HasValue || _savedGameDvrEnabled.HasValue) RestoreGameBarDvr();

        // 1. Restore notifications — only if we actually suppressed them (were ON before boost)
        if (_savedNotificationsEnabled.HasValue)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(NotificationKey, writable: true);
                if (key != null)
                    key.SetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", _savedNotificationsEnabled.Value, RegistryValueKind.DWord);
                _log.Info("GameBoosterService", "Notifications restored");
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"RestoreNotifications failed: {ex.Message}"); }
            finally { _savedNotificationsEnabled = null; }
        }

        // 2. Restore Search Indexing — only if it was running before boost
        if (_searchIndexingWasRunning)
        {
            try
            {
                // Set back to Auto start
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SYSTEM\CurrentControlSet\Services\WSearch", true);
                key?.SetValue("Start", 2, RegistryValueKind.DWord);
                // Start the service
                using var svc = new ServiceController("WSearch");
                if (svc.Status == ServiceControllerStatus.Stopped)
                {
                    svc.Start();
                    // On the way out there's no time to wait: the Start type above is what counts.
                    if (!_exiting)
                        try { svc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(8)); } catch { }
                }
                _log.Info("GameBoosterService", "Search indexing restored after boost");
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"RestoreSearchIndexing failed: {ex.Message}"); }
            finally { _searchIndexingWasRunning = false; }
        }

        // 3. Restore power plan
        if (_savedPowerPlanGuid != null)
        {
            try
            {
                var restore = new System.Diagnostics.ProcessStartInfo(
                    "powercfg", $"/setactive {_savedPowerPlanGuid}")
                {
                    UseShellExecute = false, CreateNoWindow = true
                };
                System.Diagnostics.Process.Start(restore)?.WaitForExit();
                _log.Info("GameBoosterService", $"Power plan restored to {_savedPowerPlanGuid}");
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"RestorePowerPlan failed: {ex.Message}"); }
            finally { _savedPowerPlanGuid = null; }
        }
    }

    // ── Crash-recovery: persist / clear / recover ─────────────────────────────

    /// <summary>
    /// Reads every pre-boost system value into the corresponding _saved* field WITHOUT
    /// modifying anything.  Called immediately before <see cref="PersistBoostState"/>
    /// so the on-disk snapshot is written before any system changes are made
    /// (write-ahead log pattern).  If the PC crashes mid-apply the snapshot already
    /// contains all originals and <see cref="RecoverBoostStateFromCrash"/> can restore them.
    /// </summary>
    private void ReadBoostOriginals()
    {
        // ── Game Bar / DVR ────────────────────────────────────────────────────
        if (_settings.GameBoosterDisableGameBar)
        {
            try
            {
                using var dvrKey = Registry.CurrentUser.OpenSubKey(GameDvrKey);
                if (dvrKey != null)
                {
                    var cur = dvrKey.GetValue("AppCaptureEnabled");
                    _savedAppCaptureEnabled = cur is int i ? i : 1;
                }
            }
            catch { }
            try
            {
                using var cfgKey = Registry.CurrentUser.OpenSubKey(GameConfigKey);
                if (cfgKey != null)
                {
                    var cur = cfgKey.GetValue("GameDVR_Enabled");
                    _savedGameDvrEnabled = cur is int i ? i : 1;
                }
            }
            catch { }
        }

        // ── Multimedia System Profile (SystemResponsiveness + Games sub-key) ──
        if (_settings.GameBoosterGpuProfile)
        {
            try
            {
                using var profKey = Registry.LocalMachine.OpenSubKey(MmProfileKey);
                if (profKey != null)
                {
                    var cur = profKey.GetValue("SystemResponsiveness");
                    _savedSystemResponsiveness = cur is int i ? i : 20;
                }
            }
            catch { }
            try
            {
                using var gamesKey = Registry.LocalMachine.OpenSubKey(MmGamesKey);
                if (gamesKey != null)
                {
                    var curPri           = gamesKey.GetValue("Priority");
                    _savedMmPriority         = curPri is int ip ? ip : 2;
                    _savedSchedulingCategory = gamesKey.GetValue("Scheduling Category") as string ?? "Medium";
                    _savedSfIoPriority       = gamesKey.GetValue("SFIO Priority")       as string ?? "Normal";
                }
            }
            catch { }
        }

        // ── Nagle — read per-adapter TCP values without writing ───────────────
        if (_settings.GameBoosterDisableNagle)
        {
            var restore = new List<(string, string, object?)>();
            try
            {
                using var ifacesKey = Registry.LocalMachine.OpenSubKey(TcpipIfacesKey);
                if (ifacesKey != null)
                {
                    foreach (var guid in ifacesKey.GetSubKeyNames())
                    {
                        var path = $@"{TcpipIfacesKey}\{guid}";
                        try
                        {
                            using var iKey = Registry.LocalMachine.OpenSubKey(path);
                            if (iKey == null) continue;
                            var savedAck   = iKey.GetValue("TcpAckFrequency");
                            var savedDelay = iKey.GetValue("TCPNoDelay");
                            // ApplyDisableNagle writes this one too, so it must be in the snapshot
                            // or a crash mid-boost leaves it at 0 for good.
                            var savedTicks = iKey.GetValue("TcpDelAckTicks");
                            restore.Add((path, "TcpAckFrequency", savedAck));
                            restore.Add((path, "TCPNoDelay",      savedDelay));
                            restore.Add((path, "TcpDelAckTicks",  savedTicks));
                        }
                        catch { }
                    }
                }
            }
            catch { }
            _nagleRestore = restore;
        }

        // ── NIC power saving — read per-adapter PnPCapabilities without writing
        if (_settings.GameBoosterNicPowerSaving)
        {
            var restore = new List<(string, string, object?)>();
            try
            {
                using var nicClass = Registry.LocalMachine.OpenSubKey(NicClassKey);
                if (nicClass != null)
                {
                    foreach (var subName in nicClass.GetSubKeyNames())
                    {
                        if (!int.TryParse(subName, out _)) continue;
                        var path = $@"{NicClassKey}\{subName}";
                        try
                        {
                            using var adapterKey = Registry.LocalMachine.OpenSubKey(path);
                            if (adapterKey == null) continue;
                            if (adapterKey.GetValue("NetCfgInstanceId") == null) continue;
                            var savedVal = adapterKey.GetValue("PnPCapabilities");
                            restore.Add((path, "PnPCapabilities", savedVal));
                        }
                        catch { }
                    }
                }
            }
            catch { }
            _nicPowerRestore = restore;
        }

        // ── Notifications ─────────────────────────────────────────────────────
        if (_settings.GameBoosterSuppressNotifications)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(NotificationKey);
                // If key absent, Windows default is notifications ON — treat as 1
                var cur = key?.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") as int?;
                bool alreadyOff = cur.HasValue && cur.Value == 0;
                _savedNotificationsEnabled = alreadyOff ? (int?)null : (cur ?? 1);
            }
            catch { }
        }

        // ── Windows Search service ────────────────────────────────────────────
        // No longer tracked — Systema doesn't stop WSearch during boost, so there's
        // nothing to restore. (Recovery from an older build's snapshot still works.)
        _searchIndexingWasRunning = false;

        // ── Active power plan GUID ────────────────────────────────────────────
        if (_settings.GameBoosterHighPerfPowerPlan)
        {
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo("powercfg", "/getactivescheme")
                {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
                };
                using var ps = System.Diagnostics.Process.Start(psi);
                if (ps != null)
                {
                    string output = ps.StandardOutput.ReadToEnd();
                    ps.WaitForExit(3000);
                    var match = System.Text.RegularExpressions.Regex.Match(
                        output,
                        @"GUID:\s+([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})");
                    if (match.Success) _savedPowerPlanGuid = match.Groups[1].Value;
                }
            }
            catch { }
        }

        // Wi-Fi / Bluetooth: nothing to pre-read. Each one is written to the snapshot by its own
        // Apply method just BEFORE it switches the radio off (and taken back out if the switch
        // fails), so a crash at any point still turns it back on.
        _wifiRadioDisabled      = false;
        _bluetoothRadioDisabled = false;
        _chargingResumedForAway = false;

        // ── Battery pause: capture the vendor mode BEFORE any WMI write so the
        //    snapshot persisted to disk contains the original. We set WasPaused=true
        //    as an "intent to restore" flag — even if the actual WMI write later
        //    fails or crashes mid-call, RecoverBoostStateFromCrash will set the
        //    vendor mode back to OriginalMode on next launch. Restoring to the
        //    same value is a no-op if pause never actually happened — safe.
        if (_settings.GameBoosterPauseCharging)
        {
            try
            {
                var support = _batteryPause.DetectSupport();
                if (support == BatteryPauseSupport.Supported)
                {
                    _batteryPauseSnapshot = new BatteryPauseSnapshot
                    {
                        Method       = _batteryPause.ActiveMethodName,
                        Vendor       = _batteryPause.Vendor,
                        OriginalMode = _batteryPause.GetCurrentVendorMode(),
                        WasPaused    = true,
                    };
                }
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"BatteryPause pre-read: {ex.Message}"); }
        }
    }

    /// <summary>
    /// Writes all pre-boost original values to disk so they survive a crash.
    /// Called immediately after <see cref="ReadBoostOriginals"/> and BEFORE
    /// <see cref="ApplyBoostOptions"/> — write-ahead log pattern.
    /// </summary>
    private void PersistBoostState()
    {
        try
        {
            var snapshot = new BoostStateSnapshot
            {
                GameName                 = ActiveGameName,
                KilledServices           = new List<string>(_killedServices),
                NotificationsEnabled     = _savedNotificationsEnabled,
                PowerPlanGuid            = _savedPowerPlanGuid,
                SearchIndexingWasRunning = _searchIndexingWasRunning,
                AppCaptureEnabled        = _savedAppCaptureEnabled,
                GameDvrEnabled           = _savedGameDvrEnabled,
                SystemResponsiveness     = _savedSystemResponsiveness,
                MmPriority               = _savedMmPriority,
                SchedulingCategory       = _savedSchedulingCategory,
                SfIoPriority             = _savedSfIoPriority,
                WifiRadioDisabled        = _wifiRadioDisabled,
                BluetoothRadioDisabled   = _bluetoothRadioDisabled,
                BatteryPauseMethod       = _batteryPauseSnapshot?.Method,
                BatteryPauseVendor       = _batteryPauseSnapshot?.Vendor,
                BatteryPauseOriginalMode = _batteryPauseSnapshot?.OriginalMode,
                BatteryPauseWasActive    = _batteryPauseSnapshot?.WasPaused == true,
            };

            if (_nagleRestore != null)
                snapshot.NagleRestore = _nagleRestore
                    .Select(r => new RegistryRestoreEntry { Path = r.path, Name = r.name, Val = r.val is int i ? i : null })
                    .ToList();

            if (_nicPowerRestore != null)
                snapshot.NicPowerRestore = _nicPowerRestore
                    .Select(r => new RegistryRestoreEntry { Path = r.path, Name = r.name, Val = r.val is int i ? i : null })
                    .ToList();

            Directory.CreateDirectory(BoostStateDir);
            var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true });
            // Atomic write: temp file then rename to prevent corruption on crash mid-write
            var tmp = BoostStatePath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, BoostStatePath, overwrite: true);
            _log.Info("GameBoosterService", "Boost state persisted to disk for crash recovery");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"PersistBoostState failed: {ex.Message}"); }
    }

    /// <summary>
    /// Deletes the persisted boost state file — called after a clean deactivation.
    /// </summary>
    private void ClearPersistedBoostState()
    {
        try { if (File.Exists(BoostStatePath)) File.Delete(BoostStatePath); }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"ClearPersistedBoostState failed: {ex.Message}"); }
    }

    /// <summary>
    /// Called once at startup. If a boost_state.json file exists, the previous session
    /// crashed mid-boost. Load the saved originals and run the normal restore logic so
    /// services, registry, power plan, etc. are returned to their pre-boost values.
    /// </summary>
    private void RecoverBoostStateFromCrash()
    {
        try
        {
            if (!File.Exists(BoostStatePath)) return;

            var json = File.ReadAllText(BoostStatePath);
            var snap = JsonSerializer.Deserialize<BoostStateSnapshot>(json);
            if (snap == null)
            {
                ClearPersistedBoostState();
                return;
            }

            _log.Warn("GameBoosterService",
                $"Crash recovery: previous boost for '{snap.GameName}' was active when Systema exited — restoring original settings now");

            // Load saved originals into the in-memory fields
            _killedServices.Clear();
            if (snap.KilledServices != null) _killedServices.AddRange(snap.KilledServices);
            _savedNotificationsEnabled  = snap.NotificationsEnabled;
            _savedPowerPlanGuid         = snap.PowerPlanGuid;
            _searchIndexingWasRunning   = snap.SearchIndexingWasRunning;
            _savedAppCaptureEnabled     = snap.AppCaptureEnabled;
            _savedGameDvrEnabled        = snap.GameDvrEnabled;
            _savedSystemResponsiveness  = snap.SystemResponsiveness;
            _savedMmPriority            = snap.MmPriority;
            _savedSchedulingCategory    = snap.SchedulingCategory;
            _savedSfIoPriority          = snap.SfIoPriority;
            _wifiRadioDisabled          = snap.WifiRadioDisabled;
            _bluetoothRadioDisabled     = snap.BluetoothRadioDisabled;
            _batteryPauseSnapshot       = snap.BatteryPauseWasActive
                ? new BatteryPauseSnapshot
                {
                    Method       = snap.BatteryPauseMethod,
                    Vendor       = snap.BatteryPauseVendor,
                    OriginalMode = snap.BatteryPauseOriginalMode,
                    WasPaused    = true,
                }
                : null;

            if (snap.NagleRestore != null)
                _nagleRestore = snap.NagleRestore
                    .Select(r => (r.Path, r.Name, (object?)(r.Val.HasValue ? r.Val.Value : null)))
                    .ToList();

            if (snap.NicPowerRestore != null)
                _nicPowerRestore = snap.NicPowerRestore
                    .Select(r => (r.Path, r.Name, (object?)(r.Val.HasValue ? r.Val.Value : null)))
                    .ToList();

            // Run normal restore — RestoreBoostOptions handles all registry/settings,
            // then restore killed services
            RestoreBoostOptions();

            foreach (var svcName in _killedServices)
            {
                try
                {
                    using var svc = new ServiceController(svcName);
                    svc.Refresh();
                    if (svc.Status == ServiceControllerStatus.Stopped)
                    {
                        svc.Start();
                        _log.Info("GameBoosterService", $"Crash recovery: restored service {svcName}");
                    }
                }
                catch (Exception ex)
                {
                    if (!ex.Message.Contains("was not found"))
                        _log.Warn("GameBoosterService", $"Crash recovery: could not restore {svcName}: {ex.Message}");
                }
            }
            _killedServices.Clear();

            ClearPersistedBoostState();
            _log.Info("GameBoosterService", "Crash recovery complete — all boost settings restored");
        }
        catch (Exception ex)
        {
            _log.Warn("GameBoosterService", $"RecoverBoostStateFromCrash failed: {ex.Message}");
            // Delete corrupt file so it doesn't block every startup
            ClearPersistedBoostState();
        }
    }

    // ── New Boost Helpers ─────────────────────────────────────────────────────

    // ·· Game Bar & DVR ························································

    private void ApplyGameBarDisable()
    {
        try
        {
            using var dvrKey = Registry.CurrentUser.OpenSubKey(GameDvrKey, writable: true);
            if (dvrKey != null)
            {
                var cur = dvrKey.GetValue("AppCaptureEnabled");
                _savedAppCaptureEnabled = cur is int i ? i : 1;
                if (_savedAppCaptureEnabled != 0)
                    dvrKey.SetValue("AppCaptureEnabled", 0, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"GameDVR key: {ex.Message}"); }

        try
        {
            using var cfgKey = Registry.CurrentUser.OpenSubKey(GameConfigKey, writable: true)
                            ?? Registry.CurrentUser.CreateSubKey(GameConfigKey);
            if (cfgKey != null)
            {
                var cur = cfgKey.GetValue("GameDVR_Enabled");
                _savedGameDvrEnabled = cur is int i ? i : 1;
                if (_savedGameDvrEnabled != 0)
                    cfgKey.SetValue("GameDVR_Enabled", 0, RegistryValueKind.DWord);
            }
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"GameConfigStore key: {ex.Message}"); }

        _log.Info("GameBoosterService", "Game Bar & DVR disabled");
    }

    private void RestoreGameBarDvr()
    {
        try
        {
            if (_savedAppCaptureEnabled.HasValue)
            {
                using var dvrKey = Registry.CurrentUser.OpenSubKey(GameDvrKey, writable: true);
                dvrKey?.SetValue("AppCaptureEnabled", _savedAppCaptureEnabled.Value, RegistryValueKind.DWord);
                _savedAppCaptureEnabled = null;
            }
        }
        catch { }

        try
        {
            if (_savedGameDvrEnabled.HasValue)
            {
                using var cfgKey = Registry.CurrentUser.OpenSubKey(GameConfigKey, writable: true);
                cfgKey?.SetValue("GameDVR_Enabled", _savedGameDvrEnabled.Value, RegistryValueKind.DWord);
                _savedGameDvrEnabled = null;
            }
        }
        catch { }

        _log.Info("GameBoosterService", "Game Bar & DVR restored");
    }

    // ·· GPU / Multimedia System Profile ·······································

    /// <summary>
    /// Legacy startup check for SystemResponsiveness. Older Systema builds wrote
    /// SystemResponsiveness=0 as a "gamer tweak" which, on older Windows builds, starved
    /// MMCSS priority boost for DWM and broke NVIDIA MPO / Independent Flip.
    /// <para>
    /// This NO LONGER force-heals the value. Per the user (2026-06-11) newer Windows
    /// builds no longer regress, and 0 is now an explicit, opt-in System Tweak
    /// (System Tweaks → Maximum System Responsiveness). So when we find an existing 0 we
    /// ADOPT it as the user's preference instead of overwriting it — honouring the
    /// "reflect the current Windows value, never change it on launch" requirement. The
    /// user restores the Windows default (20) any time from that toggle.
    /// </para>
    /// </summary>
    private void RepairVSyncCriticalRegistryValues()
    {
        try
        {
            using var profKey = Registry.LocalMachine.OpenSubKey(MmProfileKey, writable: false);
            if (profKey == null) return;

            var cur = profKey.GetValue("SystemResponsiveness");
            // 0 (older versions; Windows treats it as 20) or 10 (the fastest it allows, 0.7.393).
            if (cur is int i && (i == 0 || i == SystemStabilityService.SystemResponsivenessFastest) && !_settings.MaxResponsivenessEnabled)
            {
                // Adopt the existing value as the user's choice; stop auto-healing it.
                _settings.MaxResponsivenessEnabled = true;
                _log.Info("GameBoosterService",
                    $"SystemResponsiveness={i} detected — adopted as user preference; System Tweaks now owns this value (no longer auto-healed to 20)");
            }
        }
        catch (Exception ex)
        {
            _log.Warn("GameBoosterService", $"RepairVSyncCriticalRegistryValues: {ex.Message}");
        }
    }

    private void ApplyMultimediaProfile()
    {
        try
        {
            // VSYNC WARNING: SystemResponsiveness is deliberately NOT modified.
            // Setting HKLM\...\Multimedia\SystemProfile\SystemResponsiveness to 0
            // (a popular "gamer tweak") gives games 100 % of CPU quanta but
            // STARVES MMCSS's priority boost for the DWM render/compositor threads.
            // DWM misses its 60/144/240 Hz presentation deadlines and NVIDIA MPO /
            // Independent Flip falls back to composed mode, causing hard tearing on
            // every window — including the foreground game. The Windows default
            // (20) gives DWM the non-multimedia headroom it needs to keep flip
            // queues consistent. Leave it alone.
            _savedSystemResponsiveness = null;

            // Games task sub-key — raise scheduling priority and GPU/SFIO priority
            // for the MMCSS "Games" category specifically. This only affects threads
            // that opt in via AvSetMmThreadCharacteristics("Games", ...) — it does
            // NOT displace DWM (which uses the "Window Manager" category), so it is
            // VSync-safe.
            // CreateSubKey (not OpenSubKey) — the Tasks\Games key doesn't exist on every system,
            // and OpenSubKey returned null there, silently skipping the whole tweak ("doesn't set").
            using var gamesKey = Registry.LocalMachine.CreateSubKey(MmGamesKey, writable: true);
            if (gamesKey != null)
            {
                // Capture the TRUE originals ONCE and PERSIST them, so restore works even after a
                // crash/restart and a second apply never mistakes the boosted values for originals.
                // -1 / "" mean the value did not exist before boost → delete it on restore.
                if (!_settings.MmProfileSavedActive)
                {
                    _settings.MmProfileSavedPriority      = gamesKey.GetValue("Priority") is int ip ? ip : -1;
                    _settings.MmProfileSavedSchedCategory = gamesKey.GetValue("Scheduling Category") as string ?? "";
                    _settings.MmProfileSavedSfioPriority  = gamesKey.GetValue("SFIO Priority")       as string ?? "";
                    _settings.MmProfileSavedActive        = true;
                }

                gamesKey.SetValue("Priority",            6,      RegistryValueKind.DWord);
                gamesKey.SetValue("Scheduling Category", "High", RegistryValueKind.String);
                gamesKey.SetValue("SFIO Priority",       "High", RegistryValueKind.String);
            }

            _log.Info("GameBoosterService", "Multimedia system profile tuned for gaming (SystemResponsiveness preserved — VSync safety)");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"ApplyMultimediaProfile: {ex.Message}"); }
    }

    private void RestoreMultimediaProfile()
    {
        try
        {
            // Legacy VSync heal: older builds set SystemResponsiveness=0 (which starved
            // MMCSS priority boost for DWM on older Windows — see ApplyMultimediaProfile).
            // We only normalize a stray 0 back to the Windows default (20) when the user
            // has NOT opted into Maximum System Responsiveness via System Tweaks. If they
            // have, their deliberate 0 is preserved — it's now a supported, user-owned
            // tweak, not something to clamp on every game-boost exit.
            if (!_settings.MaxResponsivenessEnabled)
            {
                try
                {
                    using var profKey = Registry.LocalMachine.OpenSubKey(MmProfileKey, writable: true);
                    if (profKey != null)
                    {
                        var cur = profKey.GetValue("SystemResponsiveness");
                        if (cur is int i && i == 0)
                        {
                            profKey.SetValue("SystemResponsiveness", 20, RegistryValueKind.DWord);
                            _log.Info("GameBoosterService", "SystemResponsiveness was 0 — normalized to 20 to restore MMCSS/DWM boost (VSync repair)");
                        }
                    }
                }
                catch { /* best-effort — never fail restore over this */ }
            }
            _savedSystemResponsiveness = null; // current code never sets this; kept for back-compat

            // Restore the MMCSS "Games" values from the PERSISTED originals, so it undoes
            // correctly even if Systema was killed mid-boost (the in-memory copy would be lost).
            if (_settings.MmProfileSavedActive)
            {
                using var gamesKey = Registry.LocalMachine.OpenSubKey(MmGamesKey, writable: true);
                if (gamesKey != null)
                {
                    if (_settings.MmProfileSavedPriority >= 0)
                        gamesKey.SetValue("Priority", _settings.MmProfileSavedPriority, RegistryValueKind.DWord);
                    else gamesKey.DeleteValue("Priority", throwOnMissingValue: false);

                    if (!string.IsNullOrEmpty(_settings.MmProfileSavedSchedCategory))
                        gamesKey.SetValue("Scheduling Category", _settings.MmProfileSavedSchedCategory, RegistryValueKind.String);
                    else gamesKey.DeleteValue("Scheduling Category", throwOnMissingValue: false);

                    if (!string.IsNullOrEmpty(_settings.MmProfileSavedSfioPriority))
                        gamesKey.SetValue("SFIO Priority", _settings.MmProfileSavedSfioPriority, RegistryValueKind.String);
                    else gamesKey.DeleteValue("SFIO Priority", throwOnMissingValue: false);
                }
                _settings.MmProfileSavedActive = false;
                _savedMmPriority = null;
                _savedSchedulingCategory = null;
                _savedSfIoPriority = null;
            }

            _log.Info("GameBoosterService", "Multimedia system profile restored");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"RestoreMultimediaProfile: {ex.Message}"); }
    }

    // ·· Pause / resume Windows Search indexing ································
    // Pauses indexing while a game is boosting by SUSPENDING the SearchIndexer process — the
    // WSearch service stays running (it's a pause, not a stop), so search keeps working and the
    // indexer simply halts crawling until resumed. Crash-safe: ResumeIndexing is also called on
    // startup, so a boost cut short by a crash never leaves the indexer suspended.
    [DllImport("ntdll.dll")] private static extern uint NtSuspendProcess(IntPtr hProcess);
    [DllImport("ntdll.dll")] private static extern uint NtResumeProcess(IntPtr hProcess);
    private const uint PROCESS_SUSPEND_RESUME = 0x0800;
    private bool _indexingPaused;

    // ── Search indexing: THROTTLE it, never freeze it ────────────────────────
    //
    // This used to call NtSuspendProcess on SearchIndexer.exe. That is a freeze, not a pause, and
    // SearchIndexer hosts the Windows Search RPC and COM endpoints. Any app making a SYNCHRONOUS
    // call into Windows Search — the Shell property system, a file picker, a screen-source picker
    // fetching shell thumbnails — did not get a slow answer, it got NO answer until the boost
    // ended. Reported live: Spotify stopped working and Discord screen share would not start
    // whenever a boost was running.
    //
    // Throttling instead gets the same benefit without the hazard: at Idle priority with very low
    // I/O and EcoQoS on, the indexer makes effectively no progress while a game has the machine,
    // but it stays responsive and answers callers immediately. Indexing is disk-bound, so the I/O
    // priority is doing most of the work here.
    //
    // (Windows does expose a real pause — ISearchCatalogManager::PauseCatalog — but it is COM
    // interop for the same practical result, and a paused catalog still has to be resumed by us.
    // Throttling degrades gracefully: if Systema dies mid-boost the worst case is an indexer
    // running at Idle until it next restarts, rather than one left frozen or paused forever.)

    private const int IoPriorityVeryLow = 0;

    // SearchIndexer.exe is the service host, but the actual crawling — opening every file and
    // running IFilters over its contents — happens in SearchProtocolHost.exe and SearchFilterHost.exe,
    // which it spawns as children. Throttling only the parent leaves the process doing nearly all of
    // the disk reads running at full speed, which is the I/O a game is competing with.
    //
    // SearchHost.exe is deliberately NOT here. That is the Start menu's search box, not indexing;
    // slowing it down would make Start feel broken for no gain.
    //
    // The workers are transient (spawned and torn down constantly), so only the long-lived
    // SearchIndexer has its original values captured. Workers are restored to Normal, which is
    // what they are always started at.
    private static readonly string[] IndexerProcessNames =
        { "SearchIndexer", "SearchProtocolHost", "SearchFilterHost" };

    private static IEnumerable<Process> IndexerProcesses()
    {
        foreach (string name in IndexerProcessNames)
        {
            Process[] found;
            try { found = Process.GetProcessesByName(name); } catch { continue; }
            foreach (var p in found) yield return p;
        }
    }

    /// <param name="reassert">
    /// Re-apply to processes that appeared since the boost started. SearchProtocolHost and
    /// SearchFilterHost are spawned and torn down constantly while a crawl runs. A child inherits
    /// its parent's Idle CPU class and EcoQoS state, but NOT its I/O or memory priority, so a
    /// worker that appears mid-boost would do its disk reads at full priority for the rest of the
    /// session. Skips capturing originals (already captured) and stays quiet unless it finds drift.
    /// </param>
    private void PauseIndexing(bool reassert = false)
    {
        if (_indexingPaused && !reassert) return;
        try
        {
            EnsureDebugPrivilege();   // SearchIndexer runs as SYSTEM — needed or the open is denied
            bool any = false, drift = false;
            string readBack = "";
            foreach (var p in IndexerProcesses())
            {
                try
                {
                    // Remember what it was so a restore puts back the real value, not a guess.
                    // Only for the long-lived host; the workers come and go and are always Normal.
                    bool isHost = p.ProcessName.Equals("SearchIndexer", StringComparison.OrdinalIgnoreCase);
                    if (isHost && !reassert) { try { _indexerOriginalPriority ??= p.PriorityClass; } catch { } }

                    // Only worth logging a re-assert that actually corrected something.
                    try { if (p.PriorityClass != ProcessPriorityClass.Idle) drift = true; } catch { }

                    try { p.PriorityClass = ProcessPriorityClass.Idle; any = true; } catch { }

                    IntPtr h = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION,
                                           false, p.Id);
                    if (h != IntPtr.Zero)
                    {
                        try
                        {
                            if (isHost && !reassert)
                            {
                                _indexerOriginalMemory ??= GetProcessMemoryPriority(h);

                                int wasIo = -1;
                                if (NtQueryInformationProcess(h, ProcessIoPriority, ref wasIo,
                                                              sizeof(int), IntPtr.Zero) == 0 && wasIo >= 0)
                                    _indexerOriginalIo ??= wasIo;
                            }

                            int io = IoPriorityVeryLow;
                            NtSetInformationProcess(h, ProcessIoPriority, ref io, sizeof(int));
                            SetProcessMemoryPriority(h, MemoryPriorityLow);
                            SetProcessEcoQoS(h, on: true);

                            // Read it straight back off the live process so the log states what the
                            // OS actually accepted, not what we asked for.
                            try { p.Refresh(); } catch { }
                            readBack += (readBack.Length > 0 ? " | " : "") + p.ProcessName + " " + DescribeIndexerState(p, h);
                            any = true;
                        }
                        finally { CloseHandle(h); }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
            if (any)
            {
                _indexingPaused = true;
                if (!reassert)
                    _log.Info("GameBoosterService", "Search indexing throttled, verified live: " + readBack);
                else if (drift)
                    _log.Info("GameBoosterService",
                              "Search indexing re-throttled (new indexer worker appeared): " + readBack);
            }
            else if (reassert) { /* nothing running to throttle; not an error */ }
            else
            {
                _log.Warn("GameBoosterService",
                          "Search indexing NOT throttled — could not open SearchIndexer (it runs as SYSTEM; " +
                          "Systema must be elevated)");
            }
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"PauseIndexing failed: {ex.Message}"); }
    }

    private void ResumeIndexing()
    {
        try
        {
            EnsureDebugPrivilege();
            foreach (var p in IndexerProcesses())
            {
                try
                {
                    bool isHost = p.ProcessName.Equals("SearchIndexer", StringComparison.OrdinalIgnoreCase);
                    try
                    {
                        p.PriorityClass = isHost ? (_indexerOriginalPriority ?? ProcessPriorityClass.Normal)
                                                 : ProcessPriorityClass.Normal;
                    }
                    catch { }

                    IntPtr h = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION,
                                           false, p.Id);
                    if (h != IntPtr.Zero)
                    {
                        try
                        {
                            int io = isHost ? (_indexerOriginalIo ?? IoPriorityNormal) : IoPriorityNormal;
                            NtSetInformationProcess(h, ProcessIoPriority, ref io, sizeof(int));
                            SetProcessMemoryPriority(h, isHost ? (_indexerOriginalMemory ?? MemoryPriorityNormal)
                                                              : MemoryPriorityNormal);
                            SetProcessEcoQoS(h, on: false);
                        }
                        finally { CloseHandle(h); }
                    }

                    // Belt and braces: older builds SUSPENDED the indexer. If one of those was
                    // killed mid-boost the process is still frozen, and only a resume frees it.
                    IntPtr hr = OpenProcess(PROCESS_SUSPEND_RESUME, false, p.Id);
                    if (hr != IntPtr.Zero) { try { NtResumeProcess(hr); } finally { CloseHandle(hr); } }
                }
                catch { }
                finally { p.Dispose(); }
            }
            if (_indexingPaused) _log.Info("GameBoosterService", "Search indexing restored");
            _indexingPaused = false;
            _indexerOriginalPriority = null;
            _indexerOriginalMemory   = null;
            _indexerOriginalIo       = null;
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"ResumeIndexing failed: {ex.Message}"); }
    }

    /// <summary>Turns EcoQoS (efficiency mode) on or off for an already-open process handle.</summary>
    private static void SetProcessEcoQoS(IntPtr handle, bool on)
    {
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE
            {
                Version     = 1,
                ControlMask = on ? 0x1u : 0u,   // PROCESS_POWER_THROTTLING_EXECUTION_SPEED
                StateMask   = on ? 0x1u : 0u,
            };
            SetProcessInformation(handle, 4 /* ProcessPowerThrottling */, ref state,
                                  (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE { public uint Version, ControlMask, StateMask; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess, int informationClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);

    private const int ProcessIoPriority = 33;
    private ProcessPriorityClass? _indexerOriginalPriority;

    /// <summary>
    /// The indexer's I/O priority before we touched it. Captured rather than assumed: Windows runs
    /// Search as a background service, so restoring a hardcoded Normal could leave it doing MORE
    /// disk I/O after a boost than it did before one, which is the opposite of the point.
    /// </summary>
    private int? _indexerOriginalIo;

    /// <summary>
    /// Lowers or restores a process's PAGE priority. Indexing walks huge numbers of files and
    /// fills the standby list with pages nobody else wants; at low page priority those pages are
    /// the first evicted under pressure, so the game keeps the RAM instead of the indexer's cache.
    /// </summary>
    private static void SetProcessMemoryPriority(IntPtr handle, uint priority)
    {
        try
        {
            var info = new MEMORY_PRIORITY_INFORMATION { MemoryPriority = priority };
            SetProcessInformation(handle, ProcessMemoryPriorityClass, ref info,
                                  (uint)Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>());
        }
        catch { }
    }

    private static uint? GetProcessMemoryPriority(IntPtr handle)
    {
        try
        {
            var info = new MEMORY_PRIORITY_INFORMATION();
            return GetProcessInformation(handle, ProcessMemoryPriorityClass, ref info,
                                         (uint)Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>())
                ? info.MemoryPriority : null;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_PRIORITY_INFORMATION { public uint MemoryPriority; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess, int informationClass, ref MEMORY_PRIORITY_INFORMATION info, uint size);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(
        IntPtr hProcess, int informationClass, ref MEMORY_PRIORITY_INFORMATION info, uint size);

    private const int  ProcessMemoryPriorityClass = 0;   // PROCESS_INFORMATION_CLASS
    private const uint MemoryPriorityLow    = 2;
    private const uint MemoryPriorityNormal = 5;
    private uint? _indexerOriginalMemory;

    /// <summary>
    /// Reads back what actually stuck and returns it for the log. Claiming "throttled" without
    /// checking is how the I/O priority silently did nothing for weeks — the call was made, the
    /// status was discarded, and the log said success either way.
    /// </summary>
    private static string DescribeIndexerState(Process proc, IntPtr handle)
    {
        string cpu = "?";
        try { cpu = proc.PriorityClass.ToString(); } catch { }

        int io = -1;
        try { NtQueryInformationProcess(handle, ProcessIoPriority, ref io, sizeof(int), IntPtr.Zero); } catch { }
        string ioName = io switch { 0 => "VeryLow", 1 => "Low", 2 => "Normal", 3 => "High", _ => "?" };

        string mem = GetProcessMemoryPriority(handle) switch
        {
            1 => "VeryLow", 2 => "Low", 3 => "Medium", 4 => "BelowNormal", 5 => "Normal", _ => "?"
        };

        string eco = "?";
        try
        {
            var state = new PROCESS_POWER_THROTTLING_STATE { Version = 1 };
            if (GetProcessInformation(handle, ProcessPowerThrottlingClass, ref state,
                                      (uint)Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>()))
                eco = (state.StateMask & 0x1) != 0 ? "on" : "off";
        }
        catch { }

        return $"CPU={cpu} IO={ioName} RAM={mem} EcoQoS={eco}";
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr handle, int infoClass, ref int info, int length, IntPtr returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessInformation(
        IntPtr hProcess, int informationClass, ref PROCESS_POWER_THROTTLING_STATE info, uint size);

    private const int ProcessPowerThrottlingClass = 4;

    // ·· Sleep Prevention ······················································
    //
    // This used to be a bare SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED).
    // Two things were wrong with it, and together they meant the toggle did nothing at all:
    //
    //   1. The execution state is per-THREAD, and Windows clears it when the thread that set
    //      it exits. ApplyBoostOptions runs on a RunOnLargeStackAsync worker, which is a brand
    //      new Thread that finishes moments later, so the flag died with it every time.
    //   2. It only ever asked for ES_SYSTEM_REQUIRED. The toggle promises to stop the SCREEN
    //      sleeping or locking, which needs the display request as well.
    //
    // Power requests are the modern replacement and fix both: they are scoped to a HANDLE the
    // process holds rather than to a thread, so thread churn cannot drop them. They also show
    // up in `powercfg /requests`, which means this is verifiable from outside Systema instead
    // of being taken on trust.

    private IntPtr _powerRequest = IntPtr.Zero;

    private const int PowerRequestDisplayRequired = 0;
    private const int PowerRequestSystemRequired  = 1;
    private const int PowerRequestContextSimpleString = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct REASON_CONTEXT
    {
        public uint   Version;
        public uint   Flags;
        public IntPtr SimpleReasonString;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref REASON_CONTEXT context);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr powerRequest, int requestType);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr powerRequest, int requestType);

    private void ApplyPreventSleep()
    {
        if (_sleepPrevented) return;

        IntPtr reason = IntPtr.Zero;
        try
        {
            // The reason string is what `powercfg /requests` prints back, so make it say
            // which app is holding the machine awake and why.
            reason = Marshal.StringToHGlobalUni("Systema: game boost active");
            var ctx = new REASON_CONTEXT
            {
                Version            = 0,
                Flags              = PowerRequestContextSimpleString,
                SimpleReasonString = reason,
            };

            _powerRequest = PowerCreateRequest(ref ctx);
            if (_powerRequest != IntPtr.Zero && _powerRequest != new IntPtr(-1))
            {
                bool sys  = PowerSetRequest(_powerRequest, PowerRequestSystemRequired);
                bool disp = PowerSetRequest(_powerRequest, PowerRequestDisplayRequired);
                if (sys || disp)
                {
                    _sleepPrevented = true;
                    _log.Info("GameBoosterService",
                              $"Sleep prevention active (system={sys} display={disp}) — visible in powercfg /requests");
                    return;
                }

                // Created but neither request took: drop the handle rather than leak it.
                CloseHandle(_powerRequest);
                _powerRequest = IntPtr.Zero;
            }
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"Power request failed: {ex.Message}"); }
        finally { if (reason != IntPtr.Zero) Marshal.FreeHGlobal(reason); }

        // Fallback for anything that refuses the power request. The UI thread lives for the
        // whole app, so unlike a worker thread it can actually hold an execution state.
        try
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null)
            {
                dispatcher.Invoke(() =>
                    SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED));
                _sleepPrevented = true;
                _log.Info("GameBoosterService", "Sleep prevention active (execution state on the UI thread)");
            }
            else
            {
                _log.Warn("GameBoosterService", "Sleep prevention UNAVAILABLE — no power request and no dispatcher");
            }
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"Sleep prevention failed: {ex.Message}"); }
    }

    private void RestorePreventSleep()
    {
        if (!_sleepPrevented) return;

        try
        {
            if (_powerRequest != IntPtr.Zero)
            {
                PowerClearRequest(_powerRequest, PowerRequestSystemRequired);
                PowerClearRequest(_powerRequest, PowerRequestDisplayRequired);
                CloseHandle(_powerRequest);
                _powerRequest = IntPtr.Zero;
            }
            else if (!_exiting)
            {
                // Clear on the same thread that set it, or the call does nothing. Not while exiting:
                // EndBoostForExit restores on a worker while the UI thread waits for it, so this
                // Invoke would deadlock, and the execution state ends with the process anyway.
                System.Windows.Application.Current?.Dispatcher.Invoke(
                    () => SetThreadExecutionState(ES_CONTINUOUS));
            }
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"RestorePreventSleep failed: {ex.Message}"); }

        _sleepPrevented = false;
        _log.Info("GameBoosterService", "Sleep prevention cleared — normal sleep timeouts restored");
    }

    // ·· Battery Pause ·························································

    /// <summary>
    /// Asks the laptop's vendor BIOS hook (Dell / Lenovo) to pause battery
    /// charging while the boost is active. The pre-pause vendor mode is
    /// captured into _batteryPauseSnapshot so PersistBoostState can write
    /// it to disk for crash recovery.
    /// </summary>
    private void ApplyBatteryPause()
    {
        try
        {
            // Detect lazily — first call may probe WMI for ~50ms.
            var support = _batteryPause.DetectSupport();
            if (support != BatteryPauseSupport.Supported)
            {
                _log.Info("GameBoosterService",
                    $"Battery Pause skipped — device support state is {support}");
                return;
            }

            // User asked for "20 below current" as the floor; we hand it to the service
            // which honours it on Dell Custom mode, otherwise applies the vendor preset.
            int current   = _batteryPause.GetBatteryPercent() ?? 80;
            int threshold = Math.Max(30, current - 20);

            // Keep the pre-read snapshot if Pause fails. A failed pause can still have half-written
            // the BIOS (the thresholds land before the mode switch is refused), and the snapshot is
            // what puts the original back; resuming to an unchanged mode is harmless.
            var paused = _batteryPause.Pause(threshold);
            if (paused != null) _batteryPauseSnapshot = paused;
            if (paused != null)
                _log.Info("GameBoosterService",
                    $"Battery charging paused via {paused.Vendor} (was '{paused.OriginalMode ?? "unknown"}')");
        }
        catch (Exception ex)
        {
            _log.Warn("GameBoosterService", $"ApplyBatteryPause failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Resumes normal charging. Idempotent — does nothing if pause was never applied.
    /// </summary>
    private void RestoreBatteryPause()
    {
        if (_batteryPauseSnapshot == null) return;
        try
        {
            _batteryPause.Resume(_batteryPauseSnapshot);
        }
        catch (Exception ex)
        {
            _log.Warn("GameBoosterService", $"RestoreBatteryPause failed: {ex.Message}");
        }
        finally
        {
            _batteryPauseSnapshot = null;
        }
    }

    // ·· Nagle's Algorithm ·····················································

    private void ApplyDisableNagle()
    {
        _nagleRestore = new List<(string, string, object?)>();
        try
        {
            using var ifacesKey = Registry.LocalMachine.OpenSubKey(TcpipIfacesKey);
            if (ifacesKey == null) return;

            foreach (var guid in ifacesKey.GetSubKeyNames())
            {
                var path = $@"{TcpipIfacesKey}\{guid}";
                try
                {
                    using var iKey = Registry.LocalMachine.OpenSubKey(path, writable: true);
                    if (iKey == null) continue;

                    var savedAck   = iKey.GetValue("TcpAckFrequency");
                    var savedDelay = iKey.GetValue("TCPNoDelay");
                    // TcpDelAckTicks was missing, which is why this only half-worked:
                    // TcpAckFrequency=1 stops ACKs being batched by COUNT, but Windows still
                    // holds an ACK for the delayed-ACK TIMER (200 ms by default) until this is 0.
                    // Both have to be set or the delay you were trying to remove is still there.
                    var savedTicks = iKey.GetValue("TcpDelAckTicks");
                    iKey.SetValue("TcpAckFrequency", 1, RegistryValueKind.DWord);
                    iKey.SetValue("TCPNoDelay",      1, RegistryValueKind.DWord);
                    iKey.SetValue("TcpDelAckTicks",  0, RegistryValueKind.DWord);
                    _nagleRestore.Add((path, "TcpAckFrequency", savedAck));
                    _nagleRestore.Add((path, "TCPNoDelay",      savedDelay));
                    _nagleRestore.Add((path, "TcpDelAckTicks",  savedTicks));
                }
                catch { }
            }

            _log.Info("GameBoosterService",
                $"Nagle disabled on {_nagleRestore.Count / 3} TCP adapter(s)");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"ApplyDisableNagle: {ex.Message}"); }
    }

    private void RestoreNagle()
    {
        if (_nagleRestore == null) return;
        foreach (var (path, name, val) in _nagleRestore)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(path, writable: true);
                if (key == null) continue;
                if (val == null)
                    key.DeleteValue(name, throwOnMissingValue: false);
                else
                    key.SetValue(name, Convert.ToInt32(val), RegistryValueKind.DWord);
            }
            catch { }
        }
        _nagleRestore = null;
        _log.Info("GameBoosterService", "Nagle algorithm restored");
    }

    // ·· Flush DNS ·············································· ···············

    private void FlushDns()
    {
        try
        {
            using var ps = new Process();
            ps.StartInfo = new ProcessStartInfo
            {
                FileName               = "ipconfig.exe",
                Arguments              = "/flushdns",
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
            };
            ps.Start();
            ps.WaitForExit(3000);
            _log.Info("GameBoosterService", "DNS resolver cache flushed");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"FlushDns: {ex.Message}"); }
    }

    // ·· NIC Power Saving ······················································

    private void ApplyNicPowerSaving()
    {
        _nicPowerRestore = new List<(string, string, object?)>();
        try
        {
            using var nicClass = Registry.LocalMachine.OpenSubKey(NicClassKey);
            if (nicClass == null) return;

            foreach (var subName in nicClass.GetSubKeyNames())
            {
                // Skip non-numeric sub-keys (e.g. "Properties")
                if (!int.TryParse(subName, out _)) continue;

                var path = $@"{NicClassKey}\{subName}";
                try
                {
                    using var adapterKey = Registry.LocalMachine.OpenSubKey(path, writable: true);
                    if (adapterKey == null) continue;

                    // Presence of NetCfgInstanceId confirms this is a network adapter
                    if (adapterKey.GetValue("NetCfgInstanceId") == null) continue;

                    var savedVal = adapterKey.GetValue("PnPCapabilities");
                    // 24 (0x18) = disable "allow computer to turn off device" + wake flags
                    adapterKey.SetValue("PnPCapabilities", 24, RegistryValueKind.DWord);
                    _nicPowerRestore.Add((path, "PnPCapabilities", savedVal));
                }
                catch { }
            }

            _log.Info("GameBoosterService",
                $"NIC power saving disabled on {_nicPowerRestore.Count} adapter(s)");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"ApplyNicPowerSaving: {ex.Message}"); }
    }

    private void RestoreNicPowerSaving()
    {
        if (_nicPowerRestore == null) return;
        foreach (var (path, name, val) in _nicPowerRestore)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(path, writable: true);
                if (key == null) continue;
                if (val == null)
                    key.DeleteValue(name, throwOnMissingValue: false);
                else
                    key.SetValue(name, Convert.ToInt32(val), RegistryValueKind.DWord);
            }
            catch { }
        }
        _nicPowerRestore = null;
        _log.Info("GameBoosterService", "NIC power saving restored");
    }

    // ── P/Invoke: WLAN API (wlanapi.dll) — software radio toggle ─────────────
    //
    // WlanSetInterface with wlan_intf_opcode_radio_state is the same call that
    // Windows Quick Settings makes internally (via RadioManager.dll → IRadioManager).
    // It sets the SOFTWARE radio state per-interface, and Quick Settings will
    // immediately reflect the change (toggle shows grey/off).

    private enum WlanIntfOpcode : uint { RadioState = 4 }
    private enum Dot11RadioState : uint { Unknown = 0, On = 1, Off = 2 }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanInterfaceInfo
    {
        public Guid   InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strInterfaceDescription;
        public int    isState;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WlanPhyRadioState
    {
        public uint          dwPhyIndex;
        public Dot11RadioState dot11SoftwareRadioState;
        public Dot11RadioState dot11HardwareRadioState;
    }

    [DllImport("wlanapi.dll", SetLastError = true)]
    private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved,
        out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved,
        out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanSetInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid,
        WlanIntfOpcode OpCode, uint dwDataSize, IntPtr pData, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr pMemory);

    // ·· Disable Wi-Fi when Ethernet is active ··································
    //
    // Strategy: use WlanSetInterface(wlan_intf_opcode_radio_state, Off) via wlanapi.dll.
    // This sets the SOFTWARE radio state on each Wi-Fi interface — identical to what
    // the Windows Quick Settings Wi-Fi toggle does internally. Quick Settings will
    // immediately show the toggle as grey/off.

    private void ApplyDisableWifi()
    {
        _wifiRadioDisabled = false;
        try
        {
            // Core/WifiOffRules.cs decides. Wi-Fi only goes off on a real wired adapter that
            // Windows says has internet; it used to go off for any adapter not named "Virtual",
            // "VPN" or "TAP", so a WARP, WireGuard or Tailscale tunnel over Wi-Fi took the internet
            // down with it. A radio already off is never touched (the restore after the game would
            // turn it ON); an unreadable one keeps the old behaviour. The cable is only read when
            // the rules get that far.
            var decision = WifiOffRules.Decide(new WifiOffFacts(
                WifiOn: IsWifiRadioOn(),
                Cable:  new Lazy<CableInternet>(ReadCableInternet)));
            if (decision.Action != WifiOffAction.TurnWifiOff)
            {
                _log.Info("GameBoosterService", $"DisableWifi: {decision.Rule}, so Wi-Fi is left as it is");
                return;
            }

            // Write-ahead: into the crash-recovery file BEFORE the radio goes off, so a crash,
            // power loss or kill from here on still turns Wi-Fi back on at the next start.
            _wifiRadioDisabled = true;
            PersistBoostState();

            bool off = SetWifiSoftwareRadio(Dot11RadioState.Off);
            if (!off)
            {
                _wifiRadioDisabled = false;
                PersistBoostState();
            }
            _log.Info("GameBoosterService",
                off ? "DisableWifi: Wi-Fi software radio turned off (Quick Settings will show grey)"
                    : "DisableWifi: no Wi-Fi interfaces found or WLAN API unavailable");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"ApplyDisableWifi failed: {ex.Message}"); }
    }

    /// <summary>
    /// The wired connection for Core/WifiOffRules.cs: Windows' own connectivity level for each
    /// connected real wired adapter. Real is DnsService's hardware check (the driver says
    /// physical, the device is plugged in, nothing in its name says VPN or virtual).
    /// </summary>
    internal static CableInternet ReadCableInternet()
    {
        var wired = DnsService.GetPhysicalAdapters()
            .Where(a => a.IfType == 6)   // Ethernet
            .Select(a => a.Guid)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var levels = new List<int?>();
        foreach (var n in NetworkInterface.GetAllNetworkInterfaces())
            if (wired.Contains(n.Id) && n.OperationalStatus == OperationalStatus.Up)
                levels.Add(ConnectivityLevel(n));
        return WifiOffRules.CableFrom(levels);
    }

    /// <summary>Windows' "does this adapter have internet" (NL_NETWORK_CONNECTIVITY_LEVEL_HINT),
    /// null when it can't be asked (Windows older than 10 2004, or the adapter just went away).</summary>
    private static int? ConnectivityLevel(NetworkInterface n)
    {
        try
        {
            var ip = n.GetIPProperties();
            int index = -1;
            try { index = ip.GetIPv4Properties()?.Index ?? -1; } catch { /* no IPv4 on it */ }
            if (index < 0) try { index = ip.GetIPv6Properties()?.Index ?? -1; } catch { /* no IPv6 either */ }
            if (index < 0) return null;
            return GetNetworkConnectivityHintForInterface((uint)index, out var hint) == 0 ? hint.ConnectivityLevel : null;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NL_NETWORK_CONNECTIVITY_HINT
    {
        public int ConnectivityLevel;   // NL_NETWORK_CONNECTIVITY_LEVEL_HINT (WifiOffRules.Level*)
        public int ConnectivityCost;    // NL_NETWORK_CONNECTIVITY_COST_HINT
        [MarshalAs(UnmanagedType.U1)] public bool ApproachingDataLimit;
        [MarshalAs(UnmanagedType.U1)] public bool OverDataLimit;
        [MarshalAs(UnmanagedType.U1)] public bool Roaming;
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetNetworkConnectivityHintForInterface(uint interfaceIndex, out NL_NETWORK_CONNECTIVITY_HINT hint);

    private void RestoreWifi()
    {
        if (!_wifiRadioDisabled) return;
        _wifiRadioDisabled = false;
        try
        {
            bool ok = SetWifiSoftwareRadio(Dot11RadioState.On);
            _log.Info("GameBoosterService",
                ok ? "RestoreWifi: Wi-Fi software radio restored" : "RestoreWifi: WLAN API call failed");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"RestoreWifi failed: {ex.Message}"); }
    }

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid,
        WlanIntfOpcode OpCode, IntPtr pReserved, out uint pdwDataSize, out IntPtr ppData,
        out uint pWlanOpcodeValueType);

    /// <summary>
    /// Whether Wi-Fi is on: true when any Wi-Fi interface has a band whose software AND hardware
    /// radio are on, false when every band is off, null when it can't be read.
    /// </summary>
    private static bool? IsWifiRadioOn()
    {
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out IntPtr hClient) != 0) return null;
            try
            {
                if (WlanEnumInterfaces(hClient, IntPtr.Zero, out IntPtr pList) != 0) return null;
                try
                {
                    uint count = (uint)Marshal.ReadInt32(pList, 0);
                    int infoSz  = Marshal.SizeOf<WlanInterfaceInfo>();
                    IntPtr pArr = pList + 8;   // skip dwNumberOfItems + dwIndex
                    bool anyRead = false;
                    for (int i = 0; i < count; i++)
                    {
                        var guid = Marshal.PtrToStructure<WlanInterfaceInfo>(pArr + i * infoSz).InterfaceGuid;
                        if (WlanQueryInterface(hClient, ref guid, WlanIntfOpcode.RadioState, IntPtr.Zero,
                                out uint size, out IntPtr data, out _) != 0 || data == IntPtr.Zero) continue;
                        try
                        {
                            var bytes = new byte[size];
                            Marshal.Copy(data, bytes, 0, (int)size);
                            anyRead = true;
                            if (AnyWifiBandOn(bytes)) return true;
                        }
                        finally { WlanFreeMemory(data); }
                    }
                    return anyRead ? false : null;
                }
                finally { WlanFreeMemory(pList); }
            }
            finally { WlanCloseHandle(hClient, IntPtr.Zero); }
        }
        catch { return null; }
    }

    /// <summary>
    /// Reads a WLAN_RADIO_STATE: a DWORD band count, then 12-byte WLAN_PHY_RADIO_STATE entries
    /// (band index, software state, hardware state; 1 = on). True when any band is on in both.
    /// Checked against the dev laptop's AX201: 6 bands, 772 bytes, all on.
    /// </summary>
    internal static bool AnyWifiBandOn(byte[] radioState)
    {
        if (radioState.Length < 4) return false;
        int bands = Math.Min(BitConverter.ToInt32(radioState, 0), 64);
        for (int b = 0; b < bands; b++)
        {
            int at = 4 + b * 12;
            if (at + 12 > radioState.Length) break;
            if (BitConverter.ToInt32(radioState, at + 4) == (int)Dot11RadioState.On &&
                BitConverter.ToInt32(radioState, at + 8) == (int)Dot11RadioState.On)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Sets the software radio state on all Wi-Fi interfaces via wlanapi.dll.
    /// Returns true if at least one interface was updated.
    /// </summary>
    private bool SetWifiSoftwareRadio(Dot11RadioState state)
    {
        if (WlanOpenHandle(2, IntPtr.Zero, out _, out IntPtr hClient) != 0) return false;
        try
        {
            if (WlanEnumInterfaces(hClient, IntPtr.Zero, out IntPtr pList) != 0) return false;
            try
            {
                // The list struct begins with dwNumberOfItems (DWORD) + dwIndex (DWORD),
                // followed immediately by an inline array of WLAN_INTERFACE_INFO.
                uint count  = (uint)Marshal.ReadInt32(pList, 0);
                int infoSz  = Marshal.SizeOf<WlanInterfaceInfo>();
                IntPtr pArr = pList + 8; // skip dwNumberOfItems + dwIndex
                bool any    = false;

                for (int i = 0; i < count; i++)
                {
                    var info = Marshal.PtrToStructure<WlanInterfaceInfo>(pArr + i * infoSz);
                    var guid = info.InterfaceGuid;

                    // Iterate PHY indices 0..7 to cover multi-band adapters (2.4 GHz + 5 GHz + 6 GHz)
                    for (uint phy = 0; phy < 8; phy++)
                    {
                        var rs = new WlanPhyRadioState
                        {
                            dwPhyIndex             = phy,
                            dot11SoftwareRadioState = state,
                            dot11HardwareRadioState = Dot11RadioState.On,
                        };
                        int sz   = Marshal.SizeOf<WlanPhyRadioState>();
                        IntPtr p = Marshal.AllocHGlobal(sz);
                        try
                        {
                            Marshal.StructureToPtr(rs, p, false);
                            uint ret = WlanSetInterface(hClient, ref guid, WlanIntfOpcode.RadioState, (uint)sz, p, IntPtr.Zero);
                            if (ret == 0) any = true;
                            else break; // non-zero for this PHY index → no more PHYs
                        }
                        finally { Marshal.FreeHGlobal(p); }
                    }
                }
                return any;
            }
            finally { WlanFreeMemory(pList); }
        }
        finally { WlanCloseHandle(hClient, IntPtr.Zero); }
    }

    // ── Bluetooth Radio ────────────────────────────────────────────────────────

    private void ApplyDisableBluetooth()
    {
        _bluetoothRadioDisabled = false;
        try
        {
            // Only disable if the Bluetooth radio is currently on.
            // If it was already off, _bluetoothRadioDisabled stays false and RestoreBluetooth
            // will be a no-op — we never turn on something the user had deliberately turned off.
            if (!IsBluetoothRadioPresent())
            {
                _log.Info("GameBoosterService", "DisableBluetooth: no active Bluetooth radio — skipping");
                return;
            }

            // Write-ahead, as for Wi-Fi. This one matters even more: the radio is disabled in
            // Device Manager, which survives a restart, so a missed restore keeps Bluetooth mice,
            // keyboards and headsets dead until Systema next runs.
            _bluetoothRadioDisabled = true;
            PersistBoostState();

            bool off = SetBluetoothRadioEnabled(false);
            if (!off)
            {
                _bluetoothRadioDisabled = false;
                PersistBoostState();
            }
            _log.Info("GameBoosterService",
                off ? "DisableBluetooth: Bluetooth radio disabled"
                    : "DisableBluetooth: SetupAPI call failed — radio unchanged");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"ApplyDisableBluetooth failed: {ex.Message}"); }
    }

    private void RestoreBluetooth()
    {
        if (!_bluetoothRadioDisabled) return; // was already off before boost — don't touch it
        _bluetoothRadioDisabled = false;
        try
        {
            bool ok = SetBluetoothRadioEnabled(true);
            _log.Info("GameBoosterService",
                ok ? "RestoreBluetooth: Bluetooth radio re-enabled"
                   : "RestoreBluetooth: SetupAPI call failed — radio may need manual toggle");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"RestoreBluetooth failed: {ex.Message}"); }
    }

    /// <summary>
    /// Returns true if at least one Bluetooth radio device is present and currently enabled.
    /// Uses SetupDiGetClassDevs with DIGCF_PRESENT, which only returns active (non-disabled) devices.
    /// </summary>
    private static bool IsBluetoothRadioPresent()
    {
        var guid = BtRadioClassGuid;
        IntPtr devs = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT);
        if (devs == SetupDiInvalidHandle) return false;
        try
        {
            var info = new SpDevinfoData { cbSize = (uint)Marshal.SizeOf<SpDevinfoData>() };
            return SetupDiEnumDeviceInfo(devs, 0, ref info); // true = at least one device found
        }
        finally { SetupDiDestroyDeviceInfoList(devs); }
    }

    /// <summary>
    /// Enables or disables all Bluetooth radio devices via the SetupAPI device property-change
    /// installer (same mechanism as Device Manager Enable/Disable).
    /// Returns true if at least one device was successfully toggled.
    /// </summary>
    private static bool SetBluetoothRadioEnabled(bool enable)
    {
        var guid = BtRadioClassGuid;
        // When re-enabling: don't use DIGCF_PRESENT — disabled devices are not "present".
        // When disabling: DIGCF_PRESENT filters to only the active radio (safer).
        uint flags = enable ? 0u : DIGCF_PRESENT;
        IntPtr devs = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, flags);
        if (devs == SetupDiInvalidHandle) return false;

        bool any = false;
        try
        {
            var info = new SpDevinfoData { cbSize = (uint)Marshal.SizeOf<SpDevinfoData>() };
            for (uint i = 0; SetupDiEnumDeviceInfo(devs, i, ref info); i++)
            {
                var p = new SpPropchangeParams
                {
                    // SP_CLASSINSTALL_HEADER fields (cbSize = 2 DWORDs = 8 bytes)
                    HeaderCbSize      = 8,
                    InstallFunction   = DIF_PROPERTYCHANGE,
                    StateChange       = enable ? DICS_ENABLE : DICS_DISABLE,
                    Scope             = DICS_FLAG_GLOBAL,
                    HwProfile         = 0,
                };
                if (SetupDiSetClassInstallParamsW(devs, ref info, ref p, (uint)Marshal.SizeOf<SpPropchangeParams>()))
                    if (SetupDiCallClassInstaller(DIF_PROPERTYCHANGE, devs, ref info))
                        any = true;

                // Reset cbSize for the next iteration (SetupDiCallClassInstaller may clear it)
                info.cbSize = (uint)Marshal.SizeOf<SpDevinfoData>();
            }
        }
        finally { SetupDiDestroyDeviceInfoList(devs); }
        return any;
    }

    // ── Bluetooth SetupAPI P/Invoke ────────────────────────────────────────────

    // Bluetooth Radios device class GUID — matches all Bluetooth radio adapters in Device Manager
    private static readonly Guid BtRadioClassGuid = new("{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}");
    private static readonly IntPtr SetupDiInvalidHandle = new(-1);

    private const uint DIGCF_PRESENT       = 0x00000002;
    private const uint DICS_ENABLE         = 0x00000001;
    private const uint DICS_DISABLE        = 0x00000002;
    private const uint DICS_FLAG_GLOBAL    = 0x00000001;
    private const uint DIF_PROPERTYCHANGE  = 0x00000012;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevinfoData
    {
        public uint   cbSize;
        public Guid   ClassGuid;
        public uint   DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpPropchangeParams
    {
        // Inline SP_CLASSINSTALL_HEADER (2 DWORDs)
        public uint HeaderCbSize;
        public uint InstallFunction;
        // SP_PROPCHANGE_PARAMS fields
        public uint StateChange;   // DICS_ENABLE / DICS_DISABLE
        public uint Scope;         // DICS_FLAG_GLOBAL
        public uint HwProfile;     // 0 = current profile
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(
        ref Guid ClassGuid, IntPtr Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(
        IntPtr DeviceInfoSet, uint MemberIndex, ref SpDevinfoData DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiSetClassInstallParamsW(
        IntPtr DeviceInfoSet, ref SpDevinfoData DeviceInfoData,
        ref SpPropchangeParams ClassInstallParams, uint ClassInstallParamsSize);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiCallClassInstaller(
        uint InstallFunction, IntPtr DeviceInfoSet, ref SpDevinfoData DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    // ── Xbox Services Logic ────────────────────────────────────────────────────

    // ── Away from the PC during a boost: let the battery charge ────────────────
    //
    // A boost holds Dell charging at 50-55% for the whole session, and closing the lid mid-game
    // doesn't end the session (the game is still running), so a laptop left asleep on the charger
    // didn't charge. The screen turning off is the signal. On a Modern Standby laptop (like the
    // dev one) it is the first step of going to sleep, and Windows doesn't tell desktop apps about
    // Modern Standby itself; while a boost holds its display power request it otherwise only
    // happens when the user closes the lid, presses power or picks Sleep. Sleep on older (S3) PCs
    // arrives through PowerModeChanged too. Charging is handed back at once, and paused again
    // once the screen has been back on for a few seconds while the boost is still running.

    private static readonly Guid ConsoleDisplayStateGuid = new("6fe69556-704a-47a0-8f24-c28d936fda47");
    private const uint DEVICE_NOTIFY_CALLBACK = 2;
    private const uint PBT_POWERSETTINGCHANGE = 0x8013;
    private static readonly TimeSpan BackSettleDelay = TimeSpan.FromSeconds(15);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    // Both documented in powrprof (Windows 8+). Checked on the dev laptop: registering reports the
    // current state at once (PBT_POWERSETTINGCHANGE, 4-byte value).
    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(ref Guid settingGuid, uint flags,
        IntPtr recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);

    private DeviceNotifyCallback? _displayCallback;   // kept alive: Windows holds a pointer to it
    private IntPtr _displaySubscription;              // the DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
    private IntPtr _displayNotifyHandle;
    private bool   _chargingResumedForAway;           // under _lock
    private int    _awayGeneration;                   // the newest away/back event wins

    private void StartAwayWatch()
    {
        try
        {
            _displayCallback     = OnPowerSettingChanged;
            _displaySubscription = Marshal.AllocHGlobal(Marshal.SizeOf<DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS>());
            Marshal.StructureToPtr(new DEVICE_NOTIFY_SUBSCRIBE_PARAMETERS
            {
                Callback = Marshal.GetFunctionPointerForDelegate(_displayCallback),
                Context  = IntPtr.Zero,
            }, _displaySubscription, false);

            var guid = ConsoleDisplayStateGuid;
            uint rc = PowerSettingRegisterNotification(ref guid, DEVICE_NOTIFY_CALLBACK,
                                                       _displaySubscription, out _displayNotifyHandle);
            if (rc != 0)
                _log.Warn("GameBoosterService", $"Screen-off watch unavailable (PowerSettingRegisterNotification {rc}); sleep still handled");
        }
        catch (Exception ex) { _log.Warn("GameBoosterService", $"Screen-off watch failed to start: {ex.Message}"); }

        SystemEvents.PowerModeChanged += OnPowerModeChangedForAway;
    }

    private void StopAwayWatch()
    {
        try { SystemEvents.PowerModeChanged -= OnPowerModeChangedForAway; } catch { }
        try
        {
            if (_displayNotifyHandle != IntPtr.Zero) PowerSettingUnregisterNotification(_displayNotifyHandle);
            _displayNotifyHandle = IntPtr.Zero;
            if (_displaySubscription != IntPtr.Zero) Marshal.FreeHGlobal(_displaySubscription);
            _displaySubscription = IntPtr.Zero;
        }
        catch { }
    }

    private uint OnPowerSettingChanged(IntPtr context, uint type, IntPtr setting)
    {
        try
        {
            // POWERBROADCAST_SETTING: GUID (16 bytes), DataLength, then the value.
            if (type == PBT_POWERSETTINGCHANGE && setting != IntPtr.Zero && Marshal.ReadInt32(setting, 16) >= 4)
                OnAwayChanged(IsDisplayOff(Marshal.ReadInt32(setting, 20)), "screen");
        }
        catch { /* a notification must never throw back into Windows */ }
        return 0;
    }

    private void OnPowerModeChangedForAway(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend)     OnAwayChanged(away: true,  "sleep");
        else if (e.Mode == PowerModes.Resume) OnAwayChanged(away: false, "sleep");
    }

    /// <summary>GUID_CONSOLE_DISPLAY_STATE: 0 off, 1 on, 2 dimmed. Only off counts as away.</summary>
    internal static bool IsDisplayOff(int state) => state == 0;

    private void OnAwayChanged(bool away, string what)
    {
        if (_exiting) return;
        int gen = Interlocked.Increment(ref _awayGeneration);
        _ = Task.Run(async () =>
        {
            try
            {
                // Away acts at once: a sleeping laptop may not run us again for hours. Back waits
                // for the screen to stay on, so a brief wake doesn't cost a pause cycle.
                if (!away)
                {
                    await Task.Delay(BackSettleDelay);
                    if (gen != Volatile.Read(ref _awayGeneration)) return;   // a newer event took over
                }
                lock (_lock)
                {
                    if (_exiting) return;
                    if (away) ResumeChargingWhileAway(what);
                    else      PauseChargingAgainAfterAway();
                }
            }
            catch (Exception ex) { _log.Warn("GameBoosterService", $"Away-from-PC charging change failed: {ex.Message}"); }
        });
    }

    /// <summary>Under _lock. Hands charging back while the user is away; keeps the snapshot, which
    /// still holds the original mode for the boost's own restore.</summary>
    private void ResumeChargingWhileAway(string what)
    {
        if (!_boostActive || _chargingResumedForAway || _batteryPauseSnapshot == null) return;
        _batteryPause.Resume(_batteryPauseSnapshot);
        _chargingResumedForAway = true;
        _log.Info("GameBoosterService", what == "sleep"
            ? "PC going to sleep during a Game Boost — charging resumed while it sleeps"
            : "Screen turned off during a Game Boost — charging resumed while you're away");
    }

    /// <summary>Under _lock. Back at the PC with the boost still running: pause charging again.</summary>
    private void PauseChargingAgainAfterAway()
    {
        if (!_chargingResumedForAway) return;
        _chargingResumedForAway = false;
        if (!_boostActive || !_settings.GameBoosterPauseCharging) return;
        // Keep the boost's FIRST snapshot: it holds the mode from before the boost. Handing charging
        // back doesn't confirm it worked, so a fresh read here could record the boost's own 50-55%
        // pause as "the original", and the boost's restore would then leave charging capped for good.
        var original = _batteryPauseSnapshot;
        ApplyBatteryPause();
        if (original != null) _batteryPauseSnapshot = original;
        PersistBoostState();
        _log.Info("GameBoosterService", "Back at the PC during a Game Boost — charging paused again");
    }

    // ── Ending a boost on the way out ──────────────────────────────────────────

    /// <summary>
    /// Ends an active boost because Systema is closing, or Windows is signing out, restarting or
    /// shutting down. Nothing on any of those paths used to end it, so every change the boost made
    /// outlived Systema until it next started: Dell charging held at 50-55% (overnight too, since
    /// the BIOS keeps it), Bluetooth disabled in Device Manager, Wi-Fi off, notifications silenced.
    /// <para>
    /// Waits at most <paramref name="budget"/>: at sign-out and shutdown Windows gives an app only
    /// a second or two. RestoreBoostOptions puts back what outlives a power-off first (charging,
    /// then the radios), and anything that doesn't finish stays in boost_state.json, which the next
    /// start restores. From here on no new boost can start, so a game still on screen can't
    /// re-boost on the way out. Safe to call more than once, from any thread.
    /// </para>
    /// </summary>
    /// <returns>True when no boost is left running.</returns>
    public bool EndBoostForExit(string reason, TimeSpan budget)
    {
        _exiting = true;
        try { _gameCheckTimer?.Stop(); _fastGameTimer?.Stop(); _manualBoostTimeoutTimer?.Stop(); }
        catch { /* only tidiness: ActivateBoost already refuses once _exiting is set */ }
        StopGameStartWatcher();
        StopAwayWatch();

        if (!Volatile.Read(ref _boostActive)) return true;

        _log.Info("GameBoosterService", $"{reason} during a Game Boost: ending the boost first");
        var timer = Stopwatch.StartNew();
        var work = Task.Run(() =>
        {
            // A boost still being applied holds the lock; wait for it, but not past the budget.
            if (!Monitor.TryEnter(_lock, budget)) return false;
            try
            {
                // The UI notifications DeactivateBoost hands back are dropped: Systema is going away.
                if (_boostActive) DeactivateBoost();
                return true;
            }
            finally { Monitor.Exit(_lock); }
        });

        bool done;
        try   { done = work.Wait(budget) && work.Result; }
        catch { done = false; }

        if (done)
            _log.Info("GameBoosterService", $"Game Boost ended before exit in {timer.ElapsedMilliseconds} ms");
        else
            _log.Warn("GameBoosterService",
                $"Game Boost didn't finish ending within {budget.TotalSeconds:0.#} s; what's left is put back at the next start");
        return done;
    }

    public void Dispose() => EndBoostForExit("Game Booster disposed", TimeSpan.FromSeconds(10));

    /// <summary>
    /// Uninstall: if Systema stopped mid-boost without ending it (force-closed, power loss, the
    /// installer closing it), puts back everything the boost changed from boost_state.json. This
    /// is the same full restore the next start would do, so Dell charging, Wi-Fi and Bluetooth
    /// come back too. The uninstaller's own reader of that file doesn't know about those. No UI,
    /// and no new boost can start. A no-op when there is no leftover boost.
    /// </summary>
    public void RecoverLeftoverBoostForUninstall()
    {
        _exiting = true;
        lock (_lock)
        {
            RecoverBoostStateFromCrash();
            RestoreMultimediaProfile();
            ResumeIndexing();
        }
    }
}
