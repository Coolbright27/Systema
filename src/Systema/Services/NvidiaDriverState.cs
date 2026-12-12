// ════════════════════════════════════════════════════════════════════════════
// NvidiaDriverState.cs  ·  What Systema knows about the NVIDIA driver, so it doesn't keep asking
// ════════════════════════════════════════════════════════════════════════════
//
// Asking the NVIDIA driver anything (NVAPI) wakes a laptop's NVIDIA GPU, and before 0.7.405 Systema
// asked all the time (see Core/NvidiaDriverRules.cs for the list and the user's words). Now it
// remembers the driver's answers, saved so they survive a restart, and asks again only when the read
// rules say so: you asked, nothing is known yet, a different driver is installed, or NVIDIA's
// settings files changed since (the NVIDIA app or a driver update wrote them). Whether those happened
// is read from the files' write time and the driver's version in the registry. Neither touches the GPU.
//
// Systema's own writes (your choices, a laptop's saved power mode put back) are remembered with the
// files' write time after the write, so they never read as someone else's change.
//
// Windows tells Systema when NVIDIA's settings files change (WatchSettings): no polling, no timer
// running while nothing happens.
// ════════════════════════════════════════════════════════════════════════════

using System.IO;
using System.Text.Json;
using Microsoft.Win32;
using Systema.Core;

namespace Systema.Services;

/// <summary>What Systema last read from, or wrote to, the NVIDIA driver.</summary>
public sealed record NvidiaKnown(
    /// <summary>The driver answered (NVAPI loads and initializes).</summary>
    bool   Available,
    /// <summary>Power management mode (PREFERRED_PSTATE); Optimal power when it was never set.</summary>
    uint   PowerMode,
    /// <summary>The power mode came from the driver, not the fallback.</summary>
    bool   PowerModePresent,
    /// <summary>Max Frame Rate; 0 = no cap.</summary>
    int    FpsCap,
    /// <summary>GPU architecture id; 0 when unknown.</summary>
    uint   Architecture,
    /// <summary>Driver version as NVAPI reports it (e.g. 62147); 0 when unknown.</summary>
    uint   DriverNumber,
    /// <summary>The NVIDIA adapters' driver versions from the registry, at the time of the read.</summary>
    string DriverVersion,
    /// <summary>NVIDIA's settings files' newest write time (ticks), at the read or Systema's last write.</summary>
    long   SettingsStamp)
{
    public static NvidiaKnown Unavailable { get; } =
        new(false, NvapiService.PStateOptimalPower, false, 0, 0, 0, "", 0);
}

public static class NvidiaDriverState
{
    private static readonly LoggerService _log = LoggerService.Instance;
    private static readonly object Gate = new();

    private static NvidiaKnown? _known;
    private static bool _loaded;
    private static DateTime _lastOwnWriteUtc = DateTime.MinValue;

    // ── Facts that never touch the GPU ───────────────────────────────────────

    internal static string SettingsFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NVIDIA Corporation", "Drs");

    /// <summary>
    /// The newest write time of NVIDIA's settings database (nvdrsdb*.bin and nvdrssel.bin), 0 when
    /// there's none. Read on the dev PC: those change only when settings are written; the lock file
    /// never changes, and nvAppTimestamps is the NVIDIA app noting launches, so both are ignored.
    /// </summary>
    internal static long SettingsStampNow()
    {
        try
        {
            if (!Directory.Exists(SettingsFolder)) return 0;
            long newest = 0;
            foreach (string f in Directory.EnumerateFiles(SettingsFolder))
            {
                string name = Path.GetFileName(f);
                bool settings = (name.StartsWith("nvdrsdb", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
                             || name.Equals("nvdrssel.bin", StringComparison.OrdinalIgnoreCase);
                if (!settings) continue;
                long t = File.GetLastWriteTimeUtc(f).Ticks;
                if (t > newest) newest = t;
            }
            return newest;
        }
        catch { return 0; }
    }

    /// <summary>
    /// The NVIDIA display adapters' driver versions from the registry (every NVIDIA adapter key,
    /// leftovers included, so an update always changes the answer).
    /// </summary>
    internal static string DriverVersionNow()
    {
        try
        {
            using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (cls == null) return "";
            var versions = new List<string>();
            foreach (string sub in cls.GetSubKeyNames())
            {
                if (sub.Length != 4 || !sub.All(char.IsDigit)) continue;
                try
                {
                    using var k = cls.OpenSubKey(sub);
                    string id       = k?.GetValue("MatchingDeviceId") as string ?? "";
                    string provider = k?.GetValue("ProviderName") as string ?? "";
                    if (id.IndexOf("ven_10de", StringComparison.OrdinalIgnoreCase) < 0 &&
                        provider.IndexOf("nvidia", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    versions.Add($"{sub}={k?.GetValue("DriverVersion")}");
                }
                catch { /* a key this process can't read isn't an NVIDIA driver it can use */ }
            }
            return string.Join(";", versions);
        }
        catch { return ""; }
    }

    private static bool RightAfterOwnWrite() => DateTime.UtcNow - _lastOwnWriteUtc < NvidiaDriverRules.OwnWriteWindow;

    // ── What's known ─────────────────────────────────────────────────────────

    /// <summary>
    /// What Systema knows about the driver, asking it first only when Core/NvidiaDriverRules.cs
    /// (read rules) says so, in one session. Call it off the UI thread: a read wakes the GPU, which
    /// can take a moment.
    /// </summary>
    public static NvidiaKnown Get(bool userAsked = false)
    {
        lock (Gate)
        {
            EnsureLoaded();
            long   stamp  = SettingsStampNow();
            string driver = DriverVersionNow();
            var d = NvidiaDriverRules.DecideRead(new NvidiaReadFacts(
                UserAsked:          userAsked,
                NothingKnown:       _known == null,
                DriverChanged:      _known != null && _known.DriverVersion != driver,
                SettingsChanged:    _known != null && _known.SettingsStamp != stamp,
                RightAfterOwnWrite: RightAfterOwnWrite()));

            switch (d.Action)
            {
                case NvidiaReadAction.Read:
                    var read = NvapiService.ReadAll();
                    _known = read with { DriverVersion = driver, SettingsStamp = SettingsStampNow() };
                    Save();
                    _log.Info("NvidiaDriverState",
                        $"Asked the NVIDIA driver ({d.Rule}): available={_known.Available}, power mode {_known.PowerMode}" +
                        $"{(_known.PowerModePresent ? "" : " (never set)")}, FPS cap {_known.FpsCap}, arch 0x{_known.Architecture:X}, driver {_known.DriverNumber}");
                    break;

                case NvidiaReadAction.AdoptOwnWrite:
                    _known = _known! with { SettingsStamp = stamp };
                    Save();
                    break;
            }
            return _known ?? NvidiaKnown.Unavailable;
        }
    }

    /// <summary>
    /// What Systema knows, WITHOUT ever asking the driver, and whether it's still current (same
    /// driver, NVIDIA's settings files unchanged or only changed by Systema's own write).
    /// </summary>
    public static (NvidiaKnown? Known, bool Current) Peek()
    {
        lock (Gate)
        {
            EnsureLoaded();
            if (_known == null) return (null, false);
            bool current = _known.DriverVersion == DriverVersionNow()
                        && (_known.SettingsStamp == SettingsStampNow() || RightAfterOwnWrite());
            return (_known, current);
        }
    }

    /// <summary>
    /// After Systema wrote a setting: remember it, with NVIDIA's settings files' time after the write,
    /// so the write doesn't read as someone else's change. With nothing known yet it's left that way,
    /// so the next look reads everything once instead of trusting half a picture.
    /// </summary>
    public static void NoteWrite(uint? powerMode = null, int? fpsCap = null)
    {
        lock (Gate)
        {
            EnsureLoaded();
            _lastOwnWriteUtc = DateTime.UtcNow;
            if (_known == null) return;
            var k = _known;
            if (powerMode is uint pm) k = k with { PowerMode = pm, PowerModePresent = true };
            if (fpsCap is int fc)     k = k with { FpsCap = fc };
            _known = k with { Available = true, DriverVersion = DriverVersionNow(), SettingsStamp = SettingsStampNow() };
            Save();
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        _loaded = true;
        try
        {
            string json = new SettingsService().NvidiaDriverKnown;
            _known = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<NvidiaKnown>(json);
        }
        catch { _known = null; }
    }

    private static void Save()
    {
        try { new SettingsService().NvidiaDriverKnown = _known == null ? "" : JsonSerializer.Serialize(_known); }
        catch (Exception ex) { _log.Warn("NvidiaDriverState", $"Saving what's known about the NVIDIA driver failed: {ex.Message}"); }
    }

    // ── Windows reports changes to NVIDIA's settings files ───────────────────

    /// <summary>How long after the last reported change the files are looked at (a save writes several).</summary>
    internal static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(5);

    private static FileSystemWatcher? _watcher;
    private static System.Threading.Timer? _settle;
    private static readonly List<Action> _onSomeoneElseChanged = new();

    /// <summary>
    /// Windows tells Systema when NVIDIA's settings files change: no polling. A few seconds after the
    /// last change, if they hold something Systema didn't write (settings rules),
    /// <paramref name="someoneElseChanged"/> runs.
    /// </summary>
    public static void WatchSettings(Action someoneElseChanged)
    {
        lock (Gate)
        {
            _onSomeoneElseChanged.Add(someoneElseChanged);
            if (_watcher != null || !Directory.Exists(SettingsFolder)) return;
            try
            {
                _watcher = new FileSystemWatcher(SettingsFolder)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
                    IncludeSubdirectories = false,
                };
                _watcher.Changed += (_, _) => Settle();
                _watcher.Created += (_, _) => Settle();
                _watcher.Deleted += (_, _) => Settle();
                _watcher.Renamed += (_, _) => Settle();
                _watcher.Error   += (_, _) => Settle();
                _watcher.EnableRaisingEvents = true;
            }
            catch (Exception ex)
            {
                _watcher = null;
                _log.Warn("NvidiaDriverState", $"Watching NVIDIA's settings files isn't possible here: {ex.Message}");
            }
        }
    }

    public static void UnwatchSettings(Action someoneElseChanged)
    {
        lock (Gate) _onSomeoneElseChanged.Remove(someoneElseChanged);
    }

    /// <summary>Re-armed by every reported change, so it looks once, after the last one.</summary>
    private static void Settle()
    {
        lock (Gate)
        {
            _settle ??= new System.Threading.Timer(_ => SettingsSettled(), null, Timeout.Infinite, Timeout.Infinite);
            _settle.Change(SettleDelay, Timeout.InfiniteTimeSpan);
        }
    }

    private static void SettingsSettled()
    {
        Action[] callbacks;
        lock (Gate)
        {
            EnsureLoaded();
            long stamp = SettingsStampNow();
            var d = NvidiaDriverRules.DecideSettingsChange(new SettingsChangeFacts(
                Changed:            _known == null || _known.SettingsStamp != stamp,
                RightAfterOwnWrite: RightAfterOwnWrite()));
            if (d.Action == SettingsChangeAction.AdoptOwnWrite && _known != null)
            {
                _known = _known with { SettingsStamp = stamp };
                Save();
            }
            if (d.Action != SettingsChangeAction.SomeoneElseChangedThem) return;
            _log.Info("NvidiaDriverState", $"NVIDIA's settings files changed ({d.Rule})");
            callbacks = _onSomeoneElseChanged.ToArray();
        }
        foreach (var c in callbacks)
        {
            try { c(); }
            catch (Exception ex) { _log.Warn("NvidiaDriverState", $"Reacting to NVIDIA's settings change failed: {ex.Message}"); }
        }
    }
}
