// PagefileRulesTests.cs
//
// #56  Systema read only the first line of Windows' page-file list and always wrote back a single
//      page file on C:. A page file someone had moved to another drive read as "not set" and Auto
//      Pilot replaced it with one on C:, which could fill a small C:. The free-space check also
//      counted the current C: page file as used. Now the whole list is read, Core/PagefileRules.cs
//      decides, and a size set on the Memory page changes only the system drive's page file.

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Systema.Services;
using Xunit;
using Xunit.Abstractions;

namespace Systema.Tests;

public class PagefileRulesTests
{
    private readonly ITestOutputHelper _out;
    public PagefileRulesTests(ITestOutputHelper output) => _out = output;

    [Fact]
    public void Rules_RunInThisOrder() => Assert.Equal(new[]
    {
        "On another drive", "Already big enough", "Not enough room on the drive", "Set the recommended size",
    }, PagefileRules.RuleNames.ToArray());

    // ── Reading Windows' list ───────────────────────────────────────────────

    [Fact]
    public void TheWholeListIsRead()
    {
        var e = PagefileList.Parse(new[]
        {
            @"C:\pagefile.sys 16384 16384",
            @"d:\pagefile.sys 0 0",
            @"E:\pagefile.sys",
            "not a page file line",
            "",
        });
        Assert.Equal(3, e.Count);
        Assert.Equal(('C', 16384, 16384, false), (e[0].Drive, e[0].InitialMb, e[0].MaximumMb, e[0].SystemManaged));
        Assert.Equal(('D', true), (e[1].Drive, e[1].SystemManaged));
        Assert.Equal(('E', true), (e[2].Drive, e[2].SystemManaged));   // no sizes: Windows decides there

        var any = PagefileList.Parse(new[] { @"?:\pagefile.sys" }).Single();
        Assert.True(any.AnyDrive);
        Assert.False(any.OnOtherDrive('C'));
        Assert.Empty(PagefileList.Parse(null));
    }

    // ── Auto Pilot's rules ──────────────────────────────────────────────────

    private static PagefileFacts Facts(string[] lines, bool auto = false, int recMb = 16384, long ramMb = 32768, long roomMb = 100_000) =>
        new(PagefileList.Parse(lines), auto, 'C', recMb, ramMb, roomMb);

    [Theory]
    //          lines (; between)                                         auto   room     → action       rule
    [InlineData(@"D:\pagefile.sys 0 0",                                   false, 100_000, "LeaveAlone", "On another drive")]
    [InlineData(@"D:\pagefile.sys 4096 4096",                             false, 100_000, "LeaveAlone", "On another drive")]   // smaller, but put there on purpose
    [InlineData(@"C:\pagefile.sys 16384 16384;D:\pagefile.sys 4096 4096", false, 100_000, "LeaveAlone", "On another drive")]   // more than one
    [InlineData(@"C:\pagefile.sys 32768 32768",                           false, 100_000, "Nothing",    "Already big enough")]
    [InlineData(@"C:\pagefile.sys 15872 15872",                           false, 100_000, "Nothing",    "Already big enough")] // within 512 MB
    [InlineData(@"C:\pagefile.sys 8192 8192",                             false, 100_000, "Apply",      "Set the recommended size")]
    [InlineData(@"C:\pagefile.sys 0 0",                                   false, 100_000, "Apply",      "Set the recommended size")]
    [InlineData(@"?:\pagefile.sys",                                       true,  100_000, "Apply",      "Set the recommended size")]
    [InlineData("",                                                       false, 100_000, "Apply",      "Set the recommended size")] // no page file at all
    [InlineData(@"C:\pagefile.sys 8192 8192",                             false, 18_431,  "LeaveAlone", "Not enough room on the drive")]
    [InlineData(@"C:\pagefile.sys 8192 8192",                             false, 18_432,  "Apply",      "Set the recommended size")] // exactly enough
    public void AutoPilot(string lines, bool auto, long roomMb, string action, string rule)
    {
        var d = PagefileRules.Decide(Facts(lines.Split(';', StringSplitOptions.RemoveEmptyEntries), auto, roomMb: roomMb));
        Assert.Equal((action, rule), (d.Action.ToString(), d.Rule));
        Assert.Equal(d.Action != PagefileAction.Apply, d.IsDone);
        Assert.Equal(16384, d.SizeMb);
        Assert.DoesNotContain("\u2014", d.Detail);
    }

    [Fact]
    public void TheChecklistLineSaysWhereAndWhy()
    {
        Assert.Equal("Windows decides on D:, left where you put it",
            PagefileRules.Decide(Facts(new[] { @"D:\pagefile.sys 0 0" })).Detail);
        Assert.Equal("32 GB on C: (based on your 32 GB RAM)",
            PagefileRules.Decide(Facts(new[] { @"C:\pagefile.sys 32768 32768" })).Detail);
        Assert.Equal("Left as it is: not enough free space on C: for 16 GB",
            PagefileRules.Decide(Facts(new[] { @"C:\pagefile.sys 8192 8192" }, roomMb: 10_000)).Detail);
        Assert.Equal("Set to 16 GB on C: (based on your 16 GB RAM)",
            PagefileRules.Decide(Facts(new[] { @"?:\pagefile.sys" }, auto: true, ramMb: 16_200)).Detail);
    }

    // ── Writing Windows' list ───────────────────────────────────────────────

    [Fact]
    public void ASizeSetOnTheSystemDriveKeepsTheOtherDrives()
    {
        var existing = PagefileList.Parse(new[] { @"C:\pagefile.sys 8192 8192", @"D:\pagefile.sys 0 0" });
        var (lines, auto) = PagefileList.NewList(existing, 'C', 16384, 16384);
        Assert.Equal(new[] { @"C:\pagefile.sys 16384 16384", @"D:\pagefile.sys 0 0" }, lines);
        Assert.False(auto);

        // Only on D: so far: C: gets one, D: stays.
        (lines, _) = PagefileList.NewList(PagefileList.Parse(new[] { @"D:\pagefile.sys 4096 4096" }), 'C', 16384, 16384);
        Assert.Equal(new[] { @"C:\pagefile.sys 16384 16384", @"D:\pagefile.sys 4096 4096" }, lines);

        // Windows managing every drive: replaced by the size, nothing else to keep.
        (lines, auto) = PagefileList.NewList(PagefileList.Parse(new[] { @"?:\pagefile.sys" }), 'C', 16384, 16384);
        Assert.Equal(new[] { @"C:\pagefile.sys 16384 16384" }, lines);
        Assert.False(auto);
    }

    [Fact]
    public void WindowsDecidesIsWindowsOwnDefault_UnlessAnotherDriveHasOne()
    {
        var (lines, auto) = PagefileList.NewList(PagefileList.Parse(new[] { @"C:\pagefile.sys 8192 8192" }), 'C', 0, 0);
        Assert.Equal(new[] { @"?:\pagefile.sys" }, lines);
        Assert.True(auto);

        (lines, auto) = PagefileList.NewList(PagefileList.Parse(new[] { @"C:\pagefile.sys 8192 8192", @"D:\pagefile.sys 4096 4096" }), 'C', 0, 0);
        Assert.Equal(new[] { @"C:\pagefile.sys 0 0", @"D:\pagefile.sys 4096 4096" }, lines);
        Assert.False(auto);
    }

    [Fact]
    public void TheMemoryPageSaysWhereEachOneIs()
    {
        Assert.Equal("16 GB fixed on C:", PagefileList.Describe(PagefileList.Parse(new[] { @"C:\pagefile.sys 16384 16384" }), false));
        Assert.Equal("16 GB fixed on C:, Windows decides on D:",
            PagefileList.Describe(PagefileList.Parse(new[] { @"C:\pagefile.sys 16384 16384", @"D:\pagefile.sys 0 0" }), false));
        Assert.Equal("Windows decides", PagefileList.Describe(PagefileList.Parse(new[] { @"?:\pagefile.sys" }), true));
        Assert.Equal("None", PagefileList.Describe(PagefileList.Parse(Array.Empty<string>()), false));
    }

    // ── Pinned in the source ────────────────────────────────────────────────

    private static string Read(params string[] parts)
    {
        string dir = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(dir, "src", "Systema"))) dir = Directory.GetParent(dir)!.FullName;
        return File.ReadAllText(Path.Combine(new[] { dir, "src", "Systema" }.Concat(parts).ToArray())).Replace("\r\n", "\n");
    }

    [Fact]
    public void WritingTheListKeepsOtherDrivesAndCountsTheOldFileAsRoom()
    {
        string svc = Read("Services", "MemoryService.cs");
        Assert.Contains("var (lines, _) = PagefileList.NewList(existing, sys, initialMb, maximumMb);", svc);
        Assert.Contains("PagefileList.NewList(existing, SystemDriveLetter, 0, 0)", svc);
        Assert.Contains("long roomMb = GetPagefileRoomMb();", svc);
        Assert.DoesNotContain(@"new[] { $@""C:\pagefile.sys {initialMb} {maximumMb}"" }", svc);   // the old single C: line

        string vm = Read("ViewModels", "MemoryViewModel.cs");
        Assert.Contains("PagefileList.Describe(entries, auto)", vm);
    }

    // Reads only: this PC's page-file list, as the rules would see it.
    [Fact]
    public void ThisPcsPageFileReadsWithoutChangingAnything()
    {
        var memory = new MemoryService();
        var (entries, auto) = memory.GetPagefileLayout();
        _out.WriteLine($"automatic for all drives: {auto}; {PagefileList.Describe(entries, auto)}");
        foreach (var e in entries) _out.WriteLine($"  {PagefileList.Format(e)}");
        var d = PagefileRules.Decide(memory.GetPagefileFacts());
        _out.WriteLine($"Auto Pilot: {d.Rule} ({d.Action}): {d.Detail}");
        Assert.False(string.IsNullOrEmpty(d.Rule));
    }
}
