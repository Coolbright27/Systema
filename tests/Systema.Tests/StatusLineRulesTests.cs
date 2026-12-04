// StatusLineRulesTests.cs
//
// #19  The status line on Home, Memory & startup, Game Booster and App cleanup was blanked or
//      written over by the page's 1-second refresh, so a result, and worse a failure, was gone
//      before it could be read. Now the refresh asks Core/StatusLineRules.cs first.

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class StatusLineRulesTests
{
    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "Nothing to keep", "Still working", "A problem not read yet", "A result not read yet", "Shown long enough",
    }, StatusLineRules.RuleNames.ToArray());

    [Theory]
    //          showing    shown for (ms)  → may replace  rule
    [InlineData("Idle",    0,              true,          "Nothing to keep")]
    [InlineData("Done",    0,              false,         "A result not read yet")]
    [InlineData("Done",    14_999,         false,         "A result not read yet")]
    [InlineData("Done",    15_000,         true,          "Shown long enough")]
    [InlineData("Problem", 59_999,         false,         "A problem not read yet")]
    [InlineData("Problem", 60_000,         true,          "Shown long enough")]
    [InlineData("Working", 899_999,        false,         "Still working")]
    [InlineData("Working", 900_000,        true,          "Shown long enough")]   // a step that never reported back
    public void Decide(string showing, int shownForMs, bool mayReplace, string rule)
    {
        var d = StatusLineRules.Decide(new StatusFacts(Enum.Parse<StatusKind>(showing), TimeSpan.FromMilliseconds(shownForMs)));
        Assert.Equal((mayReplace, rule), (d.RefreshMayReplace, d.Rule));
    }

    [Fact]
    public void AStatusLineKeepsAResultThenLetsTheRefreshBack()
    {
        long now = 0;
        var line = new StatusLine(() => now);
        Assert.True(line.RefreshMayReplace());          // a fresh line is free

        line.Shown(StatusKind.Done);
        now = 1_000;  Assert.False(line.RefreshMayReplace());
        now = 16_000; Assert.True(line.RefreshMayReplace());

        line.Shown(StatusKind.Problem);
        now = 46_000; Assert.False(line.RefreshMayReplace());
        now = 76_001; Assert.True(line.RefreshMayReplace());

        line.Shown(StatusKind.Idle);
        Assert.True(line.RefreshMayReplace());
    }

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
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

    [Theory]
    [InlineData("DashboardViewModel.cs")]
    [InlineData("MemoryViewModel.cs")]
    [InlineData("GameBoosterViewModel.cs")]
    [InlineData("BloatwareViewModel.cs")]
    public void EachPageRemembersWhatItShows(string file)
    {
        string vm = Read("ViewModels", file);
        Assert.Contains("private readonly StatusLine _statusLine = new();", vm);
        Assert.Contains("partial void OnStatusMessageChanged(string value) => _statusLine.Shown(StatusKind.Done);", vm);
    }

    [Fact]
    public void TheRefreshesAskTheRulesBeforeWritingTheLine()
    {
        string home = Body(Read("ViewModels", "DashboardViewModel.cs"), "public Task RefreshAsync()");
        Assert.Contains("ShowRefreshStatus(string.Empty);", home);
        Assert.DoesNotContain("StatusMessage = string.Empty;", home);

        Assert.Contains("ShowRefreshStatus($\"RAM: {TotalRamMb:N0} MB total", Read("ViewModels", "MemoryViewModel.cs"));

        string booster = Body(Read("ViewModels", "GameBoosterViewModel.cs"), "public Task RefreshAsync()");
        Assert.Contains("ShowRefreshStatus(_gameBooster.BoostActive", booster);
        Assert.DoesNotContain("StatusMessage ", booster);

        string scan = Body(Read("ViewModels", "BloatwareViewModel.cs"), "private async Task DoScanAsync()");
        Assert.Contains("bool ownsLine = _statusLine.RefreshMayReplace();", scan);
        Assert.Contains("if (ownsLine) ShowStatus(string.Empty, StatusKind.Idle);", scan);
        Assert.DoesNotContain("StatusMessage = string.Empty;", scan);
    }
}
