// ════════════════════════════════════════════════════════════════════════════
// NetworkUsageSampler.cs  ·  How much each process is using the internet
// ════════════════════════════════════════════════════════════════════════════
//
// "Keep busy apps awake" (Core/BusyAppRules.cs) counts internet use as work: a download in a
// game launcher left in the tray, a sync, an upload. Windows keeps byte counts per TCP connection
// when asked to (its extended TCP statistics), so this lists the connections the candidate apps
// own (GetExtendedTcpTable), switches collection on for each one the first time it's seen
// (SetPerTcpConnectionEStats), and turns the byte counts into bytes per second per process.
//
// Scope and limits:
//   • TCP, IPv4 and IPv6. UDP (QUIC) has no per-connection counters, so a download over QUIC
//     isn't seen; most downloads, syncs and game launchers use TCP.
//   • Switching collection on needs admin, which Systema runs as. Without it the internet signal
//     is unavailable (logged once) and busy apps are judged by CPU alone.
//   • Only the processes asked about (minimized, hidden and tray apps) are measured, and only
//     while "Internet usage wakes apps" is on: the engine asks only when the internet rule does.
//
// Called from the nap engine's monitor thread only.
// ════════════════════════════════════════════════════════════════════════════

using System.Runtime.InteropServices;

namespace Systema.Services.TaskSleep;

internal sealed class NetworkUsageSampler : IDisposable
{
    private static readonly LoggerService _log = LoggerService.Instance;

    // ── iphlpapi.dll ──────────────────────────────────────────────────────────
    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetPerTcpConnectionEStats(IntPtr row, int type, IntPtr rw, uint rwVersion, uint rwSize, uint offset);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetPerTcpConnectionEStats(IntPtr row, int type, IntPtr rw, uint rwVersion, uint rwSize,
                                                         IntPtr ros, uint rosVersion, uint rosSize,
                                                         IntPtr rod, uint rodVersion, uint rodSize);

    [DllImport("iphlpapi.dll")]
    private static extern uint SetPerTcp6ConnectionEStats(IntPtr row, int type, IntPtr rw, uint rwVersion, uint rwSize, uint offset);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetPerTcp6ConnectionEStats(IntPtr row, int type, IntPtr rw, uint rwVersion, uint rwSize,
                                                          IntPtr ros, uint rosVersion, uint rosSize,
                                                          IntPtr rod, uint rodVersion, uint rodSize);

    private const int  AF_INET                         = 2;
    private const int  AF_INET6                        = 23;
    private const int  TCP_TABLE_OWNER_PID_CONNECTIONS = 4;
    private const int  MIB_TCP_STATE_ESTAB             = 5;
    private const int  TcpConnectionEstatsData         = 1;
    private const uint ERROR_ACCESS_DENIED             = 5;
    private const uint ERROR_INSUFFICIENT_BUFFER       = 122;
    private const uint ERROR_NOT_FOUND                 = 1168;

    // Table rows (owner-PID variants) and the rows the statistics calls take.
    //   MIB_TCPROW_OWNER_PID  24 bytes: State, LocalAddr, LocalPort, RemoteAddr, RemotePort, OwningPid.
    //                         Its first 20 bytes ARE a MIB_TCPROW.
    //   MIB_TCP6ROW_OWNER_PID 56 bytes: LocalAddr[16], LocalScopeId, LocalPort, RemoteAddr[16],
    //                         RemoteScopeId, RemotePort, State, OwningPid.
    //   MIB_TCP6ROW           52 bytes: State, LocalAddr[16], LocalScopeId, LocalPort, RemoteAddr[16],
    //                         RemoteScopeId, RemotePort.
    internal const int RowSizeV4     = 24;
    internal const int RowSizeV6     = 56;
    internal const int TcpRowSize    = 20;
    internal const int Tcp6RowSize   = 52;
    // TCP_ESTATS_DATA_ROD_v0: six ULONG64 counters, five ULONGs, ULONG64, ULONG, ULONG64 = 96 bytes
    // with natural alignment. DataBytesOut at 0, DataBytesIn at 16.
    internal const int RodSize       = 96;
    private  const int DataBytesOut  = 0;
    private  const int DataBytesIn   = 16;

    private readonly IntPtr _row = Marshal.AllocHGlobal(Tcp6RowSize);
    private readonly IntPtr _rw  = Marshal.AllocHGlobal(1);          // TCP_ESTATS_DATA_RW_v0: BOOLEAN EnableCollection
    private readonly IntPtr _rod = Marshal.AllocHGlobal(RodSize);

    /// <summary>Each connection's byte total and when it was read (TickCount64).</summary>
    private readonly Dictionary<string, (ulong Bytes, long At)> _last = new();

    /// <summary>
    /// A reading older than this only starts the count again. The engine asks only while the
    /// internet rule needs an answer, so there can be pauses (no minimized or tray apps for a
    /// while, or the switch turned off and on), and a reading from before one would average the
    /// whole pause into one number: a download that finished minutes ago could still look busy.
    /// </summary>
    internal const long MaxGapMs = 10_000;
    private bool _unavailable;
    private bool _errorLogged;

    /// <summary>
    /// TCP bytes per second (in plus out) each of <paramref name="pids"/> moved since the last call.
    /// A connection seen for the first time only starts its count, so a process shows up from the
    /// second call on.
    /// </summary>
    public Dictionary<int, double> Sample(IReadOnlySet<int> pids)
    {
        var rates = new Dictionary<int, double>();
        if (_unavailable || pids.Count == 0) { _last.Clear(); return rates; }

        long now  = Environment.TickCount64;
        var  seen = new HashSet<string>();
        try
        {
            ReadTable(AF_INET,  pids, now, rates, seen);
            if (!_unavailable) ReadTable(AF_INET6, pids, now, rates, seen);
        }
        catch (Exception ex)
        {
            if (!_errorLogged) { _errorLogged = true; _log.Warn("TaskSleepService", $"Reading internet use failed: {ex.Message}"); }
        }

        // Forget connections that closed.
        if (_last.Count > seen.Count)
            foreach (var gone in _last.Keys.Where(k => !seen.Contains(k)).ToList()) _last.Remove(gone);
        return rates;
    }

    private void ReadTable(int af, IReadOnlySet<int> pids, long now, Dictionary<int, double> rates, HashSet<string> seen)
    {
        int rowSize = af == AF_INET ? RowSizeV4 : RowSizeV6;
        int size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, af, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);

        for (int attempt = 0; attempt < 3 && size > 0; attempt++)
        {
            IntPtr table = Marshal.AllocHGlobal(size);
            try
            {
                uint r = GetExtendedTcpTable(table, ref size, false, af, TCP_TABLE_OWNER_PID_CONNECTIONS, 0);
                if (r == ERROR_INSUFFICIENT_BUFFER) continue;   // the table grew in between: retry at the new size
                if (r != 0) return;

                int count = Marshal.ReadInt32(table);
                for (int i = 0; i < count && !_unavailable; i++)
                {
                    IntPtr row = table + 4 + i * rowSize;
                    int pid   = Marshal.ReadInt32(row, af == AF_INET ? 20 : 52);
                    if (!pids.Contains(pid)) continue;
                    int state = Marshal.ReadInt32(row, af == AF_INET ? 0 : 48);
                    if (state != MIB_TCP_STATE_ESTAB) continue;

                    string key = KeyFor(pid, af, row);
                    seen.Add(key);
                    BuildStatsRow(af, row);

                    bool known = _last.TryGetValue(key, out var before);
                    if (!known && !EnableCollection(af)) continue;
                    if (ReadBytes(af) is not { } bytes) continue;

                    if (known && Rate(before, bytes, now) is { } rate)
                        rates[pid] = rates.GetValueOrDefault(pid) + rate;
                    _last[key] = (bytes, now);
                }
                return;
            }
            finally { Marshal.FreeHGlobal(table); }
        }
    }

    /// <summary>
    /// Bytes per second between a connection's last reading and this one, or null when the two
    /// can't be compared: the count went backwards (it restarted), no time passed, or the last
    /// reading is older than <see cref="MaxGapMs"/>.
    /// </summary>
    internal static double? Rate((ulong Bytes, long At) before, ulong bytes, long now)
    {
        long elapsed = now - before.At;
        if (bytes < before.Bytes || elapsed <= 0 || elapsed > MaxGapMs) return null;
        return (bytes - before.Bytes) * 1000.0 / elapsed;
    }

    /// <summary>The connection's identity: owner, family, both addresses and ports.</summary>
    private static string KeyFor(int pid, int af, IntPtr row)
    {
        // v4: the 16 bytes after State; v6: the 48 bytes before State.
        int offset = af == AF_INET ? 4 : 0, length = af == AF_INET ? 16 : 48;
        var bytes = new byte[length];
        Marshal.Copy(row + offset, bytes, 0, length);
        return $"{pid}:{af}:{Convert.ToHexString(bytes)}";
    }

    /// <summary>Copies a table row into the MIB_TCPROW / MIB_TCP6ROW the statistics calls take.</summary>
    private void BuildStatsRow(int af, IntPtr row)
    {
        if (af == AF_INET)
        {
            var v4 = new byte[TcpRowSize];
            Marshal.Copy(row, v4, 0, TcpRowSize);
            Marshal.Copy(v4, 0, _row, TcpRowSize);
            return;
        }

        var src = new byte[RowSizeV6];
        Marshal.Copy(row, src, 0, RowSizeV6);
        var dst = new byte[Tcp6RowSize];
        Buffer.BlockCopy(src, 48, dst, 0, 4);    // State
        Buffer.BlockCopy(src, 0,  dst, 4, 16);   // LocalAddr
        Buffer.BlockCopy(src, 16, dst, 20, 4);   // LocalScopeId
        Buffer.BlockCopy(src, 20, dst, 24, 4);   // LocalPort
        Buffer.BlockCopy(src, 24, dst, 28, 16);  // RemoteAddr
        Buffer.BlockCopy(src, 40, dst, 44, 4);   // RemoteScopeId
        Buffer.BlockCopy(src, 44, dst, 48, 4);   // RemotePort
        Marshal.Copy(dst, 0, _row, Tcp6RowSize);
    }

    /// <summary>Turns on byte counting for the connection in <see cref="_row"/>.</summary>
    private bool EnableCollection(int af)
    {
        Marshal.WriteByte(_rw, 0, 1);
        uint r = af == AF_INET
            ? SetPerTcpConnectionEStats (_row, TcpConnectionEstatsData, _rw, 0, 1, 0)
            : SetPerTcp6ConnectionEStats(_row, TcpConnectionEstatsData, _rw, 0, 1, 0);
        if (r == 0) return true;

        if (r == ERROR_ACCESS_DENIED)
        {
            _unavailable = true;
            _log.Info("TaskSleepService", "Internet use can't be measured without admin rights, so busy apps are judged by CPU alone");
        }
        else if (r != ERROR_NOT_FOUND && !_errorLogged)
        {
            _errorLogged = true;
            _log.Info("TaskSleepService", $"Couldn't switch on internet-use counting for a connection (error {r})");
        }
        return false;
    }

    /// <summary>Bytes in plus out on the connection in <see cref="_row"/> since counting began.</summary>
    private ulong? ReadBytes(int af)
    {
        uint r = af == AF_INET
            ? GetPerTcpConnectionEStats (_row, TcpConnectionEstatsData, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0, _rod, 0, RodSize)
            : GetPerTcp6ConnectionEStats(_row, TcpConnectionEstatsData, IntPtr.Zero, 0, 0, IntPtr.Zero, 0, 0, _rod, 0, RodSize);
        if (r != 0)
        {
            if (r != ERROR_NOT_FOUND && !_errorLogged)
            {
                _errorLogged = true;
                _log.Info("TaskSleepService", $"Couldn't read internet use for a connection (error {r})");
            }
            return null;
        }
        return (ulong)Marshal.ReadInt64(_rod, DataBytesOut) + (ulong)Marshal.ReadInt64(_rod, DataBytesIn);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed    = true;
        _unavailable = true;   // a late Sample call returns nothing instead of touching freed memory
        Marshal.FreeHGlobal(_row);
        Marshal.FreeHGlobal(_rw);
        Marshal.FreeHGlobal(_rod);
    }
}
