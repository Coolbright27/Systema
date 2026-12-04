// StartupApprovedTests.cs
//
// #11  Startup apps turned off in Systema vanished: they were moved to a private "Run-Disabled"
//      key nothing read back, and Windows' own on/off record (what Task Manager and Settings use)
//      was ignored. Now the on/off switch IS Windows' record (StartupApproved), entries stay where
//      the app put them, and old Run-Disabled entries are moved back, still off.

using System;
using System.IO;
using Systema.Services;
using Xunit;

namespace Systema.Tests;

public class StartupApprovedTests
{
    private static byte[] Hex(string s) => Convert.FromHexString(s.Replace(" ", ""));

    // ── Reading Windows' record ─────────────────────────────────────────────

    [Fact]
    public void NoRecordMeansOn()
    {
        Assert.True(StartupService.IsApprovedEnabled(null));
        Assert.True(StartupService.IsApprovedEnabled(Array.Empty<byte>()));
    }

    [Fact]
    public void RealRecordsFromTheDevLaptopReadTheWayTaskManagerShowsThem()
    {
        // Copied from HKCU/HKLM ...\Explorer\StartupApproved\Run on the dev laptop (2026-11-28).
        Assert.True (StartupService.IsApprovedEnabled(Hex("02 00 00 00 00 00 00 00 00 00 00 00")));   // EpicGamesLauncher: on
        Assert.True (StartupService.IsApprovedEnabled(Hex("06 00 00 00 00 00 00 00 00 00 00 00")));   // SecurityHealth: on
        Assert.False(StartupService.IsApprovedEnabled(Hex("03 00 00 00 85 28 6E A4 19 34 DD 01")));   // Steam: off
        Assert.False(StartupService.IsApprovedEnabled(Hex("01 00 00 00 5F ED 66 76 FF FE DC 01")));   // RobloxPlayerBeta: off
        Assert.False(StartupService.IsApprovedEnabled(Hex("07 00 00 00 00 00 00 00 00 00 00 00")));
    }

    // ── Writing it the way Task Manager does ────────────────────────────────

    [Fact]
    public void OnIsTwoFollowedByZeros()
    {
        var on = StartupService.ApprovedValue(true, DateTime.UtcNow);
        Assert.Equal(12, on.Length);
        Assert.Equal(0x02, on[0]);
        Assert.All(on[1..], b => Assert.Equal(0, b));
        Assert.True(StartupService.IsApprovedEnabled(on));
    }

    [Fact]
    public void OffIsThreeAndWhenItWasTurnedOff()
    {
        var when = new DateTime(2026, 11, 28, 9, 30, 0, DateTimeKind.Utc);
        var off  = StartupService.ApprovedValue(false, when);
        Assert.Equal(12, off.Length);
        Assert.Equal(0x03, off[0]);
        Assert.Equal(when.ToFileTimeUtc(), BitConverter.ToInt64(off, 4));
        Assert.False(StartupService.IsApprovedEnabled(off));
    }

    // ── Pinned in the source ────────────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        for (int i = 0; i < 8 && dir != null; i++)
        {
            string p = Path.Combine(dir, Path.Combine(parts));
            if (File.Exists(p)) return File.ReadAllText(p).Replace("\r\n", "\n");
            dir = Directory.GetParent(dir)?.FullName!;
        }
        throw new FileNotFoundException(string.Join('/', parts));
    }

    private static string Body(string src, string signature)
    {
        int start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        int open = src.IndexOf('{', start), depth = 0;
        for (int i = open; i < src.Length; i++)
        {
            if (src[i] == '{') depth++;
            else if (src[i] == '}' && --depth == 0) return src[open..(i + 1)];
        }
        throw new InvalidOperationException($"unbalanced braces after {signature}");
    }

    private static readonly string Startup = Read("src", "Systema", "Services", "StartupService.cs");

    [Fact]
    public void TurningAnAppOffNoLongerMovesItsEntry()
    {
        string toggle = Body(Startup, "public TweakResult SetStartupItemEnabled(StartupItem item, bool enabled)");
        Assert.Contains("ApprovedRunPath", toggle);
        Assert.Contains("ApprovedValue(enabled", toggle);
        Assert.DoesNotContain("Run-Disabled", toggle);
        Assert.DoesNotContain("DeleteValue", toggle);   // the app's own Run entry is never removed
    }

    [Fact]
    public void TheListShowsWindowsOwnOnOffState()
    {
        string list = Body(Startup, "internal static IEnumerable<StartupItem> GetRegistryStartupItems(RegistryHive hiveId, RegistryView view)");
        Assert.Contains("IsApprovedEnabled(approved?.GetValue(name) as byte[])", list);
        Assert.DoesNotContain("IsEnabled   = true", list);
        Assert.DoesNotContain("RunOnce", Startup.Replace("RunOnce entries are not listed", ""));   // one-time installer steps aren't startup apps
    }

    [Fact]
    public void OldHiddenEntriesComeBackStillOffWithoutBeingLost()
    {
        string get = Body(Startup, "public List<StartupItem> GetStartupItems()");
        Assert.Contains("MigrateLegacyDisabledEntries();", get);

        string migrate = Body(Startup, "public static void MigrateLegacyDisabledEntries(bool force = false)");
        int writeRun      = migrate.IndexOf("run.SetValue(name, data, legacy.GetValueKind(name));", StringComparison.Ordinal);
        int markOff       = migrate.IndexOf("ApprovedValue(false", StringComparison.Ordinal);
        int deleteOld     = migrate.IndexOf("legacy.DeleteValue(name", StringComparison.Ordinal);
        Assert.True(writeRun > 0 && markOff > 0 && deleteOld > 0);
        Assert.True(writeRun < deleteOld && markOff < deleteOld, "the new copy is written before the old one goes");
        Assert.Contains("run.GetValue(name) == null", migrate);   // an entry the app re-added itself is left as it is

        string uninstall = Read("src", "Systema", "Services", "UninstallCleanupService.cs");
        Assert.Contains("StartupService.MigrateLegacyDisabledEntries(force: true)", uninstall);
    }
}
