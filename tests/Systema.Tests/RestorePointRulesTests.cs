// RestorePointRulesTests.cs
//
// #41  Deleting a restore point ran Remove-ComputerRestorePoint, a command that doesn't exist, so it
//      failed every time. Deleting is now handed to Windows' own System Protection settings.
// #42  Windows makes at most one restore point a day and still answers "success" when it skips
//      one, so Systema said "created" when nothing was. Now the list is read before and after,
//      and Core/RestorePointRules.cs says what really happened.

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class RestorePointRulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Windows refused", "A new one is there", "Windows made one in the last 24 hours", "Nothing new was made",
    }, RestorePointRules.RuleNames.ToArray());

    private static readonly DateTime Now = new(2026, 11, 29, 15, 0, 0);

    [Theory]
    //          answer         before  after  after made (h ago) → outcome            rule
    [InlineData(-2147213566,   10,     10,    3,     "Refused",         "Windows refused")]                        // System Protection off
    [InlineData(0,             10,     11,    0,     "Created",         "A new one is there")]
    [InlineData(0,             -1,     1,     0,     "Created",         "A new one is there")]                     // the first one ever
    [InlineData(0,             10,     10,    3,     "AlreadyOneToday", "Windows made one in the last 24 hours")]  // "success", nothing new
    [InlineData(0,             10,     10,    25,    "NotMade",         "Nothing new was made")]
    [InlineData(0,             -1,     -1,    0,     "NotMade",         "Nothing new was made")]                   // nothing there at all
    public void Decide(int answer, int before, int after, int afterHoursAgo, string outcome, string rule)
    {
        RestorePointStamp? b = before < 0 ? null : new RestorePointStamp(before, Now.AddDays(-2));
        RestorePointStamp? a = after  < 0 ? null : new RestorePointStamp(after, Now.AddHours(-afterHoursAgo));
        var d = RestorePointRules.Decide(new RestorePointFacts(answer, b, a, Now));
        Assert.Equal((outcome, rule), (d.Outcome.ToString(), d.Rule));
    }

    [Fact]
    public void TheTimeReadsLikeTheClock()
    {
        var morning = new DateTime(2026, 11, 29, 9, 14, 0);
        Assert.Equal(morning.ToString("t"), RestorePointRules.When(morning, Now));
        var lastNight = new DateTime(2026, 11, 28, 22, 2, 0);
        Assert.Equal($"yesterday at {lastNight:t}", RestorePointRules.When(lastNight, Now));
    }

    // ── Pinned in the source ────────────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void CreatingReadsTheListBeforeAndAfter()
    {
        string svc = Read("Services", "RestorePointService.cs");
        int before = svc.IndexOf("var before = Newest(await GetRestorePointsAsync());", StringComparison.Ordinal);
        int ask    = svc.IndexOf("cls.InvokeMethod(\"CreateRestorePoint\"", StringComparison.Ordinal);
        int after  = svc.IndexOf("Newest(await GetRestorePointsAsync())", ask, StringComparison.Ordinal);
        int decide = svc.IndexOf("RestorePointRules.Decide(new RestorePointFacts(", StringComparison.Ordinal);
        Assert.True(before > 0 && ask > before && after > ask && decide > after);
        Assert.DoesNotContain("TweakResult.Ok(\"Restore point created successfully.\")", svc);
    }

    [Fact]
    public void DeletingIsWindowsJob()
    {
        Assert.DoesNotContain("Remove-ComputerRestorePoint -RestorePoint", Read("Services", "RestorePointService.cs"));
        Assert.Contains("SystemPropertiesProtection.exe", Read("Services", "RestorePointService.cs"));

        string window = Read("Views", "RestorePointManagerWindow.xaml");
        Assert.DoesNotContain("DeleteBtn_Click", window);
        Assert.Contains("Click=\"SystemProtectionBtn_Click\"", window);
        Assert.Contains("_service.OpenSystemProtection();", Read("Views", "RestorePointManagerWindow.xaml.cs"));
    }

    [Fact]
    public void AppCleanupsSummarySaysWhenNoNewOneWasMade()
    {
        string vm = Read("ViewModels", "BloatwareViewModel.cs");
        Assert.Contains("restoreNote = raw.Length > 0 ? raw", vm);
        Assert.Contains("if (restoreNote != null) summary = $\"{summary} {restoreNote}\";", vm);
    }
}
