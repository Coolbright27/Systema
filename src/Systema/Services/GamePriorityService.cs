// ════════════════════════════════════════════════════════════════════════════
// GamePriorityService.cs  ·  Game Boost's "Raise game priority" (on by default, with a warning)
// ════════════════════════════════════════════════════════════════════════════
//
// The ONE place Systema changes a game process, and only while the option is on. The Game
// Booster page warns that some games may misbehave or close: 0.7.281 did this for every game
// and anti-cheat force-closed Fortnite (EAC), BeamNG and Roblox, so 0.7.282 removed it. The user
// asked for it back on 2026-11-29 aimed at the real game process(es), never its launcher or
// anti-cheat: an opt-in at first, on by default since 0.7.390 (the user's call, "works with most
// games"). Which processes those are is Core/GamePriorityRules.cs.
//
// "The highest Windows allows, never realtime", per resource:
//   CPU      High priority class (only Realtime is above it), and efficiency mode (EcoQoS) off
//   Disk     I/O priority High
//   GPU      scheduling priority High (D3DKMT class 4; Realtime is 5)
//   Memory   page priority Normal, which is the highest Windows has
//   Network  a QoS policy marking the game's traffic DSCP 46 ("expedited"), in Windows' temporary
//            policy store (gone after a restart anyway). Routers with QoS put it first; Windows
//            itself has no per-app network priority.
// Never Realtime, at any point: what's recorded to put back is never Realtime either, and while
// a game is raised Launch Boost leaves it alone (BoostedGameRegistry.IsRaisedGame), so its 40-second
// GPU Realtime and its restore to Normal can't touch the game mid-boost.
// Every change is read back and logged. While the boost lasts, a keeper looks once a second and
// puts the game's levels back if something moved it off High (Minecraft for Windows drops itself
// to Normal each time it comes to the front); Core/GamePriorityRules.DecideKeep decides. Everything
// is put back when the boost ends. A game that's still running when Systema stops keeps its
// priority until it closes (it dies with it); a leftover network policy is removed the next time
// Systema starts.
// ════════════════════════════════════════════════════════════════════════════

using System.Diagnostics;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using Systema.Core;

namespace Systema.Services;

internal sealed class GamePriorityService
{
    private static readonly LoggerService Log = LoggerService.Instance;
    private readonly object _gate = new();

    /// <summary>What each raised process had before (so the boost's end puts exactly that back), and
    /// the handle kept open while it's raised, so the keeper checks it without opening the game again.</summary>
    private sealed record Original(string Name, uint CpuClass, int? Io, uint? Memory, int? Gpu, IntPtr Handle);
    private readonly Dictionary<int, Original> _raised = new();
    private readonly Dictionary<int, int> _setBacks = new();   // times each was set back and kept at High
    private readonly HashSet<string> _networkPrograms = new(StringComparer.OrdinalIgnoreCase);

    internal const string NetworkPolicyPrefix = "Systema - Raise game priority";

    // Open from the boost's start until its end. A later pass (processes the game starts while it
    // loads) that arrives after the boost ended does nothing, so nothing is raised with no one left
    // to put it back.
    private bool _open;

    // The keeper holds a raised game at High for the whole boost. Minecraft for Windows dropped back
    // to Normal every time it came to the front: something outside Systema resets it then (the game
    // itself, or Windows handling it as a Store app), seen on the dev PC with Systema logging nothing.
    // Checked every second on the handle already open, and written only when it was set back.
    private System.Threading.Timer? _keeper;
    internal const int KeepEveryMs = 1000;

    /// <summary>A boost with "Raise game priority" on has started.</summary>
    public void BeginSession()
    {
        lock (_gate)
        {
            _open = true;
            _keeper ??= new System.Threading.Timer(_ => Keep(), null, KeepEveryMs, KeepEveryMs);
        }
    }

    // ── Raising ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Raises the game's processes (Core/GamePriorityRules.cs picks them). Safe to call again
    /// during the boost: processes already raised are skipped, so a second pass picks up the ones
    /// a game starts while it loads. Returns how many were raised this time.
    /// </summary>
    public int Raise(int gamePid, string gameName)
    {
        lock (_gate)
        {
            if (!_open) return 0;
            string? gameFile = ImagePath(gamePid);
            string? gameFolder = gameFile == null ? null : Path.GetDirectoryName(gameFile);
            int raised = 0;

            foreach (var (pid, parentPid, name) in Snapshot())
            {
                if (_raised.ContainsKey(pid)) continue;   // raised already: the keeper looks after it
                bool isTheGame = pid == gamePid;
                bool startedByGame = parentPid == gamePid && pid != gamePid;
                // Only the game, its own children and copies of its program are worth a path look-up.
                string? file = isTheGame ? gameFile : (startedByGame || NameMatches(name, gameFile) ? ImagePath(pid) : null);
                if (!isTheGame && file == null) continue;

                var decision = GamePriorityRules.DecideProcess(new GameProcessFacts(
                    IsTheGame:            isTheGame,
                    SameProgramAsTheGame: !isTheGame && gameFile != null && string.Equals(file, gameFile, StringComparison.OrdinalIgnoreCase),
                    StartedByTheGame:     startedByGame,
                    InGameFolder:         GamePriorityRules.InFolder(file, gameFolder),
                    IsAntiCheat:          GamePriorityRules.IsAntiCheatName(name),
                    IsLauncher:           GamePriorityRules.IsLauncherName(name),
                    IsHelper:             GamePriorityRules.IsHelperName(name)));
                if (!decision.Raise)
                {
                    if (isTheGame || startedByGame)
                        Log.Info("GamePriority", $"Raise game priority: left {name} ({pid}) alone ({decision.Rule}).");
                    continue;
                }

                if (RaiseOne(pid, name, decision.Rule)) raised++;
                if (file != null) RaiseNetwork(Path.GetFileName(file));
            }
            return raised;
        }
    }

    private bool RaiseOne(int pid, string name, string why)
    {
        IntPtr h = OpenProcess(PROCESS_SET_INFORMATION | PROCESS_QUERY_INFORMATION, false, pid);
        if (h == IntPtr.Zero)
        {
            // A protected game (most anti-cheat titles) refuses outside changes: nothing done, fine.
            Log.Warn("GamePriority", $"Raise game priority: Windows didn't let Systema change {name} ({pid}), error {Marshal.GetLastWin32Error()}. Its CPU, disk, GPU and memory priorities stay as they were.");
            return false;
        }
        try
        {
            var original = new Original(name, NeverRealtime(GetPriorityClass(h)), ReadIo(h), ReadMemory(h), NeverRealtimeGpu(ReadGpu(h)), h);
            _raised[pid] = original;   // recorded before anything changes
            BoostedGameRegistry.MarkRaisedGame(pid);   // Launch Boost leaves it alone from here on

            var (cpu, eco, gpuRc) = ApplyHigh(h);

            // Read back what really took, so the log says what happened rather than what was asked.
            Log.Info("GamePriority",
                $"Raise game priority: {name} ({pid}, {why}): CPU {Describe(GetPriorityClass(h))}{(cpu ? "" : " (refused)")}, " +
                $"disk {IoName(ReadIo(h))}, GPU {GpuName(ReadGpu(h))}{(gpuRc == 0 ? "" : $" (refused, {gpuRc:X})")}, " +
                $"memory {MemoryName(ReadMemory(h))}, efficiency mode {(eco ? "off" : "unchanged")}.");
            return true;   // the handle stays open while it's raised: the keeper and the put-back use it
        }
        catch (Exception ex)
        {
            // Recorded already: it's kept and put back with the rest. Not recorded: nothing changed.
            bool recorded = _raised.ContainsKey(pid);
            if (!recorded) CloseHandle(h);
            Log.Warn("GamePriority", $"Raise game priority: {name} ({pid}) failed: {ex.Message}");
            return recorded;
        }
    }

    /// <summary>The game's levels: the highest Windows allows short of Realtime, on every resource.</summary>
    private static (bool Cpu, bool Eco, int GpuRc) ApplyHigh(IntPtr h)
    {
        bool cpu = SetPriorityClass(h, HIGH_PRIORITY_CLASS);
        bool eco = SetEfficiencyModeOff(h);
        int io   = IO_PRIORITY_HIGH;
        NtSetInformationProcess(h, ProcessIoPriority, ref io, sizeof(int));
        var mem  = new MEMORY_PRIORITY_INFORMATION { MemoryPriority = MEMORY_PRIORITY_NORMAL };
        SetProcessInformation(h, ProcessMemoryPriority, ref mem, Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>());
        int gpuRc = SafeSetGpu(h, D3DKMT_PRIORITY_HIGH);
        return (cpu, eco, gpuRc);
    }

    /// <summary>
    /// Every second while the boost lasts, Core/GamePriorityRules.DecideKeep for each raised process:
    /// one that's closed is let go, one still at High is left alone (nothing written), and one moved
    /// off High gets the game's levels again. The first move is logged and the rest are counted
    /// (reported when the boost ends), so a game that resets itself at every alt-tab doesn't flood
    /// the log.
    /// </summary>
    private void Keep()
    {
        // Never waits: while a pass (or its network step) holds the lock, this tick is skipped, so
        // timer ticks can't pile up thread-pool threads behind it.
        if (!Monitor.TryEnter(_gate)) return;
        try
        {
            if (!_open) return;
            foreach (var (pid, o) in _raised.ToList())
            {
                try
                {
                    bool closed = HasExited(o.Handle);
                    uint now = closed ? 0 : GetPriorityClass(o.Handle);
                    var decision = GamePriorityRules.DecideKeep(new GameKeepFacts(Closed: closed, AtHigh: now == HIGH_PRIORITY_CLASS));
                    switch (decision.Action)
                    {
                        case GameKeepAction.LetGo:
                            CloseHandle(o.Handle);
                            _raised.Remove(pid);
                            BoostedGameRegistry.UnmarkRaisedGame(pid);
                            break;

                        case GameKeepAction.RaiseAgain:
                            ApplyHigh(o.Handle);
                            int times = _setBacks.TryGetValue(pid, out int n) ? n + 1 : 1;
                            _setBacks[pid] = times;
                            if (times == 1)
                                Log.Info("GamePriority",
                                    $"Raise game priority: {o.Name} ({pid}) was moved to {Describe(now)} by something outside Systema " +
                                    $"({decision.Rule}); it's kept at High for the rest of the boost.");
                            break;
                    }
                }
                catch { /* refused this once: tried again next second */ }
            }
        }
        finally { Monitor.Exit(_gate); }
    }

    // A failed read counts as closed: the handle is no use for keeping it raised either way.
    private static bool HasExited(IntPtr h) => !GetExitCodeProcess(h, out uint code) || code != STILL_ACTIVE;

    // ── Putting it back ───────────────────────────────────────────────────────

    /// <summary>Puts back everything raised (processes still running) and removes the network policy.</summary>
    public void Restore()
    {
        System.Threading.Timer? keeper;
        lock (_gate)
        {
            _open = false;   // a Keep() that starts from here on does nothing
            keeper = _keeper;
            _keeper = null;
        }
        keeper?.Dispose();

        lock (_gate)
        {
            foreach (var (pid, o) in _raised)
            {
                IntPtr h = o.Handle;
                try
                {
                    if (HasExited(h)) continue;   // closed with the game: nothing to put back
                    SetPriorityClass(h, o.CpuClass);
                    SetEfficiencyModeDefault(h);
                    if (o.Io is int io) NtSetInformationProcess(h, ProcessIoPriority, ref io, sizeof(int));
                    if (o.Memory is uint m)
                    {
                        var mem = new MEMORY_PRIORITY_INFORMATION { MemoryPriority = m };
                        SetProcessInformation(h, ProcessMemoryPriority, ref mem, Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>());
                    }
                    if (o.Gpu is int g) SafeSetGpu(h, g);
                    string kept = _setBacks.TryGetValue(pid, out int n) ? $" During the boost it was moved off High {n} time(s), and put back each time." : "";
                    Log.Info("GamePriority", $"Raise game priority: {o.Name} ({pid}) put back.{kept}");
                }
                catch (Exception ex) { Log.Warn("GamePriority", $"Putting back {o.Name} ({pid}) failed: {ex.Message}"); }
                finally { CloseHandle(h); }
            }
            _raised.Clear();
            _setBacks.Clear();
            BoostedGameRegistry.ClearRaisedGames();

            if (_networkPrograms.Count > 0)
            {
                int removed = RemoveNetworkPolicies();
                Log.Info("GamePriority", $"Raise game priority: network policy removed ({removed}).");
                _networkPrograms.Clear();
                try { new SettingsService().GameBoosterNetworkPolicyLeft = false; } catch { }
            }
        }
    }

    /// <summary>
    /// At startup: removes a network policy a session that never ended left behind (Systema was
    /// stopped mid-boost). Only looks when one was made, so a normal start costs nothing.
    /// </summary>
    public static void RemoveLeftoverNetworkPolicies()
    {
        try
        {
            var settings = new SettingsService();
            if (!settings.GameBoosterNetworkPolicyLeft) return;
            int removed = RemoveNetworkPolicies();
            settings.GameBoosterNetworkPolicyLeft = false;
            Log.Info("GamePriority", $"Raise game priority: removed {removed} network policy(ies) left by a boost that didn't end.");
        }
        catch (Exception ex) { Log.Warn("GamePriority", $"Leftover network policy check failed: {ex.Message}"); }
    }

    // ── Network: a QoS policy for the game's program ─────────────────────────

    private void RaiseNetwork(string program)
    {
        if (!_networkPrograms.Add(program)) return;
        string policy = NetworkPolicyName(program);
        try
        {
            // Written first, so a Systema that stops before the boost ends still cleans up next start.
            try { new SettingsService().GameBoosterNetworkPolicyLeft = true; } catch { }
            var scope = new ManagementScope(@"\\.\root\StandardCimv2");
            scope.Connect();
            using var cls  = new ManagementClass(scope, new ManagementPath("MSFT_NetQosPolicySettingData"), null);
            using var inst = cls.CreateInstance();
            inst["Name"]                      = policy;
            inst["AppPathNameMatchCondition"] = program;
            inst["DSCPAction"]                = (sbyte)46;   // expedited forwarding, the highest everyday class
            inst["NetworkProfile"]            = 7u;           // domain, private and public
            inst["Precedence"]                = 127u;
            var context = new ManagementNamedValueCollection { { "PolicyStore", "ActiveStore" } };
            inst.Put(new PutOptions(context, TimeSpan.FromSeconds(10), false, PutType.CreateOnly));

            bool there = NetworkPolicyNames("ActiveStore").Contains(policy);
            Log.Info("GamePriority", there
                ? $"Raise game priority: {program}'s internet traffic is marked high priority (DSCP 46)."
                : $"Raise game priority: Windows took the network policy for {program} but it isn't listed; left as is.");
        }
        catch (ManagementException ex) when (ex.ErrorCode == ManagementStatus.AlreadyExists)
        {
            // Left by a boost whose clean-up didn't finish: it's the same policy, so it's working.
            Log.Info("GamePriority", $"Raise game priority: {program}'s internet traffic is already marked high priority (DSCP 46).");
        }
        catch (Exception ex)
        {
            Log.Warn("GamePriority", $"Raise game priority: couldn't mark {program}'s internet traffic: {ex.Message}");
        }
    }

    // Windows refuses a QoS policy name with any of \ ( ) / # * [ ] in it, as "Invalid parameter".
    // 0.7.385 to 0.7.388 put the program in brackets, so the network step never worked (Minecraft,
    // 2026-11-30). A program whose own name has one of them gets "_" in the policy name only.
    private const string NotInPolicyNames = @"\()/#*[]";

    internal static string NetworkPolicyName(string program)
    {
        var name = new System.Text.StringBuilder(program.Length);
        foreach (char c in program) name.Append(NotInPolicyNames.Contains(c) ? '_' : c);
        return $"{NetworkPolicyPrefix} - {name}";
    }

    /// <summary>Removes Systema's game network policies, from the temporary store and (in case a
    /// Windows build ignored the store asked for) the saved one. Also run at startup.</summary>
    public static int RemoveNetworkPolicies()
    {
        int removed = 0;
        foreach (var store in new[] { "ActiveStore", "localhost" })
        {
            try
            {
                var context = new ManagementNamedValueCollection { { "PolicyStore", store } };
                foreach (var policy in NetworkPolicies(context))
                    using (policy)
                    {
                        if ((policy["Name"] as string)?.StartsWith(NetworkPolicyPrefix, StringComparison.Ordinal) != true) continue;
                        policy.Delete(new DeleteOptions(context, TimeSpan.FromSeconds(10)));
                        removed++;
                    }
            }
            catch (Exception ex) { Log.Info("GamePriority", $"Network policies in {store} not checked: {ex.Message}"); }
        }
        return removed;
    }

    private static HashSet<string> NetworkPolicyNames(string store)
    {
        var context = new ManagementNamedValueCollection { { "PolicyStore", store } };
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var policy in NetworkPolicies(context))
            using (policy)
                if (policy["Name"] is string n) names.Add(n);
        return names;
    }

    private static List<ManagementObject> NetworkPolicies(ManagementNamedValueCollection context)
    {
        var scope = new ManagementScope(@"\\.\root\StandardCimv2");
        scope.Connect();
        using var searcher = new ManagementObjectSearcher(scope,
            new ObjectQuery("SELECT * FROM MSFT_NetQosPolicySettingData"), new System.Management.EnumerationOptions { Context = context });
        return searcher.Get().Cast<ManagementObject>().ToList();
    }

    // ── Processes ─────────────────────────────────────────────────────────────

    private static bool NameMatches(string name, string? gameFile) =>
        gameFile != null && string.Equals(name, Path.GetFileNameWithoutExtension(gameFile), StringComparison.OrdinalIgnoreCase);

    /// <summary>Every process with its parent (Toolhelp snapshot: one call, no WMI).</summary>
    private static List<(int Pid, int ParentPid, string Name)> Snapshot()
    {
        var list = new List<(int, int, string)>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return list;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                list.Add(((int)e.th32ProcessID, (int)e.th32ParentProcessID, Path.GetFileNameWithoutExtension(e.szExeFile)));
        }
        finally { CloseHandle(snap); }
        return list;
    }

    private static string? ImagePath(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    // ── Reading and naming the levels ─────────────────────────────────────────

    private static int? ReadIo(IntPtr h) =>
        NtQueryInformationProcess(h, ProcessIoPriority, out int io, sizeof(int), out _) == 0 ? io : null;

    private static uint? ReadMemory(IntPtr h) =>
        GetProcessInformation(h, ProcessMemoryPriority, out MEMORY_PRIORITY_INFORMATION m, Marshal.SizeOf<MEMORY_PRIORITY_INFORMATION>())
            ? m.MemoryPriority : null;

    private static int? ReadGpu(IntPtr h)
    {
        try { return D3DKMTGetProcessSchedulingPriorityClass(h, out int g) == 0 ? g : null; }
        catch { return null; }
    }

    private static int SafeSetGpu(IntPtr h, int level)
    {
        try { return D3DKMTSetProcessSchedulingPriorityClass(h, level); }
        catch { return -1; }   // no D3D device in this process, or no driver support
    }

    private static bool SetEfficiencyModeOff(IntPtr h)
    {
        // ControlMask set, StateMask clear: "never throttle this one", the opposite of EcoQoS.
        var s = new PROCESS_POWER_THROTTLING_STATE
        {
            Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = 0,
        };
        return SetProcessInformation(h, ProcessPowerThrottling, ref s, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
    }

    private static void SetEfficiencyModeDefault(IntPtr h)
    {
        var s = new PROCESS_POWER_THROTTLING_STATE { Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION };   // Windows decides again
        SetProcessInformation(h, ProcessPowerThrottling, ref s, Marshal.SizeOf<PROCESS_POWER_THROTTLING_STATE>());
    }

    // The game never ends up at Realtime. What's "put back" afterwards is never Realtime either:
    // Launch Boost gives a launching app GPU Realtime for its first 40 seconds, and if that app was
    // the game, its original would otherwise be recorded (and restored) as Realtime.
    internal static uint NeverRealtime(uint cls) => cls == 0x100 ? NORMAL_PRIORITY_CLASS : cls;
    internal static int? NeverRealtimeGpu(int? gpu) => gpu >= 5 ? D3DKMT_PRIORITY_NORMAL : gpu;

    private static string Describe(uint cls) => cls switch
    {
        HIGH_PRIORITY_CLASS         => "High",
        ABOVE_NORMAL_PRIORITY_CLASS => "Above normal",
        NORMAL_PRIORITY_CLASS       => "Normal",
        0x4000                      => "Below normal",
        0x40                        => "Idle",
        0x100                       => "Realtime",
        _                           => $"0x{cls:X}",
    };

    private static string IoName(int? io) => io switch { 3 => "High", 2 => "Normal", 1 => "Low", 0 => "Very low", null => "unknown", _ => io.ToString()! };
    private static string GpuName(int? g) => g switch { 4 => "High", 3 => "Above normal", 2 => "Normal", 5 => "Realtime", null => "unknown", _ => g.ToString()! };
    private static string MemoryName(uint? m) => m switch { 5 => "Normal (highest)", null => "unknown", _ => m.ToString()! };

    // ── Native ────────────────────────────────────────────────────────────────

    private const uint PROCESS_SET_INFORMATION           = 0x0200;
    private const uint PROCESS_QUERY_INFORMATION         = 0x0400;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint HIGH_PRIORITY_CLASS               = 0x80;      // the highest below Realtime
    private const uint ABOVE_NORMAL_PRIORITY_CLASS       = 0x8000;
    private const uint NORMAL_PRIORITY_CLASS             = 0x20;
    private const int  ProcessIoPriority                 = 33;        // NtSetInformationProcess class
    private const int  IO_PRIORITY_HIGH                  = 3;         // Critical (4) is the kernel's
    private const int  ProcessMemoryPriority             = 0;         // SetProcessInformation classes
    private const int  ProcessPowerThrottling            = 4;
    private const uint MEMORY_PRIORITY_NORMAL            = 5;         // the highest page priority
    private const int  D3DKMT_PRIORITY_HIGH              = 4;         // Realtime is 5: never used here
    private const int  D3DKMT_PRIORITY_NORMAL            = 2;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1;
    private const uint PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;
    private const uint TH32CS_SNAPPROCESS                = 0x2;
    private const uint STILL_ACTIVE                      = 259;       // GetExitCodeProcess while it runs

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_PRIORITY_INFORMATION { public uint MemoryPriority; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_POWER_THROTTLING_STATE { public uint Version; public uint ControlMask; public uint StateMask; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint    dwSize;
        public uint    cntUsage;
        public uint    th32ProcessID;
        public UIntPtr th32DefaultHeapID;
        public uint    th32ModuleID;
        public uint    cntThreads;
        public uint    th32ParentProcessID;
        public int     pcPriClassBase;
        public uint    dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string  szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint GetPriorityClass(IntPtr process);

    [DllImport("kernel32.dll")]
    private static extern bool GetExitCodeProcess(IntPtr process, out uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref MEMORY_PRIORITY_INFORMATION info, int size);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PROCESS_POWER_THROTTLING_STATE info, int size);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessInformation(IntPtr process, int infoClass, out MEMORY_PRIORITY_INFORMATION info, int size);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationProcess(IntPtr process, int infoClass, ref int info, int size);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, out int info, int size, out int returned);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTSetProcessSchedulingPriorityClass(IntPtr process, int priorityClass);

    [DllImport("gdi32.dll")]
    private static extern int D3DKMTGetProcessSchedulingPriorityClass(IntPtr process, out int priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, System.Text.StringBuilder name, ref int size);
}
