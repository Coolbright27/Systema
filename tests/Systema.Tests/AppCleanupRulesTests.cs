// AppCleanupRulesTests.cs
//
// #39  App cleanup listed Windows 11's Media Player as "Groove Music, discontinued" and the Teams
//      app for work and school as "the consumer version of Teams", and "Select all" ticked both.
//      Now they're named for what they are, and "Select all" leaves them out (Core/AppCleanupRules.cs).

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class AppCleanupRulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Windows' own media player", "An app for work or school", "Anything else on the list",
    }, AppCleanupRules.RuleNames.ToArray());

    [Theory]
    [InlineData("Microsoft.ZuneMusic", "LeaveOut", "Windows' own media player")]
    [InlineData("microsoft.zunemusic", "LeaveOut", "Windows' own media player")]
    [InlineData("MSTeams",             "LeaveOut", "An app for work or school")]
    [InlineData("Microsoft.BingNews",  "Tick",     "Anything else on the list")]
    [InlineData("Clipchamp.Clipchamp", "Tick",     "Anything else on the list")]
    [InlineData("Microsoft.ZuneVideo", "Tick",     "Anything else on the list")]   // Movies & TV: a separate app
    public void SelectAll(string package, string action, string rule)
    {
        var d = AppCleanupRules.ForSelectAll(package);
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
    }

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void TheTwoAppsAreNamedForWhatTheyAre()
    {
        string svc = Read("Services", "BloatwareService.cs");
        Assert.DoesNotContain("\"Groove Music\"", svc);
        Assert.DoesNotContain("The consumer version of Teams", svc);
        Assert.Contains("new([AppCleanupRules.MediaPlayerPackage],\n            \"Media Player\",", svc);
        Assert.Contains("new([AppCleanupRules.WorkTeamsPackage],\n            \"Microsoft Teams (work or school)\",", svc);
        Assert.Equal("Microsoft.ZuneMusic", AppCleanupRules.MediaPlayerPackage);
        Assert.Equal("MSTeams", AppCleanupRules.WorkTeamsPackage);
    }

    [Fact]
    public void TheAppListHasNoEmDashes()
    {
        string svc = Read("Services", "BloatwareService.cs");
        int a = svc.IndexOf("_catalogue =", StringComparison.Ordinal);
        int b = svc.IndexOf("];", a, StringComparison.Ordinal);
        Assert.True(a > 0 && b > a);
        Assert.DoesNotContain("—", svc[a..b]);
    }

    [Fact]
    public void SelectAllAsksTheRules_AndTheListSaysWhichOnesItLeavesOut()
    {
        string vm = Read("ViewModels", "BloatwareViewModel.cs");
        Assert.Contains("AppCleanupRules.ForSelectAll(app.PackageName).Action == SelectAllAction.Tick", vm);
        Assert.DoesNotContain("foreach (var app in Apps) app.IsSelected = true;", vm);

        string svc = Read("Services", "BloatwareService.cs");
        Assert.Contains("AppCleanupRules.ForSelectAll(matchedPkg).Action == SelectAllAction.LeaveOut", svc);
        Assert.Contains("AppCleanupRules.LeftOutNote", svc);
        Assert.Equal("Select all leaves this one out.", AppCleanupRules.LeftOutNote);
    }
}
