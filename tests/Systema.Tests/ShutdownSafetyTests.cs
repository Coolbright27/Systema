// ShutdownSafetyTests.cs
//
// #3   "Faster shutdown" set AutoEndTasks=1, which makes Windows force-close every app at shutdown,
//      including ones asking "Save changes?": unsaved work was lost with no prompt, on by default.
//      It also set HungAppTimeout to 1000 ms. Now: AutoEndTasks is never set (the 1 older versions
//      left is put back), HungAppTimeout is 4000 ms, and an old 1000 counts as Systema's, not yours.
// #62  (folded in) "Faster service shutdown" no longer lowers a wait that installed software
//      (a database, a VM host) raised on purpose.

using System;
using System.IO;
using System.Linq;
using Microsoft.Win32;
using Systema.Services;
using Xunit;
using static Systema.Services.SystemStabilityService;

namespace Systema.Tests;

public class ShutdownSafetyTests
{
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

    private static string Member(string src, string signature)
    {
        int start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{signature} not found");
        var next = new System.Text.RegularExpressions.Regex(@"\n    (///|public |private |internal |// ──)");
        var m = next.Match(src, start + signature.Length);
        return m.Success ? src[start..m.Index] : src[start..];
    }

    private static readonly string Src = Read("src", "Systema", "Services", "SystemStabilityService.cs");

    [Fact]
    public void FasterShutdownNeverForceClosesApps()
    {
        string enable = Member(Src, "public Task<TweakResult> EnableFasterShutdownAsync()");
        Assert.DoesNotContain("AutoEndTasks)", enable.Replace("UndoLegacyAutoEndTasks()", ""));   // never applied
        Assert.Contains("HungAppTimeout);", enable);
        Assert.Equal("4000", HungAppTimeout.Value);
        Assert.Equal("5000", HungAppTimeout.WindowsDefault);
    }

    [Fact]
    public void TheAutoEndTasksOlderVersionsLeftIsPutBackOnlyWhereSystemaSetIt()
    {
        // A record (0.7.374 made one) or the first run after an upgrade from a version without
        // records. On a fresh install a user's own AutoEndTasks=1 is left alone.
        string undo = Member(Src, "private static void UndoLegacyAutoEndTasks()");
        Assert.Contains("if (!HasRecord(AutoEndTasks) && !UpgradingWithoutRecords.Value) return;", undo);
        Assert.Contains("RestoreValue(AutoEndTasks)", undo);
        Assert.Contains("UndoLegacyAutoEndTasks();", Member(Src, "public Task<TweakResult> DisableFasterShutdownAsync()"));

        // Systema's old value goes back to the Windows default ("0") without a record of what was there.
        Assert.Equal((RestoreOutcome.WindowsDefault, (object?)"0"), PlanRestore(live: "1", record: null, AutoEndTasks));
        Assert.Equal(RestoreOutcome.LeftAlone, PlanRestore(live: "0", record: null, AutoEndTasks).Outcome);
    }

    [Fact]
    public void AnOlderVersionsOneSecondHungTimeoutIsStillSystemas()
    {
        // Upgrading from a version that wrote 1000: that is Systema's, not "the original".
        Assert.Equal(UnknownMarker, RecordFor(live: "1000", HungAppTimeout, upgradingWithoutRecords: true));
        // And if it's still there when the switch goes off, the Windows default goes back.
        Assert.Equal((RestoreOutcome.WindowsDefault, (object?)"5000"), PlanRestore(live: "1000", record: null, HungAppTimeout));
        // A value the user chose is theirs.
        Assert.Equal(RestoreOutcome.LeftAlone, PlanRestore(live: "6000", record: null, HungAppTimeout).Outcome);
    }

    [Theory]
    [InlineData("20000", true)]    // raised by installed software (a VM host, a database...)
    [InlineData("12000", true)]
    [InlineData("5000",  false)]   // Windows' default
    [InlineData("2000",  false)]   // Systema's
    [InlineData(null,    false)]
    [InlineData("abc",   false)]
    public void ARaisedServiceWaitIsRecognised(string? live, bool raised) =>
        Assert.Equal(raised, IsRaisedServiceWait(live));

    [Fact]
    public void FasterServiceShutdownLeavesARaisedWaitAlone()
    {
        string enable = Member(Src, "public Task<TweakResult> EnableServiceShutdownFastAsync()");
        int guard = enable.IndexOf("IsRaisedServiceWait(live)", StringComparison.Ordinal);
        int apply = enable.IndexOf("ApplyTweak(", StringComparison.Ordinal);
        Assert.True(guard > 0 && guard < apply);
    }

    [Fact]
    public void TheCardsSayWhatTheyDo()
    {
        string view = Read("src", "Systema", "Views", "TaskSleepView.xaml");
        Assert.DoesNotContain("(AutoEndTasks), instead of the", view);
        Assert.DoesNotContain("HungAppTimeout → 1000 ms", view);
        Assert.Contains("an app with unsaved work", view);
        Assert.DoesNotContain("—", view.Split("Faster shutdown\"")[1].Split("</ctl:SettingsCard>")[0]);   // UI copy: no em dashes
    }
}
