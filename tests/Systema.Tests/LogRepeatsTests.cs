using System.IO;
using Systema.Services;

namespace Systema.Tests;

/// <summary>
/// The diagnostic report keeps the last 800 lines and 50 warnings (0.7.392, audit #71). Checks that
/// run every few seconds logged the same lines each time: the DNS read warned about a protected
/// registry key every 5 s while System tweaks was open, Intel detection logged 3 lines every 30 s
/// while Home was open, the CPU-cap diagnostic every 20 s, and a thermal read on every power change.
/// They now say what they found once, then again only when it changes.
/// </summary>
public class LogRepeatsTests
{
    private static string Src(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    private static List<string> Capture(string marker, Action body)
    {
        var seen = new List<string>();
        void On(LogEntry e) { if (e.Message.Contains(marker, StringComparison.Ordinal)) lock (seen) seen.Add(e.Message); }
        LoggerService.Instance.EntryLogged += On;
        try { body(); }
        finally { LoggerService.Instance.EntryLogged -= On; }
        return seen;
    }

    [Fact]
    public void ARepeatedLine_IsLoggedOnce_ThenOnlyWhenItChanges()
    {
        string marker = $"repeat-test-{Guid.NewGuid():N}";
        string key = marker;
        var log = LoggerService.Instance;
        var seen = Capture(marker, () =>
        {
            log.InfoWhenChanged("Test", key, $"{marker} found A");
            log.InfoWhenChanged("Test", key, $"{marker} found A");
            log.InfoWhenChanged("Test", key, $"{marker} found B");
            log.InfoWhenChanged("Test", key, $"{marker} found B");
            log.InfoWhenChanged("Test", key, $"{marker} found A");
            // With a separate state: the wording may change (a CPU figure), the state decides.
            log.InfoWhenChanged("Test", key + "-s", "hog 1", $"{marker} hog 1 at 40%");
            log.InfoWhenChanged("Test", key + "-s", "hog 1", $"{marker} hog 1 at 55%");
            log.InfoWhenChanged("Test", key + "-s", "hog 2", $"{marker} hog 2 at 30%");
        });
        Assert.Equal(new[] { $"{marker} found A", $"{marker} found B", $"{marker} found A",
                             $"{marker} hog 1 at 40%", $"{marker} hog 2 at 30%" }, seen);
    }

    // The network adapter class key holds the adapters ("0000", "0019") plus "Configuration" and
    // "Properties"; Windows protects the last, and opening it threw on every read.
    [Theory]
    [InlineData("0000", true)]
    [InlineData("0019", true)]
    [InlineData("Properties", false)]
    [InlineData("Configuration", false)]
    [InlineData("000", false)]
    [InlineData("00000", false)]
    [InlineData("00a1", false)]
    public void OnlyAdapterKeysAreRead(string name, bool adapter) =>
        Assert.Equal(adapter, DnsService.IsInstanceKey(name));

    [Fact]
    public void ReadingTheAdapters_DoesntWarnAboutTheProtectedKey()
    {
        var seen = Capture("Reading adapter", () => DnsService.GetPhysicalAdapters());
        Assert.DoesNotContain(seen, m => m.Contains("Properties", StringComparison.Ordinal));

        string dns = Src("Services", "DnsService.cs");
        int skip = dns.IndexOf("if (!IsInstanceKey(sub)) continue;", StringComparison.Ordinal);
        int open = dns.IndexOf("using var dev = cls.OpenSubKey(sub);", StringComparison.Ordinal);
        Assert.True(skip > 0 && open > skip, "skipped before it's opened");
    }

    [Fact]
    public void TheRepeatingChecks_LogOnlyWhatChanged()
    {
        string intel = Src("Services", "IntelGpuService.cs");
        Assert.DoesNotContain("_log.Info(\"IntelGpuService\", $\"Intel adapter detected at", intel);
        Assert.DoesNotContain("_log.Info(\"IntelGpuService\", $\"Present integrated Intel GPU", intel);
        Assert.DoesNotContain("_log.Info(\"IntelGpuService\", $\"Skipping non-present", intel);
        Assert.Contains("_log.InfoWhenChanged(\"IntelGpuService\", $\"intel-adapter-{sub}\"", intel);

        string engine = Src("Services", "TaskSleepService.cs");
        Assert.Contains("_log.InfoWhenChanged(\"TaskSleepService\", \"cpu-cap-diag\",", engine);

        string thermal = Src("Services", "ThermalManagementService.cs");
        Assert.Contains("_log.InfoWhenChanged(\"ThermalManagementService\", $\"thermal-unreadable-{attrName}\",", thermal);
    }
}
