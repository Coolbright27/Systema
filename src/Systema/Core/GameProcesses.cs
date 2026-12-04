// ════════════════════════════════════════════════════════════════════════════
// GameProcesses.cs  ·  "Is this process a game?" by where it was installed
// ════════════════════════════════════════════════════════════════════════════
//
// Systema must never change a game process: anti-cheat treats outside changes to a
// protected game (priority, efficiency mode, a CPU cap) as tampering, and Fortnite
// (EAC), BeamNG and Roblox all closed over it. Game Boost stopped touching the game
// in 0.7.282, but Launch Boost, the nap engine and Game Boost's own RAM trim still
// could. Names alone miss most games, so this recognises them by the library folder
// every store installs into, on any drive. The stores' own launchers live in sibling
// folders and are NOT games. Each feature asks it from one of its rules, never from
// a check of its own.
//
// Store installs (WindowsApps) are recognised separately: StorePackageRoot finds the package
// an executable belongs to, and IsStoreGame says whether that package ships as a game.
// IsGameInstall asks both questions at once. Launch Boost (0.7.395), Game Boost's RAM trim
// (0.7.396) and the nap engine (0.7.397) all use it.
//
// RELATED FILES
//   Core/LaunchBoostRules.cs               — Launch Boost's "Installed in a game library" rule
//   Services/TaskSleepService.SkipRules.cs — the nap engine's "Game or anti-cheat" rule
//   Services/GameBoosterService.cs         — IsGameOrAntiCheatName (by name), and the RAM
//                                            trim's TrimSkipRules
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Core;

internal static class GameProcesses
{
    /// <summary>Folders game stores install games into, matched anywhere in the path.</summary>
    private static readonly string[] LibraryFolders =
    {
        @"\steamapps\common\",            // Steam, any library on any drive
        @"\XboxGames\",                   // Game Pass / Xbox app
        @"\Epic Games\",                  // Epic
        @"\Riot Games\",                  // VALORANT, League of Legends
        @"\GOG Games\", @"\GOG Galaxy\Games\",
        @"\Ubisoft Game Launcher\games\",
        @"\EA Games\", @"\Origin Games\",
        @"\Rockstar Games\",
        @"\Roblox\Versions\",             // the Roblox player (Hyperion anti-cheat)
    };

    /// <summary>The stores' launchers, which sit inside those folders but are apps, not games.</summary>
    private static readonly string[] LauncherFolders =
    {
        @"\Epic Games\Launcher\",
        @"\Riot Games\Riot Client\",
        @"\Rockstar Games\Launcher\",
    };

    /// <summary>
    /// Apps that are never "a game we can't name", even full screen: the shell, browsers, video
    /// players, presentations, chat and meeting apps, remote desktops, recorders and launchers.
    /// Used by Game Booster's anti-cheat rule (GameBoosterService.LooksLikeGameWindow).
    /// </summary>
    internal static readonly HashSet<string> NotGamesInFront = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows and Systema (the Start menu's search box included)
        "explorer", "ApplicationFrameHost", "TextInputHost", "SearchHost", "SearchApp", "StartMenuExperienceHost",
        "ShellExperienceHost", "LockApp", "LogonUI", "Taskmgr", "mmc", "SystemSettings", "Systema",
        // Browsers
        "chrome", "msedge", "firefox", "opera", "opera_gx", "brave", "vivaldi", "iexplore", "arc", "librewolf",
        "waterfox", "chromium", "thorium", "yandex", "whale", "floorp", "zen",
        // Video and music players
        "vlc", "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64", "PotPlayer", "PotPlayer64", "PotPlayerMini", "PotPlayerMini64",
        "wmplayer", "Microsoft.Media.Player", "Video.UI", "mpv", "kodi", "Plex", "PlexMediaPlayer", "Spotify", "iTunes",
        "AppleTV", "stremio",
        // Documents and presentations
        "POWERPNT", "WINWORD", "EXCEL", "OUTLOOK", "olk", "ONENOTE", "AcroRd32", "Acrobat", "FoxitPDFReader", "SumatraPDF",
        // Chat and meetings
        "Discord", "Teams", "ms-teams", "Zoom", "slack", "Telegram", "WhatsApp", "Signal", "Skype",
        // Remote desktop and streaming hosts
        "mstsc", "msrdc", "AnyDesk", "TeamViewer", "parsecd", "Moonlight",
        // Recording / streaming tools
        "obs64", "obs32", "Streamlabs OBS", "XSplit.Core",
        // Game launchers are not the game
        "steam", "steamwebhelper", "EpicGamesLauncher", "Battle.net", "RiotClientServices", "RiotClientUx",
        "EADesktop", "UbisoftConnect", "upc", "GalaxyClient", "Overwolf",
        // Viewers and editors
        "Microsoft.Photos", "PhotosApp", "mspaint", "Photoshop", "Code", "devenv", "notepad", "notepad++",
    };

    /// <summary>True when an executable path is inside a game library (and not a store's launcher).</summary>
    internal static bool IsGamePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        foreach (var l in LauncherFolders)
            if (path.Contains(l, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var f in LibraryFolders)
            if (path.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    // ── Store installs ───────────────────────────────────────────────────────
    // The Microsoft Store installs apps AND games into WindowsApps, one folder per package, on
    // whichever drive you picked. Xbox (GDK) games carry a MicrosoftGame.config at the package
    // root. Checked on a real PC: the Store copies of Fortnite, Roblox, Minecraft and Among Us all
    // do, and so does the Minecraft Launcher, which ships as a game package and is treated as one.
    // Games the Xbox app installs into an XboxGames folder are matched by IsGamePath above.

    private const string StoreFolder = @"\WindowsApps\";

    /// <summary>The Store package folder an executable is installed in (…\WindowsApps\&lt;package&gt;),
    /// or null when it wasn't installed from the Store.</summary>
    internal static string? StorePackageRoot(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        int at = path.IndexOf(StoreFolder, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        int start = at + StoreFolder.Length;
        int end   = path.IndexOf('\\', start);
        return end > start ? path[..end] : null;   // a file sitting in WindowsApps itself isn't in a package
    }

    /// <summary>True for an executable inside a Store package that ships as a game (it has a
    /// MicrosoftGame.config). Reads whether one file exists, and only for Store installs.</summary>
    internal static bool IsStoreGame(string? path) =>
        StorePackageRoot(path) is { } root && File.Exists(Path.Combine(root, "MicrosoftGame.config"));

    /// <summary>
    /// Installed as a game, by either route: a game library folder (<see cref="IsGamePath"/>) or a
    /// Store package that ships as a game (<see cref="IsStoreGame"/>). This covers every process a
    /// game brings along, not only the one with the game's name: the Store copy of Roblox runs
    /// RobloxCrashHandler next to the player, and Store games start through gamelaunchhelper.
    /// </summary>
    internal static bool IsGameInstall(string? path) => IsGamePath(path) || IsStoreGame(path);
}
