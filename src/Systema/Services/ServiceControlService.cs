// ════════════════════════════════════════════════════════════════════════════
// ServiceControlService.cs  ·  Windows service enumeration and state management
// ════════════════════════════════════════════════════════════════════════════
//
// Lists all Windows services enriched with a Recommended/Expert categorization
// and a safety-level badge. Provides Enable, Disable, and Restart operations.
// Also used by GameBoosterService to kill and restore a configured kill list of
// services during active boost sessions.
//
// RELATED FILES
//   Models/ServiceInfo.cs      — service row data shape with Recommendation field
//   ServicesViewModel.cs       — lists services and drives enable/disable commands
//   GameBoosterService.cs      — uses this to kill/restore services during boost
// ════════════════════════════════════════════════════════════════════════════

using System.ServiceProcess;
using Microsoft.Win32;
using Systema.Core;
using Systema.Models;
using static Systema.Core.ThreadHelper;

namespace Systema.Services;

public class ServiceControlService
{
    private static readonly LoggerService Log = LoggerService.Instance;
    // Services that should NEVER get the "Recommended" tag
    private static readonly HashSet<string> _noRecommendedTag = new(StringComparer.OrdinalIgnoreCase)
    {
        "Spooler",        // Print Spooler — needed if user has a printer
        "XboxGipSvc",     // Xbox Accessory Management
        "xbgm",           // Xbox Game Monitoring
        "XblAuthManager", // Xbox Live Auth Manager
        "XblGameSave",    // Xbox Live Game Save
        "XboxNetApiSvc",  // Xbox Live Networking
        "bthserv",        // Bluetooth Support — needed if user has Bluetooth devices
        "Fax",            // Fax — needed for fax functionality
        "BITS",           // Background Intelligent Transfer — Windows Update uses this
        "wbengine",       // Block Level Backup Engine — needed if using Windows Backup
        "SCardSvr",       // Smart Card — needed if user has a smart card reader
        "SCPolicySvc",    // Smart Card Removal Policy — needed with smart cards
        "SysMain",        // SuperFetch — useful on systems with less RAM
        "WSearch",        // Windows Search — disabling slows File Explorer search
        // ── Windows Update dependencies ─────────────────────────────────────
        // Both are direct dependencies of WaaSMedicSvc (Windows Update Medic).
        // When DPS is disabled, WaaSMedicSvc can't start, so when Windows
        // Update's COM components drift out of sync nothing can repair them
        // and WU starts returning E_NOINTERFACE (0x80004002) on scans.
        // Reported in v0.7.9 — moved here in the fix.
        "DPS",            // Diagnostic Policy Service — WaaSMedicSvc dependency
        "WdiServiceHost", // Diagnostic Service Host — same chain as DPS
        // ── Microsoft Store / Windows Update downloads ─────────────────────
        // Delivery Optimization is the EXCLUSIVE download transport for
        // Microsoft Store apps on Win10/11 and a primary transport for
        // Windows Update. With DoSvc disabled, Store app installs/updates
        // hang at 0% forever and some WU scans return 0x80004002 because
        // the WU client can't negotiate a transport. Reported v0.7.9.
        "DoSvc",          // Delivery Optimization — Store + WU downloads
        // ── TrustedInstaller-protected on Win11 — can't be stopped or have
        //    Start written even from an elevated process. Auto-Pilot logged
        //    "Stop(WpcMonSvc) failed" every run and the Privacy toggle then
        //    showed NOT APPLIED forever because this one entry pinned the
        //    "all recommended disabled" check to false. Excluding it lets
        //    the toggle reflect reality. Parental Controls without a child
        //    account configured is dormant — nothing to disable in practice.
        "WpcMonSvc",      // Parental Controls — TrustedInstaller-protected
    };

    public static readonly List<(string ServiceName, string DisplayName, string Description, string Tooltip)> OptimizableServices = new()
    {
        // ── Telemetry moved to "No Telemetry Pro" ─────────────────────────────
        // DiagTrack, dmwappushservice, and WerSvc (plus the policy + scheduled tasks) are handled by the
        // dedicated No Telemetry Pro toggle now, so they're deliberately NOT listed here and the Service
        // Cleanup bundle no longer touches telemetry.

        // ── Search & indexing ─────────────────────────────────────────────────
        ("WSearch",           "Windows Search",
            "Continuously indexes files, emails, and documents in the background so searches return results instantly.",
            "Disabling frees disk I/O and memory. Search still works, but File Explorer searches will be slower."),

        // ── Memory prefetching ────────────────────────────────────────────────
        ("SysMain",           "SysMain (SuperFetch)",
            "Pre-loads your most-used apps into RAM in the background to make them open faster.",
            "Safe to disable on gaming PCs or systems with 16GB+ RAM where games need all available memory."),

        // ── Maps ──────────────────────────────────────────────────────────────
        ("MapsBroker",        "Downloaded Maps Manager",
            "Manages offline map downloads and auto-updates cached map data for the Windows Maps app.",
            "Safe to disable if you don't use the Windows Maps app."),

        // ── Security / remote access ──────────────────────────────────────────
        ("RemoteRegistry",    "Remote Registry",
            "Allows other computers on the network to remotely read and modify your Windows registry.",
            "Disable this — it is a security risk. IT admins should use Group Policy instead."),

        // ── Printing ──────────────────────────────────────────────────────────
        ("Spooler",           "Print Spooler",
            "Manages print jobs sent to local and network printers. Required for any printing to work.",
            "Disable only if you have no printer. This will break all printing if disabled."),

        // ── Input devices ─────────────────────────────────────────────────────
        ("TabletInputService","Touch Keyboard and Handwriting",
            "Provides the on-screen touch keyboard, handwriting panel, and stylus input on touchscreen devices.",
            "Safe to disable on desktops and laptops without a touchscreen."),

        // ── Xbox ──────────────────────────────────────────────────────────────
        ("XboxGipSvc",        "Xbox Accessory Management",
            "Manages Xbox controllers, headsets, and accessories connected via USB or Bluetooth.",
            "Safe to disable if you don't own Xbox peripherals. Re-enable if controllers stop responding."),
        ("xbgm",              "Xbox Game Monitoring",
            "Tracks game sessions and activity for Xbox achievement recording and Game Bar statistics.",
            "Safe to disable if you don't use Xbox Game Bar or care about Xbox achievements."),
        ("XblAuthManager",    "Xbox Live Auth Manager",
            "Handles sign-in and authentication for Xbox Live accounts and Xbox Game Pass.",
            "Safe to disable if you don't use Xbox Game Pass, Game Bar, or Xbox-linked games."),
        ("XblGameSave",       "Xbox Live Game Save",
            "Syncs game save files to Xbox Live cloud storage for compatible PC games.",
            "Safe to disable if you don't use Xbox Game Pass or Xbox cloud saves."),
        ("XboxNetApiSvc",     "Xbox Live Networking",
            "Provides Xbox Live multiplayer networking APIs to games that use Xbox services.",
            "Safe to disable if you don't play Xbox Game Pass or Xbox-integrated titles."),

        // ── Connectivity & location ───────────────────────────────────────────
        ("icssvc",            "Mobile Hotspot",
            "Enables the Windows Mobile Hotspot feature that shares your internet connection via Wi-Fi.",
            "Safe to disable if you never use your PC as a Wi-Fi hotspot."),
        ("lfsvc",             "Geolocation",
            "Provides your device's physical location to apps and websites that request it.",
            "Disable for better privacy. Location-based apps will stop working. Re-enable anytime in Settings."),
        ("PhoneSvc",          "Phone Service",
            "Manages the Phone Link app connection that mirrors your Android or iPhone on your PC.",
            "Safe to disable if you don't use the Phone Link / Your Phone app."),

        // ── Hardware ──────────────────────────────────────────────────────────
        ("bthserv",           "Bluetooth Support",
            "Core Windows Bluetooth stack. Required for all Bluetooth devices — mice, keyboards, headphones, speakers.",
            "Only disable if you have no Bluetooth devices. This will break all Bluetooth connectivity."),
        ("Fax",               "Fax",
            "Enables sending and receiving of faxes through a connected fax modem.",
            "Safe to disable — virtually no modern PCs send faxes."),
        ("RetailDemo",        "Retail Demo",
            "Runs the Windows retail store demo experience that loops marketing content on store display PCs.",
            "Always safe to disable. Should never be running on a personal computer."),

        // ── Network / sharing ─────────────────────────────────────────────────
        ("ssdpsrv",           "SSDP Discovery",
            "Discovers UPnP devices on your local network such as smart TVs, network printers, and routers.",
            "Safe to disable if you don't use network-discoverable or smart home devices."),
        ("upnphost",          "UPnP Device Host",
            "Allows this PC to act as a UPnP device that other computers on the network can connect to.",
            "Safe to disable on most home PCs."),
        ("lmhosts",           "TCP/IP NetBIOS Helper",
            "Resolves NetBIOS computer names for legacy Windows network file sharing over older protocols.",
            "Safe to disable. Modern networks use DNS and don't need NetBIOS name resolution."),
        ("NcaSvc",            "Network Connectivity Assistant",
            "Provides network connectivity status for DirectAccess enterprise VPN connections.",
            "Safe to disable — only relevant in corporate environments using DirectAccess VPN."),

        // ── Background downloads ──────────────────────────────────────────────
        // DoSvc (Delivery Optimization) is intentionally NOT listed. It's the
        // exclusive download transport for Microsoft Store apps and a primary
        // one for Windows Update on Win11 22H2+. Listing it — even with a
        // warning — invited users to break their own Store + WU. To turn off
        // P2P uploads without disabling the service, point users at
        // Settings → Windows Update → Advanced → Delivery Optimization.
        ("BITS",              "Background Intelligent Transfer",
            "Queues and manages background file transfers for Windows Update and Microsoft apps.",
            "Set to Manual rather than Disabled. Windows Update relies on this — fully disabling it can break update downloads."),
        ("WMPNetworkSvc",     "Windows Media Player Network Sharing",
            "Shares your Windows Media Player music and video library with other devices on the local network via DLNA.",
            "Safe to disable if you don't stream media from this PC to other devices."),

        // ── Compatibility / maintenance ───────────────────────────────────────
        ("PcaSvc",            "Program Compatibility Assistant",
            "Monitors apps as they run and automatically applies compatibility fixes for programs that have known issues.",
            "Safe to disable on modern PCs running current software."),
        ("TrkWks",            "Distributed Link Tracking Client",
            "Maintains NTFS shortcuts and links when files are moved between NTFS volumes on the network.",
            "Safe to disable on personal PCs."),
        ("wbengine",          "Block Level Backup Engine",
            "Powers the Windows built-in backup and restore feature for creating system image backups.",
            "Disable only if you use third-party backup software. Disabling breaks Windows Backup."),

        // ── Smart cards ───────────────────────────────────────────────────────
        ("SCardSvr",          "Smart Card",
            "Enables access to smart card readers used for hardware-based authentication.",
            "Safe to disable if you have no smart card reader or don't use smart card login."),
        ("SCPolicySvc",       "Smart Card Removal Policy",
            "Automatically locks the PC screen when a smart card is removed from its reader.",
            "Safe to disable if you don't use smart card authentication."),

        // ── Voice / telephony ─────────────────────────────────────────────────
        ("TapiSrv",           "Telephony",
            "Provides legacy telephony APIs used by VoIP softphone applications and fax software.",
            "Safe to disable if you don't use VoIP apps or software fax programs."),

        // ── Mixed reality ─────────────────────────────────────────────────────
        ("spectrum",          "Windows Perception Service",
            "Provides spatial tracking and perception features for Windows Mixed Reality and HoloLens VR headsets.",
            "Safe to disable on any PC without a Windows Mixed Reality headset attached."),

        // ── Insider ───────────────────────────────────────────────────────────
        ("wisvc",             "Windows Insider Service",
            "Connects this PC to the Windows Insider Program to receive pre-release preview builds from Microsoft.",
            "Safe to disable if you're not enrolled in the Insider Program."),

        // ── Parental Controls (WpcMonSvc) intentionally NOT listed ───────────
        // It's TrustedInstaller-protected on Win11 — it can't be stopped and the
        // Start-value write is rejected, so a Disable button would silently do
        // nothing and just confuse users. Excluded from both the manual list and
        // the auto-disable set (see _noRecommendedTag).

        // ── Diagnostics / privacy expansion (added v1.7.76) ──────────────────
        // These send diagnostic / personal data to Microsoft or to other apps;
        // disabling them doesn't break Windows core or networking. We do NOT
        // touch the indexer (WSearch is intentionally left non-Recommended).
        //
        // DPS and WdiServiceHost are intentionally NOT listed. They are
        // dependencies of Windows Update Medic Service (WaaSMedicSvc) — disabling
        // them breaks Windows Update with error 0x80004002 — so they have no
        // business being toggleable from the UI. Excluded from both the manual
        // list and the auto-disable set (see _noRecommendedTag).
        ("MessagingService",  "Messaging Service",
            "Legacy SMS-style messaging interop, used to relay text messages from a phone to Windows.",
            "Safe to disable. Almost no consumer apps still use it; modern messaging uses the Phone Link app instead."),
        ("PimIndexMaintenanceSvc", "Contact Data",
            "Builds a searchable index of your Contacts, Calendar, and address-book data for the People app.",
            "Safe to disable if you don't use the People app. Outlook/Mail keep their own contact stores."),
        ("stisvc",            "Windows Image Acquisition (Scanners)",
            "Provides scanner support for Windows. Webcams use a different service (FrameServer) and are unaffected.",
            "Safe to disable if you don't have a flatbed/document scanner. Re-enable if a scanner stops working."),

        // ── Legacy junk (added v0.7.73) ──────────────────────────────────────
        // Deprecated, niche, or off-by-default subsystems that almost no modern
        // home PC uses. None are in _noRecommendedTag, so they carry the
        // "Recommended" tag and are included when Privacy & Background Services
        // is turned on — and each can also be toggled individually here. Every
        // one is Manual/Disabled by default, so disabling is harmless and the
        // OFF restore (set to Manual) brings them back on demand.
        ("AJRouter",          "AllJoyn Router",
            "Routes messages for the AllJoyn IoT protocol — an abandoned smart-home standard almost nothing uses anymore.",
            "Safe to disable on any modern PC. Practically dead technology."),
        ("RemoteAccess",      "Routing and Remote Access",
            "Legacy service for hosting dial-up / VPN server and LAN routing. Disabled by default on Windows.",
            "Safe to disable unless this PC acts as a VPN/RAS server (it almost certainly doesn't)."),
        ("SmsRouter",         "Microsoft Windows SMS Router",
            "Routes SMS-style messages between apps via the legacy messaging stack.",
            "Safe to disable. Modern messaging uses the Phone Link app, not this service."),
        ("WalletService",     "WalletService",
            "Hosts the largely-unused Microsoft Wallet feature for storing payment/loyalty cards.",
            "Safe to disable — the Windows Wallet feature is effectively retired."),
        ("wercplsupport",     "Problem Reports Control Panel Support",
            "Backs the old 'Problem Reports' control-panel page that lists past app crash reports.",
            "Safe to disable. A legacy reporting UI, not needed for Windows to run."),
        ("PerfHost",          "Performance Counter DLL Host",
            "Lets remote computers query this PC's performance counters via third-party counter DLLs.",
            "Safe to disable on home PCs — only relevant for remote/enterprise monitoring."),
        ("NetTcpPortSharing", "Net.Tcp Port Sharing",
            "Allows multiple legacy .NET WCF apps to share a single TCP port. Disabled by default.",
            "Safe to disable. Practically no consumer software uses Net.Tcp port sharing."),
        ("WFDSConMgrSvc",     "Wi-Fi Direct Services Connection Manager",
            "Manages Wi-Fi Direct connections used by Miracast wireless displays and some legacy device pairing.",
            "Safe to disable if you don't cast to a wireless display. Re-enable if Miracast stops working."),

        // ── More services that are safe to switch off for most home PCs ──────
        ("SharedAccess",      "Internet Connection Sharing (ICS)",
            "Lets this PC share its internet connection with other devices. Off by default on most PCs.",
            "Safe to disable if you don't share this PC's connection with other devices."),
        ("SEMgrSvc",          "Payments and NFC/SE Manager",
            "Handles NFC tap-to-pay and secure-element payment cards.",
            "Safe to disable if you don't use NFC payments on this PC — most desktops and laptops don't."),
        ("EntAppSvc",         "Enterprise App Management",
            "Manages business apps that a company's IT department pushes to a managed device.",
            "Safe to disable on a personal PC that isn't managed by a workplace."),
        ("WwanSvc",           "Mobile Broadband (Cellular)",
            "Runs the cellular / mobile-broadband modem connection where a PC has one built in.",
            "Safe to disable if this PC has no built-in cellular modem. Re-enable if you use mobile data."),
    };

    // ── Telemetry service list (for master toggle) ──
    public static readonly string[] TelemetryServices =
    {
        "DiagTrack",
        "dmwappushservice",
    };

    // ── Service status enumeration ────────────────────────────────────────────

    // Cache: avoids re-querying all services on every 1-second refresh tick.
    private (DateTime Time, List<ServiceInfo> Data) _statusCache;
    private static readonly TimeSpan StatusCacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>Forces the next GetServiceStatuses call to re-query all services.</summary>
    public void InvalidateCache() => _statusCache = default;

    public List<ServiceInfo> GetServiceStatuses(bool gamesInstalled = false)
    {
        // Return cached data if it is still fresh enough (avoids SCM round-trips on every tick)
        if (_statusCache.Data != null
            && (DateTime.UtcNow - _statusCache.Time) < StatusCacheTtl)
        {
            return _statusCache.Data;
        }

        var result = new List<ServiceInfo>();
        foreach (var (name, display, desc, tooltip) in OptimizableServices)
        {
            try
            {
                using var svc = new ServiceController(name);
                var startType = GetStartType(name);
                result.Add(new ServiceInfo
                {
                    ServiceName   = name,
                    DisplayName   = display,
                    Description   = desc,
                    Tooltip       = tooltip,
                    Status        = svc.Status.ToString(),
                    StartType     = startType,
                    IsOptimized   = svc.Status == ServiceControllerStatus.Stopped,
                    IsRecommended = ComputeRecommended(name, gamesInstalled)
                });
            }
            catch (Exception ex)
            {
                // Service not installed on this machine — expected for optional Windows features, not a warning
                if (!ex.Message.Contains("was not found"))
                    Log.Warn("ServiceControl", $"Could not query service '{name}': {ex.Message}");
                result.Add(new ServiceInfo
                {
                    ServiceName   = name,
                    DisplayName   = display,
                    Description   = desc,
                    Tooltip       = tooltip,
                    Status        = "Not Installed",
                    StartType     = "N/A",
                    IsOptimized   = false,
                    IsRecommended = false
                });
            }
        }

        // Cache for StatusCacheTtl to avoid hammering the SCM on every refresh tick
        _statusCache = (DateTime.UtcNow, result);
        return result;
    }

    private static bool ComputeRecommended(string serviceName, bool gamesInstalled)
    {
        // Xbox services: recommended only when no games installed
        bool isXboxService = serviceName is "XboxGipSvc" or "xbgm" or "XblAuthManager"
                                         or "XblGameSave" or "XboxNetApiSvc";
        if (isXboxService)
            return !gamesInstalled;

        return !_noRecommendedTag.Contains(serviceName);
    }

    private static string GetStartType(string serviceName)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            int startType = (int)(key?.GetValue("Start") ?? 2);
            return startType switch
            {
                0 => "Boot",
                1 => "System",
                2 => "Auto",
                3 => "Manual",
                4 => "Disabled",
                _ => "Unknown"
            };
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"GetStartType({serviceName}) failed: {ex.Message}"); return "Unknown"; }
    }

    // ── Restore-to-default support ────────────────────────────────────────────
    // Restoring a service means putting it back to its OUT-OF-BOX Windows default, which VARIES: most
    // are Manual (3), a few are Automatic (2), and a few ship Disabled (4). Blanket "set everything to
    // Manual" was wrong — it left Auto services (Maps, TrkWks, PcaSvc) non-starting and quietly enabled
    // ones Windows ships Disabled (RemoteRegistry, RemoteAccess, NetTcpPortSharing). So before disabling
    // a service we CAPTURE its real Start value, and OFF restores exactly that. This map is the fallback
    // for services disabled before capture existed (e.g. by an older build).
    private const string ServiceDefaultsKey = @"Software\Systema\ServiceDefaults";   // HKCU
    private static readonly Dictionary<string, int> ServiceDefaultStart = new(StringComparer.OrdinalIgnoreCase)
    {
        // Automatic by default (2)
        ["SysMain"] = 2, ["WSearch"] = 2, ["Spooler"] = 2, ["MapsBroker"] = 2,
        ["PcaSvc"] = 2,  ["TrkWks"] = 2,  ["DiagTrack"] = 2, ["DoSvc"] = 2, ["BITS"] = 2,
        // Disabled by default (4)
        ["RemoteRegistry"] = 4, ["RemoteAccess"] = 4, ["NetTcpPortSharing"] = 4,
        // everything else → Manual (3), the safe start-on-demand default.
    };

    internal static int GetDefaultStart(string serviceName)
        => ServiceDefaultStart.TryGetValue(serviceName, out int v) ? v : 3;

    internal static string StartModeArg(int start) => start switch { 2 => "auto", 4 => "disabled", _ => "demand" };

    /// <summary>Records a service's current Start value before we change it (first value only, so our own
    /// 4 never overwrites the real one), so OFF can restore it exactly.</summary>
    private static void CaptureServiceDefault(string serviceName, int currentStart)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ServiceDefaultsKey, writable: true);
            if (key != null && key.GetValue(serviceName) == null)
                key.SetValue(serviceName, currentStart, RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"CaptureServiceDefault({serviceName}) failed: {ex.Message}"); }
    }

    /// <summary>The Start value to restore a service to: the captured original (2 or 3) if we saved one,
    /// otherwise the documented Windows default. Clears the saved marker.</summary>
    private static int ResolveRestoreStart(string serviceName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ServiceDefaultsKey, writable: true);
            if (key?.GetValue(serviceName) is int saved)
            {
                key.DeleteValue(serviceName, throwOnMissingValue: false);
                if (saved is 2 or 3) return saved;   // a real captured value; 0/1 never apply to these services
            }
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"ResolveRestoreStart({serviceName}) failed: {ex.Message}"); }
        return GetDefaultStart(serviceName);
    }

    /// <summary>True when Systema recorded this service's original Start before turning it off.</summary>
    internal static bool HasCapturedDefault(string serviceName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ServiceDefaultsKey);
            return key?.GetValue(serviceName) != null;
        }
        catch { return false; }
    }

    // A service the user switched off themselves on the Services page. Automatic fix-ups (like the
    // Xbox one below) never undo those; the mark goes when they switch it back on.
    private const string ServiceUserChoicesKey = @"Software\Systema\ServiceUserChoices";   // HKCU

    private static void MarkUserChoice(string serviceName, bool disabled)
    {
        try
        {
            if (disabled)
            {
                using var key = Registry.CurrentUser.CreateSubKey(ServiceUserChoicesKey, writable: true);
                key?.SetValue(serviceName, 4, RegistryValueKind.DWord);
            }
            else
            {
                using var key = Registry.CurrentUser.OpenSubKey(ServiceUserChoicesKey, writable: true);
                key?.DeleteValue(serviceName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"MarkUserChoice({serviceName}) failed: {ex.Message}"); }
    }

    internal static bool IsUserChoice(string serviceName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ServiceUserChoicesKey);
            return key?.GetValue(serviceName) != null;
        }
        catch { return false; }
    }

    internal static readonly string[] XboxServiceNames =
        { "XboxGipSvc", "xbgm", "XblAuthManager", "XblGameSave", "XboxNetApiSvc" };

    /// <summary>
    /// Puts back the Xbox services Systema disabled while it wrongly thought the PC had no games.
    /// Before 0.7.374 "games installed" only looked for four launcher folders under C:\Program
    /// Files, so on PCs with Game Pass, Minecraft or a Steam library on another drive, Service
    /// cleanup and Auto Pilot disabled Xbox Live sign-in, cloud saves and networking, and those
    /// games couldn't sign in. Called once games are detected.
    /// <para>
    /// Only touches a service that is disabled, that Systema recorded an original for (so Systema
    /// turned it off), and that the user didn't switch off themselves on the Services page.
    /// </para>
    /// </summary>
    /// <returns>How many services were turned back on.</returns>
    public int RestoreXboxServicesDisabledForNoGames()
    {
        int restored = 0;
        foreach (var name in XboxServiceNames)
        {
            try
            {
                using (var readKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}"))
                {
                    if (readKey == null || readKey.GetValue("Start") is not int start || start != 4) continue;
                }
                if (!HasCapturedDefault(name) || IsUserChoice(name)) continue;

                int target = ResolveRestoreStart(name);
                if (SetServiceStart(name, target))
                {
                    restored++;
                    Log.Info("ServiceControl", $"Games found: turned '{name}' back on (Start={target}); Systema had disabled it when it thought there were none");
                }
            }
            catch (Exception ex) { Log.Warn("ServiceControl", $"Restoring Xbox service '{name}' failed: {ex.Message}"); }
        }
        if (restored > 0) InvalidateCache();
        return restored;
    }

    /// <summary>
    /// Uninstall: puts back every service Systema disabled and recorded an original for (Service
    /// cleanup, Auto Pilot, No Telemetry Pro, the Services page, the Xbox set), while it is still
    /// disabled. One someone has turned back on since is left as it is. Every record is used up
    /// either way, since uninstall deletes them next.
    /// </summary>
    /// <returns>How many services were put back.</returns>
    public int RestoreAllCapturedServices()
    {
        string[] names;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ServiceDefaultsKey);
            names = key?.GetValueNames() ?? Array.Empty<string>();
        }
        catch { return 0; }

        int restored = 0;
        foreach (var name in names)
        {
            try
            {
                int? start;
                using (var readKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}"))
                    start = readKey?.GetValue("Start") as int?;
                int target = ResolveRestoreStart(name);   // reads the record and drops it
                // Still Systema's: Manual (what Service cleanup sets now) or Disabled (older
                // versions, No Telemetry Pro, the Services page). Uninstalled since, or set to
                // Automatic by someone since, is left alone; so is one already back to its original.
                if (start is not (3 or 4) || start == target) continue;
                if (SetServiceStart(name, target))
                {
                    restored++;
                    Log.Info("ServiceControl", $"Uninstall: '{name}' put back to Start={target}");
                }
            }
            catch (Exception ex) { Log.Warn("ServiceControl", $"Uninstall: restoring '{name}' failed: {ex.Message}"); }
        }
        if (restored > 0) InvalidateCache();
        return restored;
    }

    /// <summary>Writes a service's Start value: registry first, sc.exe for keys TrustedInstaller owns.</summary>
    private static bool SetServiceStart(string name, int start)
    {
        try
        {
            using var writeKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}", writable: true);
            if (writeKey != null) { writeKey.SetValue("Start", start, RegistryValueKind.DWord); return true; }
        }
        catch (UnauthorizedAccessException)       { /* fall through to sc.exe */ }
        catch (System.Security.SecurityException) { /* fall through to sc.exe */ }
        return SetStartTypeViaSc(name, StartModeArg(start));
    }

    // ── Service state changes ─────────────────────────────────────────────────

    /// <summary>
    /// Polls a service until it reaches the target status or the timeout expires.
    /// Avoids WaitForStatus() which uses kernel waits that can exhaust stack space
    /// on threadpool threads (small default stack).
    /// </summary>
    private static void PollForStatus(
        ServiceController svc, ServiceControllerStatus target, int timeoutSeconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            svc.Refresh();
            if (svc.Status == target) return;
            Thread.Sleep(200);
        }
    }

    /// <summary>
    /// Changes a service's Start value via <c>sc.exe config</c>. Used as a fallback
    /// when direct registry writes fail with "Requested registry access is not allowed"
    /// — some service keys (TrkWks, DPS, WdiServiceHost, etc.) are owned by
    /// TrustedInstaller, and even an admin token can't write them directly.
    /// The Service Control Manager handles the elevation internally, so going through
    /// sc.exe succeeds where registry access fails.
    /// </summary>
    /// <param name="serviceName">Internal service name (e.g. "DPS").</param>
    /// <param name="startMode">"disabled" | "demand" (Manual) | "auto".</param>
    /// <returns>True on success (sc.exe exit 0), false otherwise.</returns>
    private static bool SetStartTypeViaSc(string serviceName, string startMode)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName               = "sc.exe",
                Arguments              = $"config \"{serviceName}\" start= {startMode}",
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return false;
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(); } catch { }
                return false;
            }
            if (proc.ExitCode != 0)
            {
                Log.Warn("ServiceControl",
                    $"sc.exe config {serviceName} start={startMode} exited {proc.ExitCode}: {proc.StandardError.ReadToEnd().Trim()}");
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn("ServiceControl", $"sc.exe config {serviceName} failed: {ex.Message}");
            return false;
        }
    }

    public async Task<TweakResult> DisableServiceAsync(string serviceName)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var svc = new ServiceController(serviceName);
                if (svc.Status == ServiceControllerStatus.Running)
                {
                    svc.Stop();
                    PollForStatus(svc, ServiceControllerStatus.Stopped, timeoutSeconds: 10);
                }
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{serviceName}", true);
                if (key == null)
                    return TweakResult.Fail($"Cannot open registry key for {serviceName} — access denied or service not found.");
                if (key.GetValue("Start") is int cur && cur != 4) CaptureServiceDefault(serviceName, cur);   // remember it for restore
                key.SetValue("Start", 4, RegistryValueKind.DWord);
                MarkUserChoice(serviceName, disabled: true);   // the user's own pick: no automatic fix-up undoes it
                InvalidateCache();
                Log.Info("ServiceControl", $"Service disabled: {serviceName}");
                Log.LogChange("Service Disabled", serviceName);
                return TweakResult.Ok($"{serviceName} disabled.");
            }
            catch (Exception ex) { return TweakResult.FromException(ex); }
        });
    }

    public async Task<TweakResult> SetManualAsync(string serviceName)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var svc = new ServiceController(serviceName);
                if (svc.Status == ServiceControllerStatus.Running)
                {
                    svc.Stop();
                    PollForStatus(svc, ServiceControllerStatus.Stopped, timeoutSeconds: 10);
                }
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{serviceName}", true);
                if (key == null)
                    return TweakResult.Fail($"Cannot open registry key for {serviceName} — access denied or service not found.");
                key.SetValue("Start", 3, RegistryValueKind.DWord);
                MarkUserChoice(serviceName, disabled: false);
                InvalidateCache();
                Log.LogChange("Service Set Manual", serviceName);
                return TweakResult.Ok($"{serviceName} set to Manual.");
            }
            catch (Exception ex) { return TweakResult.FromException(ex); }
        });
    }

    public async Task<TweakResult> EnableServiceAsync(string serviceName)
    {
        return await Task.Run(() =>
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{serviceName}", true);
                if (key == null)
                    return TweakResult.Fail($"Cannot open registry key for {serviceName} — access denied or service not found.");
                key.SetValue("Start", ResolveRestoreStart(serviceName), RegistryValueKind.DWord);   // captured original, else Windows default
                MarkUserChoice(serviceName, disabled: false);
                InvalidateCache();
                Log.Info("ServiceControl", $"Service re-enabled: {serviceName}");
                Log.LogChange("Service Re-enabled", serviceName);
                return TweakResult.Ok($"{serviceName} re-enabled.");
            }
            catch (Exception ex) { return TweakResult.FromException(ex); }
        });
    }

    // ── Telemetry master toggle ───────────────────────────────────────────────

    /// <summary>
    /// Disables all DiagTrack / dmwappushservice / WAP-related telemetry services and tasks.
    /// </summary>
    /// <param name="markAlreadyOff">No Telemetry Pro's first apply: a service already Disabled now
    /// is the user's (or their organization's) choice and stays off when it's turned off again.</param>
    public Task<TweakResult> DisableAllTelemetryServicesAsync(bool markAlreadyOff = false)
    {
        // Uses a large-stack thread: DisableTelemetryTasks() spawns schtasks.exe via Process.Start(),
        // which can trigger AV/EDR hooks that overflow a 1 MB threadpool stack.
        return RunOnLargeStackAsync<TweakResult>(() =>
        {
            var failed = new List<string>();
            foreach (var svcName in TelemetryServices)
            {
                try
                {
                    using var svc = new ServiceController(svcName);
                    try
                    {
                        if (svc.Status == ServiceControllerStatus.Running)
                        {
                            svc.Stop();
                            PollForStatus(svc, ServiceControllerStatus.Stopped, timeoutSeconds: 8);
                        }
                    }
                    catch (Exception ex) { Log.Warn("ServiceControl", $"Could not stop telemetry service '{svcName}': {ex.Message}"); }

                    using var key = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Services\{svcName}", true);
                    if (key != null)
                    {
                        // Capture the real value first. Restore used to write a hardcoded default,
                        // which meant a user who had already disabled DiagTrack got it switched
                        // back to Automatic the first time they toggled No Telemetry Pro off. A
                        // capture only holds Automatic or Manual, so already-off is marked apart.
                        if (key.GetValue("Start") is int cur)
                        {
                            if (cur != 4) CaptureServiceDefault(svcName, cur);
                            else if (markAlreadyOff && !HasCapturedDefault(svcName)) MarkAlreadyOff(svcName);
                        }
                        key.SetValue("Start", 4, RegistryValueKind.DWord);
                    }
                    else
                    {
                        Log.Warn("ServiceControl", $"Cannot open registry key for telemetry service '{svcName}' — Start value not written");
                        failed.Add(svcName);
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("ServiceControl", $"Failed to disable telemetry service '{svcName}'", ex);
                    failed.Add(svcName);
                }
            }

            // Also disable scheduled telemetry tasks
            DisableTelemetryTasks();

            return failed.Count == 0
                ? TweakResult.Ok("All telemetry services disabled.")
                : TweakResult.Ok($"Telemetry mostly disabled. Some services not found: {string.Join(", ", failed)}");
        });
    }

    /// <summary>
    /// Combined privacy cleanup: disables ALL telemetry services + tasks AND every
    /// service that ComputeRecommended() flags as safe-to-disable for the current PC
    /// (so e.g. Xbox services are skipped on machines with games installed).
    ///
    /// One-shot action: does not persist any "always enforce" flag — that
    /// behaviour is owned by Auto-Pilot Mode (DashboardViewModel). Called from
    /// both the merged ServicesView "Disable Privacy &amp; Background Services"
    /// button and from Auto-Pilot's RunAutoPilotAsync flow.
    /// </summary>
    /// <param name="gamesInstalled">If true, Xbox/Game services are kept enabled.</param>
    /// <returns>Summary of what was disabled, suitable for the status bar.</returns>
    public async Task<TweakResult> DisablePrivacyAndRecommendedAsync(bool gamesInstalled)
    {
        var telemetryResult = await DisableAllTelemetryServicesAsync();
        var svcResult       = await DisableRecommendedServicesAsync(gamesInstalled);
        return TweakResult.Ok($"{telemetryResult.Message} {svcResult.Message}");
    }

    /// <summary>
    /// The start type Service cleanup gives a service: Manual (3), so it starts only when something
    /// needs it, which is what the cleanup has always said it does. Disabled (4) only for the few
    /// Windows itself ships disabled (Remote Registry, Routing and Remote Access, Net.Tcp Port
    /// Sharing): Manual would make those MORE available than Windows' own default.
    /// <para>
    /// It used to set Disabled for everything, and a disabled service can't start at all, even
    /// when something needs it: on other people's PCs that broke scanning on all-in-one printers,
    /// the touch keyboard, emoji panel and IME input, Mobile Hotspot, Hyper-V and WSL networking,
    /// Cast to a TV, network discovery, Find my device, built-in LTE and Phone Link calls. Manual
    /// keeps every one of those working on demand, with nothing starting at boot.
    /// </para>
    /// </summary>
    internal static int CleanupTarget(string serviceName) => GetDefaultStart(serviceName) == 4 ? 4 : 3;

    /// <summary>Sets every "Recommended" background service for this PC to start only when needed
    /// (see <see cref="CleanupTarget"/>). NO telemetry — that's the dedicated No Telemetry Pro
    /// toggle's job now. This is what the Service Cleanup toggle runs. BITS stays untouched
    /// (Windows Update needs it) since it isn't marked Recommended.
    /// <para>What happens to each service is decided by <see cref="ServiceCleanupRules"/>; this
    /// only gathers the facts and does what they say.</para></summary>
    public async Task<TweakResult> DisableRecommendedServicesAsync(bool gamesInstalled)
    {
        int manual = 0, disabled = 0, leftAlone = 0, failed = 0;
        var refused = new List<string>();   // display names Windows wouldn't let change

        await Task.Run(() =>
        {
            var noTelemetryProKeepsOff = NoTelemetryProKeepsOff();
            foreach (var (name, display, _, _) in OptimizableServices)
            {
                if (!ComputeRecommended(name, gamesInstalled)) continue;

                int? start;
                try { start = ReadStart(name); }
                catch { continue; }
                if (start == null) continue;                       // not on this PC

                var facts    = FactsFor(name, start.Value, noTelemetryProKeepsOff);
                var decision = ServiceCleanupRules.DecideCleanup(facts);
                try
                {
                    switch (decision.Action)
                    {
                        case CleanupAction.Change:
                            CaptureServiceDefault(name, facts.Start);   // how it started, so the undo puts exactly that back
                            if (!SetServiceStart(name, facts.Target))
                            {
                                // Remembered with how it starts now, so the rules leave it alone
                                // instead of keeping the cleanup "to do" forever (audit #37).
                                MarkRefused(name, facts.Start);
                                refused.Add(display);
                                Log.Warn("ServiceControl", $"Service cleanup: Windows wouldn't let '{name}' change (Start={facts.Start}); left as it is");
                                break;
                            }
                            ClearRefused(name);
                            if (facts.Target == 4) disabled++; else manual++;
                            // Running only because it started with Windows. Nothing else is ever
                            // stopped: a Manual service that's running is in use right now.
                            StopIfRunning(name);
                            Log.Info("ServiceControl", $"Service cleanup: '{name}' ({decision.Rule}) now Start={facts.Target}");
                            break;

                        case CleanupAction.BackToManual:
                            if (!SetServiceStart(name, 3)) { failed++; break; }
                            manual++;
                            Log.Info("ServiceControl", $"Service cleanup: '{name}' ({decision.Rule}) back to Manual, so it starts when something needs it");
                            break;

                        default:
                            leftAlone++;
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Log.Warn("ServiceControl", $"Service cleanup: {name} failed: {ex.Message}");
                    failed++;
                }
            }
        });

        InvalidateCache();

        var msg = $"Background services: {manual} now start only when needed" +
                  (disabled  > 0 ? $", {disabled} turned off"        : string.Empty) +
                  (leftAlone > 0 ? $", {leftAlone} left as they are"  : string.Empty) +
                  (failed    > 0 ? $", {failed} couldn't be changed" : string.Empty) + "." +
                  (refused.Count > 0
                      ? $" Windows wouldn't let {string.Join(", ", refused)} change, so {(refused.Count == 1 ? "it stays" : "they stay")} as {(refused.Count == 1 ? "it is" : "they are")}."
                      : string.Empty);
        return TweakResult.Ok(msg);
    }

    // ── Services Windows won't let the cleanup change ─────────────────────────
    // Value name = service, value = its Start value when Windows refused (Core/ServiceCleanupRules.cs,
    // "Windows won't let it change"). Cleared once a change goes through.
    private const string ServiceRefusalsKey = @"Software\Systema\ServiceRefusals";   // HKCU

    private static void MarkRefused(string serviceName, int start)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(ServiceRefusalsKey, writable: true);
            key?.SetValue(serviceName, start, RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"MarkRefused({serviceName}) failed: {ex.Message}"); }
    }

    private static void ClearRefused(string serviceName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ServiceRefusalsKey, writable: true);
            key?.DeleteValue(serviceName, throwOnMissingValue: false);
        }
        catch { /* nothing recorded */ }
    }

    private static int? RefusedAt(string serviceName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ServiceRefusalsKey);
            return key?.GetValue(serviceName) as int?;
        }
        catch { return null; }
    }

    /// <summary>A service's Start value, null when it isn't installed, -1 when it has none.</summary>
    private static int? ReadStart(string name)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
        if (key == null) return null;
        return key.GetValue("Start") as int? ?? -1;
    }

    /// <summary>Everything <see cref="ServiceCleanupRules"/> decides on, for one service.</summary>
    private static ServiceFacts FactsFor(string name, int start, Func<string, bool> noTelemetryProKeepsOff) => new(
        Start:              start,
        Target:             CleanupTarget(name),
        NoTelemetryProOwns: noTelemetryProKeepsOff(name),
        Recorded:           HasCapturedDefault(name),
        UsersChoice:        IsUserChoice(name),
        RefusedAt:          RefusedAt(name));

    /// <summary>
    /// Which services No Telemetry Pro keeps Disabled while it's on (none while it's off): its
    /// telemetry services, its extra list, and Intel's System Usage Report service under whatever
    /// platform suffix it has (as <see cref="EffectiveExtraTelemetryServices"/> finds them). A name
    /// check, not a scan of every service, so the checklist and the Services page can ask it.
    /// </summary>
    private static Func<string, bool> NoTelemetryProKeepsOff()
    {
        bool on;
        try { on = new SettingsService().NoTelemetryProEnabled; }
        catch { on = false; }
        if (!on) return _ => false;
        return name => TelemetryServices.Contains(name, StringComparer.OrdinalIgnoreCase)
                    || ExtraTelemetryServices.Contains(name, StringComparer.OrdinalIgnoreCase)
                    || name.StartsWith(UsageReportServicePrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Stops a running service, best effort. A protected or depended-on one that won't stop
    /// is fine: its start type is what keeps it from starting at boot.</summary>
    private static void StopIfRunning(string name)
    {
        try
        {
            using var svc = new ServiceController(name);
            if (svc.Status != ServiceControllerStatus.Running) return;
            svc.Stop();
            PollForStatus(svc, ServiceControllerStatus.Stopped, 5);
        }
        catch (Exception ex) { Log.Info("ServiceControl", $"Stop({name}) skipped (service likely protected or needed): {ex.Message}"); }
    }

    /// <summary>
    /// Checks whether Service cleanup is done for this PC: nothing left that its rules would change.
    /// Used by the Dashboard checklist to show the merged Privacy &amp; Background
    /// Services item as Done / Pending. Counts already-not-installed services as
    /// done (nothing to do) so a cloud / Pro / N edition PC doesn't get stuck
    /// in Pending forever.
    /// </summary>
    public bool AreAllRecommendedDisabled(bool gamesInstalled)
        => GetRemainingRecommendedServices(gamesInstalled).Count == 0;

    /// <summary>
    /// Returns the display names of every Recommended service for this PC that
    /// <see cref="ServiceCleanupRules"/> would still change. Used by both the Dashboard checklist
    /// detail line AND the merged Privacy toggle's status
    /// text so they can never disagree — earlier versions had two independent
    /// snapshots and the toggle could show APPLIED while the dashboard still
    /// flagged Pending because their <c>gamesInstalled</c> arguments came from
    /// different sources and one ran a measure-tick earlier than the other.
    /// </summary>
    public List<string> GetRemainingRecommendedServices(bool gamesInstalled)
    {
        var remaining = new List<string>();
        var noTelemetryProKeepsOff = NoTelemetryProKeepsOff();
        foreach (var (name, display, _, _) in OptimizableServices)
        {
            if (!ComputeRecommended(name, gamesInstalled)) continue;

            try
            {
                int? start = ReadStart(name);
                if (start == null) continue; // service not installed — treat as done
                // Done when the cleanup rules have nothing left to change: what the cleanup does,
                // this list, the switch on the Services page and Auto Pilot can never disagree.
                if (ServiceCleanupRules.DecideCleanup(FactsFor(name, start.Value, noTelemetryProKeepsOff)).Action
                        != CleanupAction.Leave)
                    remaining.Add(display);
            }
            catch (Exception ex)
            {
                Log.Warn("ServiceControl", $"GetRemainingRecommendedServices({name}): {ex.Message}");
                // Conservative: treat as not-disabled so user knows to re-run the cleanup
                remaining.Add(display);
            }
        }
        return remaining;
    }

    public async Task<TweakResult> RestoreTelemetryServicesAsync()
    {
        return await Task.Run(() =>
        {
            foreach (var svcName in TelemetryServices)
            {
                try
                {
                    using var key = Registry.LocalMachine.OpenSubKey(
                        $@"SYSTEM\CurrentControlSet\Services\{svcName}", true);
                    if (key != null) RestoreTelemetryService(svcName, key);
                }
                catch (Exception ex) { Log.Warn("ServiceControl", $"Could not restore telemetry service '{svcName}': {ex.Message}"); }
            }
            return TweakResult.Ok("Telemetry services restored.");
        });
    }

    // ── Telemetry services that were already off ─────────────────────────────
    // A telemetry service already Disabled before No Telemetry Pro first turned it off is the user's
    // (or their organization's) choice. The capture holds only Automatic or Manual (an older build's
    // captured Disabled can't be told apart from its own), so it's marked apart, in PolicyDefaults.

    private static string AlreadyOffName(string service) => $@"ServiceAlreadyOff\{service}";

    private static void MarkAlreadyOff(string service)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(SystemStabilityService.PolicyOriginalsKey, writable: true);
            if (key.GetValue(AlreadyOffName(service)) == null)
                key.SetValue(AlreadyOffName(service), 1, RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"MarkAlreadyOff({service}) failed: {ex.Message}"); }
    }

    /// <summary>True when the service was off before No Telemetry Pro: marked so, or (vendor
    /// collectors, whose capture kept a Disabled) captured as Disabled. Drops the mark.</summary>
    private static bool TakeOffBefore(string service)
    {
        bool marked = false, capturedOff = false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(SystemStabilityService.PolicyOriginalsKey, writable: true);
            if (key?.GetValue(AlreadyOffName(service)) != null)
            {
                marked = true;
                key.DeleteValue(AlreadyOffName(service), throwOnMissingValue: false);
            }
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"TakeOffBefore({service}) failed: {ex.Message}"); }
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ServiceDefaultsKey);
            capturedOff = key?.GetValue(service) is int saved && saved == 4;
        }
        catch { }
        return marked || capturedOff;
    }

    private static void ForgetServiceDefault(string service)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(ServiceDefaultsKey, writable: true);
            key?.DeleteValue(service, throwOnMissingValue: false);
        }
        catch { }
    }

    /// <summary>One telemetry service on the way out; Core/TelemetryServiceRestoreRules.cs decides.</summary>
    private static void RestoreTelemetryService(string name, RegistryKey key)
    {
        var decision = TelemetryServiceRestoreRules.Decide(new TelemetryServiceFacts(
            StillOff:                key.GetValue("Start") is int start && start == 4,
            OffBeforeNoTelemetryPro: TakeOffBefore(name)));

        if (decision.Action == TelemetryServiceAction.PutBack)
            key.SetValue("Start", ResolveRestoreStart(name), RegistryValueKind.DWord);   // captured, else Windows' default
        else
            ForgetServiceDefault(name);   // nothing to put back: the record is spent

        if (decision.Action != TelemetryServiceAction.PutBack)
            Log.Info("ServiceControl", $"Telemetry service '{name}' left {(decision.Action == TelemetryServiceAction.KeepOff ? "off" : "as it is")} ({decision.Rule}).");
    }

    /// <summary>
    /// Reverses <see cref="DisablePrivacyAndRecommendedAsync"/>. Restores telemetry
    /// services to Auto (Windows default) and sets every previously-disabled
    /// Recommended service back to Manual start (3) — services start on demand
    /// without auto-loading at boot, so memory impact is minimal but the user
    /// gets full functionality back.
    ///
    /// Called when the user flips the Privacy &amp; Background Services toggle OFF.
    /// </summary>
    public async Task<TweakResult> RestorePrivacyAndRecommendedAsync(bool gamesInstalled)
    {
        var telemetryResult = await RestoreTelemetryServicesAsync();
        var svcResult       = await RestoreRecommendedServicesAsync(gamesInstalled);
        return TweakResult.Ok($"{telemetryResult.Message} {svcResult.Message}");
    }

    /// <summary>Puts every Recommended service the cleanup changed back to how it was. No telemetry —
    /// the No Telemetry Pro toggle owns that. This is what the Service Cleanup toggle runs when
    /// flipped off. What happens to each service is decided by <see cref="ServiceCleanupRules"/>.</summary>
    public async Task<TweakResult> RestoreRecommendedServicesAsync(bool gamesInstalled)
    {
        int restored = 0, skipped = 0;

        await Task.Run(() =>
        {
            var noTelemetryProKeepsOff = NoTelemetryProKeepsOff();
            foreach (var (name, _, _, _) in OptimizableServices)
            {
                if (!ComputeRecommended(name, gamesInstalled)) continue;

                int? start;
                try { start = ReadStart(name); }
                catch { skipped++; continue; }
                if (start == null) { skipped++; continue; }        // not on this PC

                // The captured original, else the documented Windows default: NOT a blanket Manual,
                // since some services default to Automatic. Reading it uses the record up, so the
                // rules only read it once they've decided the service is still Systema's.
                var original = new Lazy<int>(() => ResolveRestoreStart(name));
                var decision = ServiceCleanupRules.DecideUndo(FactsFor(name, start.Value, noTelemetryProKeepsOff), original);
                if (decision.Action != UndoAction.PutBack) { skipped++; continue; }

                if (SetServiceStart(name, original.Value)) restored++; else skipped++;
            }
        });

        InvalidateCache();

        return TweakResult.Ok(
            $"Background services: {restored} back to how they were" +
            (skipped > 0 ? $", {skipped} left unchanged" : string.Empty) + ".");
    }

    private static readonly string[] TelemetryTasks =
    {
        @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
        @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
        @"\Microsoft\Windows\Autochk\Proxy",
        @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
        @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
        @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector",
        @"\Microsoft\Windows\Sustainability\SustainabilityTelemetry",

        // The Flighting usage-data pipeline: collect, flush, receive, report. All four were Ready
        // on a machine with telemetry explicitly turned off. Windows itself already ships
        // BootstrapUsageDataReporting disabled, so it treats these as optional.
        @"\Microsoft\Windows\Flighting\FeatureConfig\UsageDataReporting",
        @"\Microsoft\Windows\Flighting\FeatureConfig\UsageDataFlushing",
        @"\Microsoft\Windows\Flighting\FeatureConfig\UsageDataReceiver",
        @"\Microsoft\Windows\Flighting\FeatureConfig\GovernedFeatureUsageProcessing",

        // Windows Feedback (SIUF) client. NumberOfSIUFInPeriod=0 is already set in the registry,
        // so without these the job was only half done.
        @"\Microsoft\Windows\Feedback\Siuf\DmClient",
        @"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload",

        @"\Microsoft\Windows\PerformanceTrace\ShowFeedbackToast",
        @"\Microsoft\Windows\DiskFootprint\Diagnostics",
    };

    private static void DisableTelemetryTasks() => SetTelemetryTasks(disable: true);

    /// <summary>Disables or re-enables the telemetry scheduled tasks via schtasks.exe.</summary>
    private const string TaskDefaultsKey = @"Software\Systema\TaskDefaults";   // HKCU

    /// <summary>
    /// True when a scheduled task is ALREADY disabled, read before we touch it.
    ///
    /// Restore used to run /Enable on every task unconditionally, which is not a restore: a task
    /// the user had disabled themselves came back on the first time they toggled No Telemetry Pro
    /// off. The services path already captures each original Start value and puts that exact value
    /// back (see CaptureServiceDefault); this brings tasks up to the same standard.
    /// </summary>
    private static bool IsTaskAlreadyDisabled(string task)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName               = "schtasks.exe",
                Arguments              = $"/Query /TN \"{task}\" /FO CSV /NH",
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return false;

            string output = proc.StandardOutput.ReadToEnd();   // read BEFORE waiting, or the pipe can fill and deadlock
            proc.WaitForExit(5000);
            return output.IndexOf("Disabled", StringComparison.OrdinalIgnoreCase) >= 0;
        }
        catch { return false; }
    }

    /// <summary>Records that a task was already disabled before we touched it (first value only).</summary>
    private static void CaptureTaskDefault(string task, bool wasDisabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(TaskDefaultsKey, writable: true);
            if (key != null && key.GetValue(task) == null)
                key.SetValue(task, wasDisabled ? 1 : 0, RegistryValueKind.DWord);
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"CaptureTaskDefault({task}) failed: {ex.Message}"); }
    }

    /// <summary>True if this task was disabled before Systema touched it, so leave it disabled.</summary>
    private static bool TaskWasUserDisabled(string task)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(TaskDefaultsKey, writable: true);
            if (key?.GetValue(task) is int saved)
            {
                key.DeleteValue(task, throwOnMissingValue: false);
                return saved == 1;
            }
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"TaskWasUserDisabled({task}) failed: {ex.Message}"); }
        return false;
    }

    private static void SetTelemetryTasks(bool disable)
    {
        foreach (var task in TelemetryTasks)
        {
            try
            {
                if (disable)
                {
                    // Record its state BEFORE changing it, so toggling off restores what the user
                    // had rather than blanket-enabling everything.
                    CaptureTaskDefault(task, IsTaskAlreadyDisabled(task));
                }
                else if (TaskWasUserDisabled(task))
                {
                    Log.Info("ServiceControl", $"Leaving '{task}' disabled - it was already off before Systema touched it.");
                    continue;
                }

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName  = "schtasks.exe",
                    Arguments = $"/Change /TN \"{task}\" /{(disable ? "Disable" : "Enable")}",
                    UseShellExecute        = false,
                    CreateNoWindow         = true
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc == null)
                {
                    Log.Warn("ServiceControl", $"schtasks.exe failed to start for task: {task}");
                    continue;
                }
                bool exited = proc.WaitForExit(5000);
                if (!exited)
                    Log.Warn("ServiceControl", $"schtasks.exe timed out on task: {task}");
                else if (proc.ExitCode != 0)
                    // Exit 1 usually means the task is owned by TrustedInstaller (Compat Appraiser,
                    // ProgramDataUpdater on Win11 25H2+). Expected — Info so it isn't a warning.
                    Log.Info("ServiceControl", $"schtasks.exe exit {proc.ExitCode} on '{task}' — likely TrustedInstaller-protected, skipping.");
            }
            catch (Exception ex) { Log.Warn("ServiceControl", $"Failed to {(disable ? "disable" : "enable")} telemetry task '{task}': {ex.Message}"); }
        }
    }

    // ── No Telemetry Pro: the registry-policy layer (tells Windows not to collect) ─
    // On top of the telemetry SERVICES + TASKS above, this sets the documented data-collection
    // policies to their off state. Reversible: toggling off puts back what each value was before
    // (see TelemetryValues below). HKLM policy paths need admin (we run elevated); HKCU values are per-user.
    private static readonly (bool Hklm, string Path, string Name, int Off)[] TelemetryRegistry =
    {
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",                "AllowTelemetry",                 0),
        (true,  @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\DataCollection", "AllowTelemetry",                 0),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",                "DoNotShowFeedbackNotifications", 1),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",                "AllowDeviceNameInTelemetry",     0),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\AdvertisingInfo",               "DisabledByGroupPolicy",          1),
        (false, @"SOFTWARE\Microsoft\Windows\CurrentVersion\AdvertisingInfo",         "Enabled",                        0),
        (false, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Privacy",                 "TailoredExperiencesWithDiagnosticDataEnabled", 0),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\System",                        "EnableActivityFeed",             0),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\System",                        "PublishUserActivities",          0),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\System",                        "UploadUserActivities",           0),
        (false, @"SOFTWARE\Microsoft\Siuf\Rules",                                     "NumberOfSIUFInPeriod",           0),

        // ── Vendor telemetry ──
        // NVIDIA's documented opt-out. The telemetry itself ships as two DLLs
        // (NvTelemetryAPI64 / NvTelemetryBridge64) loaded on demand by driver processes, with no
        // service or scheduled task to disable, so this value is the only lever there is.
        // 0 = opted out. Absent means "never asked", which the driver treats as opt-in.
        (true,  @"SOFTWARE\NVIDIA Corporation\NvControlPanel2\Client",                "OptInOrOutPreference",           0),

        // ── Microsoft Edge ──
        // Edge is baked into Windows and its policies ALSO govern WebView2, which Discord, Teams,
        // Office and plenty of other apps embed. So these reach well beyond browsing.
        //
        // Deliberately absent, and they should stay absent: SmartScreenEnabled and
        // SmartScreenPuaEnabled. Every "debloat Edge" list turns those off; they are security,
        // not telemetry, and disabling them on a machine that already fights SAC over unsigned
        // binaries trades a real protection for nothing. The edgeupdate services are left alone
        // for the same reason: they patch a browser embedded in the OS.
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "MetricsReportingEnabled",                       0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "SendSiteInfoToImproveServices",                 0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "PersonalizationReportingEnabled",               0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "DiagnosticData",                                0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "UserFeedbackAllowed",                           0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "AlternateErrorPagesEnabled",                    0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "ResolveNavigationErrorsUseWebService",          0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "SpotlightExperiencesAndRecommendationsEnabled", 0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "ShowRecommendationsEnabled",                    0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "EdgeShoppingAssistantEnabled",                  0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "WebWidgetAllowed",                              0),

        // These two are the ones you will actually notice. SearchSuggestEnabled=0 stops every
        // address-bar keystroke going to the search provider, at the cost of autocomplete
        // suggestions. NetworkPredictionOptions=2 stops prefetching, which sends URLs before you
        // click them, at the cost of a little page-load speed.
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "SearchSuggestEnabled",                          0),
        (true,  @"SOFTWARE\Policies\Microsoft\Edge", "NetworkPredictionOptions",                      2),
        // Extra data-collection policies. These are Group-Policy settings: Pro / Enterprise / Education
        // honor them (a much fuller telemetry-off); Home ignores the GP-only ones, where they're harmless.
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",                "LimitEnhancedDiagnosticDataWindowsAnalytics", 0),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",                "DisableOneSettingsDownloads",    1),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",                "DisableTelemetryOptInSettingsUx",1),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\DataCollection",                "DisableTelemetryOptInChangeNotification", 1),
        // Application inventory / compatibility telemetry.
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\AppCompat",                     "AITEnable",                      0),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\AppCompat",                     "DisableInventory",               1),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\AppCompat",                     "DisableUAR",                     1),
        // CEIP master switch + Windows Error Reporting policy.
        (true,  @"SOFTWARE\Microsoft\SQMClient\Windows",                              "CEIPEnable",                     0),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\Windows Error Reporting",       "Disabled",                       1),
        // Typing / inking / handwriting / online-speech telemetry.
        (true,  @"SOFTWARE\Policies\Microsoft\InputPersonalization",                  "RestrictImplicitTextCollection", 1),
        (true,  @"SOFTWARE\Policies\Microsoft\InputPersonalization",                  "RestrictImplicitInkCollection",  1),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\HandwritingErrorReports",       "PreventHandwritingErrorReports", 1),
        (true,  @"SOFTWARE\Policies\Microsoft\Windows\TabletPC",                      "PreventHandwritingDataSharing",  1),
        (false, @"SOFTWARE\Microsoft\Input\TIPC",                                     "Enabled",                        0),
        (false, @"SOFTWARE\Microsoft\Speech_OneCore\Settings\OnlineSpeechPrivacy",    "HasAccepted",                    0),
    };

    // Each policy value as a recorded value: the first time No Telemetry Pro writes one it keeps what
    // was there (or that nothing was) in PolicyDefaults, and turning it off puts exactly that back
    // (SystemStabilityService.PlanRestore). Turning it off used to delete every one, wiping policies an
    // organization (or the user) had set before. A value changed since is left alone; with no record
    // (an older version set it), it's removed, which is Windows' default and what every version did.
    private static readonly SystemStabilityService.TweakValue[] TelemetryValues =
        TelemetryRegistry.Select(t => new SystemStabilityService.TweakValue(
            t.Hklm ? SystemStabilityService.Hive.LocalMachine : SystemStabilityService.Hive.CurrentUser,
            t.Path, t.Name, t.Off, RegistryValueKind.DWord, WindowsDefault: null)).ToArray();

    /// <summary>The policy values No Telemetry Pro manages (tests read the list).</summary>
    internal static IReadOnlyList<SystemStabilityService.TweakValue> TelemetryValuesForTests => TelemetryValues;

    /// <summary>Writes the off policies, recording each original first (the first record wins).
    /// <paramref name="wasOn"/>: No Telemetry Pro was already on before this apply.</summary>
    private static void ApplyTelemetryRegistry(bool wasOn)
    {
        // Is a value already in its off state Systema's own, from an older version that kept no
        // records (Core/FeatureOriginalsRules.cs)? Then it's recorded as unknown, and Windows'
        // default goes back for it later, as before.
        var  known     = SystemStabilityService.FeatureOriginals(SystemStabilityService.PolicyOriginalsKey, TelemetryValues, wasOn);
        bool upgrading = known.State == FeatureOriginalsState.OlderVersionSetIt;

        foreach (var v in TelemetryValues)
        {
            try
            {
                SystemStabilityService.RecordOriginalIn(SystemStabilityService.PolicyOriginalsKey, v, upgrading);
                SystemStabilityService.WriteValue(v, v.Value, v.Kind);
            }
            catch (Exception ex) { Log.Warn("ServiceControl", $"Telemetry policy set {v.Path}\\{v.Name} failed: {ex.Message}"); }
        }
    }

    /// <summary>Puts each policy value back to what it was before No Telemetry Pro.</summary>
    private static void RestoreTelemetryRegistry(bool wasOn)
    {
        var known = SystemStabilityService.FeatureOriginals(SystemStabilityService.PolicyOriginalsKey, TelemetryValues, wasOn);
        if (known.State == FeatureOriginalsState.NeverChanged)
        {
            Log.Info("ServiceControl", $"No Telemetry Pro policies left as they are ({known.Rule})");
            return;
        }

        var outcomes = new List<SystemStabilityService.RestoreOutcome>();
        foreach (var v in TelemetryValues)
        {
            try { outcomes.Add(SystemStabilityService.RestoreValueIn(SystemStabilityService.PolicyOriginalsKey, v)); }
            catch (Exception ex) { Log.Warn("ServiceControl", $"Telemetry policy restore {v.Path}\\{v.Name} failed: {ex.Message}"); }
        }
        Log.Info("ServiceControl", "No Telemetry Pro policies: " +
            string.Join(", ", outcomes.GroupBy(o => o).Select(g => $"{g.Count()} {SystemStabilityService.Describe(g.Key)}")));
    }

    /// <summary>True when the telemetry data-collection policy is set to off (AllowTelemetry = 0).</summary>
    /// <summary>
    /// True when EVERY telemetry registry value is still set the way No Telemetry Pro left it.
    ///
    /// This used to check a single value, AllowTelemetry, out of roughly twenty-nine. That made
    /// drift detection almost blind: a Windows update could wipe every Edge policy and the NVIDIA
    /// opt-out, and as long as that one value survived the feature still reported itself enabled,
    /// so the startup re-apply never fired.
    /// </summary>
    private static bool IsTelemetryRegistryOff()
    {
        try
        {
            foreach (var (hklm, path, name, offVal) in TelemetryRegistry)
            {
                var root = hklm ? Registry.LocalMachine : Registry.CurrentUser;
                using var key = root.OpenSubKey(path);
                if (key?.GetValue(name) is not int v || v != offVal) return false;
            }
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// True when every EXTRA telemetry service is still disabled. Checked by reading Start from the
    /// registry rather than via ServiceController, so a missing service (the Intel entries on an
    /// AMD box) counts as "nothing to do" instead of throwing.
    /// </summary>
    private static bool AreExtraTelemetryServicesDisabled()
    {
        try
        {
            foreach (var name in ExtraTelemetryServices)
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{name}");
                if (key == null) continue;                        // not installed here
                if (key.GetValue("Start") is not int s || s != 4) return false;
            }
            return true;
        }
        catch { return false; }
    }

    // Extra telemetry-related services No Telemetry Pro also disables. Each one's ORIGINAL Start
    // value is captured before it is touched and restored on toggle-off, rather than assuming a
    // default: this list is no longer all demand-start services, and writing a flat Manual back
    // would quietly demote the ones Windows ships as Automatic.
    //
    // The Intel entries are absent on AMD machines, where every call below is a harmless no-op.
    private static readonly string[] ExtraTelemetryServices =
    {
        "diagnosticshub.standardcollector.service",   // Diagnostics Hub Standard Collector
        "WerSvc",                                     // Windows Error Reporting
        "DusmSvc",                                    // Data Usage: per-app network counters. Not
                                                      // telemetry itself, but it feeds usage data
                                                      // into diagnostics reporting.
        "IntelCollectorService",                      // Intel(R) Collector Service
        "IntelTelemetryAgent",                        // Intel(R) Telemetry Agent Service
        "SystemUsageReportSvc_QUEENCREEK",            // Intel(R) System Usage Report Service. Ships
                                                      // RUNNING and Automatic, and is the collector
                                                      // for Intel's Computing Improvement Program.
        "Intel(R) SUR QC SAM",                        // Its Software Asset Manager companion. Name
                                                      // really does contain spaces and brackets.
        "wuqisvc",                                    // Microsoft Usage and Quality Insights
        "whesvc",                                     // Windows Health and Optimized Experiences.
                                                      // Newer Win11 health/optimization reporting,
                                                      // and the only uncovered telemetry service
                                                      // found RUNNING during the audit.
        "wercplsupport",                              // Problem Reports support: the direct
                                                      // companion to WerSvc, which was already
                                                      // covered while this one was not.
    };

    /// <summary>
    /// The list above, plus any installed variant of Intel's System Usage Report service. That
    /// suffix is an Intel platform codename (QUEENCREEK on this hardware) and differs across
    /// machines, so matching the literal name alone would silently miss it on other Intel PCs.
    /// </summary>
    private const string UsageReportServicePrefix = "SystemUsageReportSvc";

    private static IEnumerable<string> EffectiveExtraTelemetryServices()
    {
        var names = new HashSet<string>(ExtraTelemetryServices, StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var sc in ServiceController.GetServices())
            {
                try
                {
                    if (sc.ServiceName.StartsWith(UsageReportServicePrefix, StringComparison.OrdinalIgnoreCase))
                        names.Add(sc.ServiceName);
                }
                finally { sc.Dispose(); }
            }
        }
        catch (Exception ex) { Log.Warn("ServiceControl", $"Usage-report variant scan failed: {ex.Message}"); }
        return names;
    }

    private static void SetExtraTelemetryServices(bool disable, bool markAlreadyOff)
    {
        foreach (var name in EffectiveExtraTelemetryServices())
        {
            try
            {
                if (disable)
                {
                    try
                    {
                        using var svc = new ServiceController(name);
                        if (svc.Status == ServiceControllerStatus.Running)
                        { svc.Stop(); PollForStatus(svc, ServiceControllerStatus.Stopped, 6); }
                    }
                    catch (Exception ex) { Log.Info("ServiceControl", $"Stop({name}) skipped: {ex.Message}"); }
                }
                using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}", writable: true);
                if (key == null) continue;   // not present on this machine (Intel entries on AMD)

                if (disable)
                {
                    // Record what it was BEFORE overwriting, so toggling off puts back the real
                    // value instead of a flat Manual. Several of these ship as Automatic. One
                    // already off is marked so (on No Telemetry Pro's first apply), and stays off.
                    if (key.GetValue("Start") is int current)
                    {
                        if (current != 4) CaptureServiceDefault(name, current);
                        else if (markAlreadyOff && !HasCapturedDefault(name)) MarkAlreadyOff(name);
                    }
                    key.SetValue("Start", 4, RegistryValueKind.DWord);
                }
                else
                {
                    RestoreTelemetryService(name, key);
                }
            }
            catch (Exception ex) { Log.Warn("ServiceControl", $"{(disable ? "Disable" : "Restore")} service '{name}' failed: {ex.Message}"); }
        }
    }

    private static string GetWindowsEdition()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            return key?.GetValue("EditionID") as string ?? "";
        }
        catch { return ""; }
    }

    /// <summary>True on editions where AllowTelemetry=0 is honored as the full "Security" (off) level
    /// (Enterprise, Education, IoT, Server). Home and Pro floor at the "Required" minimum.</summary>
    private static bool IsFullTelemetryOffEdition() => IsFullTelemetryOffEdition(GetWindowsEdition());

    /// <summary>Pure edition-string test, split out from the registry read so it can be unit tested.</summary>
    internal static bool IsFullTelemetryOffEdition(string edition)
    {
        var e = edition ?? string.Empty;
        return e.IndexOf("Enterprise", StringComparison.OrdinalIgnoreCase) >= 0
            || e.IndexOf("Education",  StringComparison.OrdinalIgnoreCase) >= 0
            || e.IndexOf("IoT",        StringComparison.OrdinalIgnoreCase) >= 0
            || e.IndexOf("Server",     StringComparison.OrdinalIgnoreCase) >= 0;
    }

    /// <summary>True when No Telemetry Pro is applied: the policy is off AND the telemetry services
    /// are disabled. (Reflect-state for the toggle.)</summary>
    /// <summary>
    /// True when the whole feature is still in effect: every registry value, the core telemetry
    /// services, AND the extra services. All three are registry reads, so this stays cheap enough
    /// for the UI to call on refresh.
    ///
    /// Scheduled tasks are deliberately NOT checked here: that would mean spawning schtasks once
    /// per task on every refresh. They are re-disabled whenever a re-apply runs for any other
    /// reason, and a task surviving is far rarer than a policy or service being reset.
    /// </summary>
    public bool IsNoTelemetryProEnabled() =>
        IsTelemetryRegistryOff() && AreTelemetryServicesDisabled() && AreExtraTelemetryServicesDisabled();

    /// <summary>The maximal safe telemetry kill: data-collection + inventory + input/handwriting/speech
    /// policies (Pro/Enterprise/Education honor the fuller set), the telemetry services (DiagTrack,
    /// dmwappushservice, Diagnostics Hub, Error Reporting), AND the telemetry scheduled tasks. Fully
    /// reversible; deliberately does NOT touch the hosts file or Windows Update/security channels.</summary>
    public async Task<TweakResult> SetNoTelemetryProAsync(bool on)
    {
        // Whether it was already on, read before the intent below is written: on a first apply a
        // value or service already in the off state is the user's own, on a re-apply it's ours.
        bool wasOn = false;
        try { wasOn = new SettingsService().NoTelemetryProEnabled; } catch { }

        // Record the intent BEFORE doing the work, so a crash midway still leaves startup able to
        // finish the job rather than silently leaving telemetry half-on.
        try { new SettingsService().NoTelemetryProEnabled = on; }
        catch (Exception ex) { Log.Warn("ServiceControl", $"Could not persist No Telemetry Pro intent: {ex.Message}"); }

        if (on)
        {
            ApplyTelemetryRegistry(wasOn);
            await DisableAllTelemetryServicesAsync(markAlreadyOff: !wasOn);   // DiagTrack + dmwappushservice + tasks
            await RunOnLargeStackAsync(() => { SetExtraTelemetryServices(disable: true, markAlreadyOff: !wasOn); return true; });
            InvalidateCache();
            Log.LogChange("No Telemetry Pro", "on");
            string level = IsFullTelemetryOffEdition()
                ? "Your edition honors the full off level, so diagnostics are set to Security (off)."
                : "On Home and Pro, Windows keeps a required minimum; everything else is off.";
            return TweakResult.Ok($"No Telemetry Pro on. Policies, telemetry services, error reporting, and scheduled tasks are all off. {level} Restart to fully apply.");
        }

        RestoreTelemetryRegistry(wasOn);                // each policy back to what it was before
        await RestoreTelemetryServicesAsync();          // Core/TelemetryServiceRestoreRules.cs per service
        await RunOnLargeStackAsync(() => { SetExtraTelemetryServices(disable: false, markAlreadyOff: false); SetTelemetryTasks(disable: false); return true; });
        InvalidateCache();
        Log.LogChange("No Telemetry Pro", "off");
        return TweakResult.Ok("No Telemetry Pro off. Its policies, services and scheduled tasks are back to how they were before you turned it on. Anything changed since was left as it is.");
    }

    /// <summary>Check whether all known telemetry services are currently disabled.</summary>
    public bool AreTelemetryServicesDisabled()
    {
        int disabledCount = 0;
        foreach (var svcName in TelemetryServices)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SYSTEM\CurrentControlSet\Services\{svcName}");
                if ((int)(key?.GetValue("Start") ?? 2) == 4)
                    disabledCount++;
            }
            catch (Exception ex) { Log.Warn("ServiceControl", $"AreTelemetryServicesDisabled check failed for '{svcName}': {ex.Message}"); }
        }
        return disabledCount >= TelemetryServices.Length;
    }
}
