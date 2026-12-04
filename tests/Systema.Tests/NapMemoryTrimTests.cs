// NapMemoryTrimTests.cs
//
// 0.7.399  Every app that napped had its memory trimmed, and again after each brief wake, whatever
//          was free: on the dev PC, 10 to 28 processes at a time with 22 of 32 GB free. Reopening a
//          napped app then had to pull that memory back first. Now napped apps are trimmed only
//          while memory is running low: more than 70% in use, until it's back under 65%
//          (Core/MemoryTrimRules.cs).

using System;
using System.IO;
using System.Linq;
using Systema.Core;
using Xunit;

namespace Systema.Tests;

public class NapMemoryTrimTests
{
    [Theory]
    [InlineData(31, false, false, "Enough memory free")]        // the dev PC
    [InlineData(70, false, false, "Enough memory free")]
    [InlineData(71, false, true,  "Memory is running low")]
    [InlineData(90, false, true,  "Memory is running low")]
    // Once trimming, it carries on until use is back under 65%, so it doesn't flip at the line.
    [InlineData(68, true,  true,  "Memory is still low")]
    [InlineData(66, true,  true,  "Memory is still low")]
    [InlineData(65, true,  false, "Enough memory free")]
    [InlineData(0,  true,  false, "Memory use couldn't be read")]
    public void NappedApps_AreTrimmedOnlyWhileMemoryIsRunningLow(int inUse, bool trimmingNow, bool trim, string rule)
    {
        Assert.Equal(70, MemoryTrimRules.NapTrimAbovePercent);
        Assert.Equal(5,  MemoryTrimRules.StopBelowMargin);
        var d = MemoryTrimRules.Decide(new MemoryTrimFacts(inUse, MemoryTrimRules.NapTrimAbovePercent, trimmingNow));
        Assert.Equal((trim, rule), (d.Trim, d.Rule));
    }

    [Fact]
    public void GameBoostsOneOffTrim_NeverCarriesOn()
    {
        // A game start is a single decision: 78% in use is under its 80% line, whatever came before.
        var d = MemoryTrimRules.Decide(new MemoryTrimFacts(78, MemoryTrimRules.GameStartTrimAbovePercent));
        Assert.False(d.Trim);
    }

    // ── The engine uses it ──────────────────────────────────────────────────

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

    [Fact]
    public void EveryNapTrim_AsksFirst()
    {
        string svc = Read("Services", "TaskSleepService.cs");

        string decide = Body(svc, "private void UpdateNapTrimState()");
        Assert.Contains("new MemoryTrimFacts(inUse, MemoryTrimRules.NapTrimAbovePercent, TrimmingNow: _napTrimsAllowed)", decide);

        // Decided at the top of each pass, before the sweep and before anything naps.
        string tick = Body(svc, "private void Tick()");
        int decided = tick.IndexOf("UpdateNapTrimState();", StringComparison.Ordinal);
        int sweep   = tick.IndexOf("if (s.CompressDeepSleep && _napTrimsAllowed && _throttledPids.Count > 0)", StringComparison.Ordinal);
        int naps    = tick.IndexOf("RunNapRules(napCtx, proc);", StringComparison.Ordinal);
        Assert.True(decided > 0 && sweep > decided && naps > sweep);

        // The trim as an app naps, and the re-trim after a brief wake.
        Assert.Contains("if (s.TrimWorkingSet && _napTrimsAllowed) TrimProcessWorkingSet(handle);", svc);
        Assert.Contains("if (s.CompressDeepSleep && _napTrimsAllowed)", Body(svc, "private void ReNapAfterBriefWake("));
    }

    [Fact]
    public void TheCard_SaysWhenItTrims()
    {
        string view = Read("Views", "TaskSleepView.xaml");
        Assert.Contains($"When more than {MemoryTrimRules.NapTrimAbovePercent}% of your memory is in use", view);
        Assert.Contains("they keep their memory so they come back faster", view);
    }
}
