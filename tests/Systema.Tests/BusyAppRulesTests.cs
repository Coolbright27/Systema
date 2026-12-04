// BusyAppRulesTests.cs
//
// #16  Napped apps that were still working stayed stuck at 1% CPU. "Busy" meant 20% of the WHOLE
//      CPU (three full cores on a 16-thread processor), measured while the app was capped at 1%,
//      so a download in a tray launcher, a sync or a single-threaded export never counted. Now a
//      minimized, hidden or tray app is busy while it uses the internet or 80% of one core
//      (Core/BusyAppRules.cs), and one that's asleep wakes up.
//
// 0.7.377  Internet use counts from 512 KB/s by default (it was 64), from an amount the user picks
//          (32, 64, 128 or 512 KB/s), and only while "Internet usage wakes apps" is on. The switch
//          and the amount are facts the internet rule reads; with the switch off the internet
//          isn't measured at all.

using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Systema.Core;
using Systema.Services.TaskSleep;
using Xunit;

namespace Systema.Tests;

public class BusyAppRulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Using the internet", "Using 80% of a CPU core", "Not busy",
    }, BusyAppRules.RuleNames.ToArray());

    private static BusyAppFacts Facts(double cores, double bytesPerSecond, int wakeAtKBps = BusyAppRules.DefaultWakeAtKBps,
                                      bool internetUsageWakes = true) =>
        new(cores, internetUsageWakes, BusyAppRules.WakeAtBytesPerSecond(wakeAtKBps), new Lazy<double>(() => bytesPerSecond));

    [Theory]
    //          cores  bytes/s     KB/s → action      rule
    [InlineData(0.0,   0,          512,  "MayNap",    "Not busy")]
    [InlineData(0.0,   524_288,    512,  "KeepAwake", "Using the internet")]        // exactly 512 KB/s
    [InlineData(0.0,   524_287,    512,  "MayNap",    "Not busy")]                  // just under it
    [InlineData(0.05,  3_000_000,  512,  "KeepAwake", "Using the internet")]        // a download, even while capped
    [InlineData(0.0,   65_536,     512,  "MayNap",    "Not busy")]                  // 64 KB/s doesn't count by default any more
    [InlineData(0.0,   65_536,     64,   "KeepAwake", "Using the internet")]        // ...unless 64 KB/s is picked
    [InlineData(0.0,   131_072,    128,  "KeepAwake", "Using the internet")]
    [InlineData(0.0,   32_768,     32,   "KeepAwake", "Using the internet")]
    [InlineData(0.0,   20_000,     32,   "MayNap",    "Not busy")]                  // an idle app's background chatter
    [InlineData(0.8,   0,          512,  "KeepAwake", "Using 80% of a CPU core")]
    [InlineData(0.79,  0,          512,  "MayNap",    "Not busy")]
    [InlineData(1.5,   5_000_000,  512,  "KeepAwake", "Using the internet")]        // first match wins
    public void Decide(double cores, double bytesPerSecond, int wakeAtKBps, string action, string rule)
    {
        var d = BusyAppRules.Decide(Facts(cores, bytesPerSecond, wakeAtKBps));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
    }

    // "Internet usage wakes apps" off: only CPU counts, and the internet is never even measured.
    [Theory]
    [InlineData(0.0, "MayNap",    "Not busy")]
    [InlineData(0.9, "KeepAwake", "Using 80% of a CPU core")]
    public void WithInternetUsageOff_OnlyCpuCounts_AndTheInternetIsNotMeasured(double cores, string action, string rule)
    {
        var traffic = new Lazy<double>(() => 5_000_000);
        var d = BusyAppRules.Decide(new BusyAppFacts(cores, InternetUsageWakes: false, BusyAppRules.WakeAtBytesPerSecond(32), traffic));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
        Assert.False(traffic.IsValueCreated);
    }

    [Fact]
    public void TheAmounts_Are32To512KBps_512ByDefault()
    {
        Assert.Equal(new[] { 32, 64, 128, 512 }, BusyAppRules.WakeAtPresetsKBps);
        Assert.Equal(512, BusyAppRules.DefaultWakeAtKBps);
        Assert.Equal(512 * 1024, BusyAppRules.WakeAtBytesPerSecond(512));
        Assert.Equal(32 * 1024, BusyAppRules.WakeAtBytesPerSecond(32));
    }

    // A hand-edited or dropped amount never leaves the picker blank or the rule at 0 (everything busy).
    [Theory]
    [InlineData(32, 32)]
    [InlineData(64, 64)]
    [InlineData(128, 128)]
    [InlineData(512, 512)]
    [InlineData(0, 512)]
    [InlineData(-64, 512)]
    [InlineData(100, 512)]
    [InlineData(1024, 512)]
    public void ASavedAmount_IsAlwaysOneOfThePresets(int saved, int used) =>
        Assert.Equal(used, BusyAppRules.WakeAtKBps(saved));

    [Theory]
    [InlineData(5.0,   16, 0.8)]
    [InlineData(6.25,  16, 1.0)]
    [InlineData(100.0, 8,  8.0)]
    [InlineData(1.0,   16, 0.16)]
    public void CpuShareOfTheWholeMachine_BecomesCores(double percentOfAll, int logical, double cores) =>
        Assert.Equal(cores, BusyAppRules.CoresFromPercentOfAll(percentOfAll, logical), 3);

    // The old line: one core flat out on a 16-thread CPU is 6.25% of the whole machine, under 20%.
    [Fact]
    public void AnAppMaxingOneCoreCountsNow()
    {
        double percentOfAll = 100.0 / 16;
        Assert.True(percentOfAll < 20);
        Assert.Equal(BusyAppAction.KeepAwake,
            BusyAppRules.Decide(Facts(BusyAppRules.CoresFromPercentOfAll(percentOfAll, 16), 0)).Action);
    }

    // ── The sampler's rate ──────────────────────────────────────────────────

    [Fact]
    public void TheRate_IsBytesPerSecondBetweenTwoReadings()
    {
        Assert.Equal(512 * 1024, NetworkUsageSampler.Rate((1_000, 50_000), 1_000 + 512 * 1024, 51_000)!.Value, 3);
        Assert.Equal(256 * 1024, NetworkUsageSampler.Rate((0, 0), 512 * 1024, 2_000)!.Value, 3);   // over two seconds
    }

    // The engine asks only while the internet rule needs an answer, so an old reading must not
    // average a whole pause into one number: a download that finished minutes ago isn't busy.
    [Fact]
    public void AnOldReading_OnlyStartsTheCountAgain()
    {
        Assert.NotNull(NetworkUsageSampler.Rate((0, 0), 1_000_000, NetworkUsageSampler.MaxGapMs));
        Assert.Null(NetworkUsageSampler.Rate((0, 0), 1_000_000, NetworkUsageSampler.MaxGapMs + 1));
        Assert.Null(NetworkUsageSampler.Rate((5_000, 0), 1_000, 1_000));     // the count went backwards
        Assert.Null(NetworkUsageSampler.Rate((0, 1_000), 1_000_000, 1_000)); // no time passed
    }

    // ── The engine decides through the rules ────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void TheEngineAsksTheRulesAndWakesBusyApps()
    {
        string engine = Read("Services", "TaskSleepService.cs");
        int at  = engine.IndexOf("// 4b-2. \"Keep busy apps awake\"", StringComparison.Ordinal);
        int end = engine.IndexOf("// 4c. Process manual wake requests", at, StringComparison.Ordinal);
        Assert.True(at > 0 && end > at);
        string step = engine[at..end];

        Assert.Contains("_netSampler.Sample(candidates)", step);           // internet, for these apps only
        Assert.Contains("new Lazy<Dictionary<int, double>>(() => _netSampler.Sample(candidates))", step);   // only if a rule asks
        Assert.Contains("BusyAppRules.Decide(new BusyAppFacts(cores, s.InternetUsageWakesApps, wakeAt, bytesPerSecond))", step);
        Assert.Contains("BusyAppRules.WakeAtBytesPerSecond(s.InternetUsageWakeKBps)", step);
        Assert.Contains("BusyAppRules.CoresFromPercentOfAll(", step);
        Assert.Contains("WakeFully(bp)", step);                            // a napped one wakes up
        Assert.DoesNotContain("BusyMinimizedCpuThresholdPercent", engine);

        // Rule based: the switch is only ever read by the rule, never checked beside it.
        Assert.DoesNotContain("if (s.InternetUsageWakesApps", engine);
        Assert.DoesNotContain("s.InternetUsageWakesApps ?", engine);
    }

    [Fact]
    public void TheSwitchAndTheAmount_AreSavedAndSentToTheEngine()
    {
        string vm = Read("ViewModels", "TaskSleepViewModel.cs");
        Assert.Contains("ReadBool(key, \"InternetUsageWakesApps\",", vm);
        Assert.Contains("BusyAppRules.WakeAtKBps(ReadInt(key, \"InternetUsageWakeKBps\", BusyAppRules.DefaultWakeAtKBps))", vm);
        Assert.Contains("key.SetValue(\"InternetUsageWakesApps\",", vm);
        Assert.Contains("key.SetValue(\"InternetUsageWakeKBps\",", vm);
        Assert.Contains("InternetUsageWakesApps          = InternetUsageWakesApps,", vm);
        Assert.Contains("InternetUsageWakeKBps           = BusyAppRules.WakeAtKBps(InternetUsageWakeKBps),", vm);
        Assert.Contains("InternetUsageWakeOptions { get; } = BusyAppRules.WakeAtPresetsKBps", vm);
    }

    // ── The internet sampler's view of Windows' structs ─────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW_OWNER_PID { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort, OwningPid; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW_OWNER_PID
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] LocalAddr;
        public uint LocalScopeId, LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] RemoteAddr;
        public uint RemoteScopeId, RemotePort, State, OwningPid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCPROW { public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_TCP6ROW
    {
        public uint State;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] LocalAddr;
        public uint LocalScopeId, LocalPort;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public byte[] RemoteAddr;
        public uint RemoteScopeId, RemotePort;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TCP_ESTATS_DATA_ROD_v0
    {
        public ulong DataBytesOut, DataSegsOut, DataBytesIn, DataSegsIn, SegsOut, SegsIn;
        public uint SoftErrors, SoftErrorReason, SndUna, SndNxt, SndMax;
        public ulong ThruBytesAcked;
        public uint RcvNxt;
        public ulong ThruBytesReceived;
    }

    [Fact]
    public void TheSamplersSizesMatchWindowsStructs()
    {
        Assert.Equal(NetworkUsageSampler.RowSizeV4,   Marshal.SizeOf<MIB_TCPROW_OWNER_PID>());
        Assert.Equal(NetworkUsageSampler.RowSizeV6,   Marshal.SizeOf<MIB_TCP6ROW_OWNER_PID>());
        Assert.Equal(NetworkUsageSampler.TcpRowSize,  Marshal.SizeOf<MIB_TCPROW>());
        Assert.Equal(NetworkUsageSampler.Tcp6RowSize, Marshal.SizeOf<MIB_TCP6ROW>());
        Assert.Equal(NetworkUsageSampler.RodSize,     Marshal.SizeOf<TCP_ESTATS_DATA_ROD_v0>());
        Assert.Equal(16, (int)Marshal.OffsetOf<TCP_ESTATS_DATA_ROD_v0>(nameof(TCP_ESTATS_DATA_ROD_v0.DataBytesIn)));
    }
}
