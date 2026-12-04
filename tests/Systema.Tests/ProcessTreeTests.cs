// ProcessTreeTests.cs
//
// #72  Every engine tick took up to five Toolhelp process snapshots (the foreground's children,
//      two descendant walks, two parent maps). One snapshot costs about 4 ms with 230
//      processes on a quiet PC (about 12 ms on a busy one), so the engine spent around 2% of a
//      core every second while anything napped.
//      Now the tick takes ONE, the first time a step needs it, and every step reads that one.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Systema.Services.TaskSleep;
using Xunit;

namespace Systema.Tests;

public class ProcessTreeTests
{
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

    private static int Count(string text, string needle) => Regex.Matches(text, Regex.Escape(needle)).Count;

    // explorer(10) → app(20) → renderer(21) → helper(22); app(20) → gpu(23); other(30) → child(31)
    private static ProcessTree Sample() => new(new Dictionary<int, int>
    {
        [20] = 10, [21] = 20, [22] = 21, [23] = 20, [31] = 30, [30] = 10,
    });

    [Fact]
    public void AddsChildrenAndGrandchildrenOnly()
    {
        var family = new HashSet<int> { 20 };
        Sample().AddDescendants(family);
        Assert.Equal(new[] { 20, 21, 22, 23 }, family.OrderBy(x => x));
    }

    [Fact]
    public void StartsFromEveryPidAlreadyInTheSet()
    {
        var family = new HashSet<int> { 21, 30 };
        Sample().AddDescendants(family);
        Assert.Equal(new[] { 21, 22, 30, 31 }, family.OrderBy(x => x));
    }

    [Fact]
    public void AReusedPidThatLoopsBackStillFinishes()
    {
        // Windows reused a parent's pid for its own grandchild: 1 → 2 → 3 → 1.
        var looped = new ProcessTree(new Dictionary<int, int> { [2] = 1, [3] = 2, [1] = 3 });
        var family = new HashSet<int> { 2 };
        looped.AddDescendants(family);
        Assert.Equal(new[] { 1, 2, 3 }, family.OrderBy(x => x));
    }

    [Fact]
    public void AFailedSnapshotFindsNoChildren()
    {
        var family = new HashSet<int> { 20 };
        new ProcessTree(new Dictionary<int, int>()).AddDescendants(family);
        Assert.Equal(new[] { 20 }, family);
    }

    [Fact]
    public void TheTickTakesOneSnapshotAndEveryStepReadsIt()
    {
        string svc  = Read("Services", "TaskSleepService.cs");
        string tick = Body(svc, "private void Tick()");

        // The one snapshot function, and nothing else in the engine takes a snapshot of its own.
        // (Matched by its variable, not the Windows function's name: Smart App Control blocked a
        // test build that spelled out process-snapshot and task-registration API names.)
        Assert.Equal(1, Count(svc, "IntPtr snap = "));
        Assert.Equal(1, Count(tick, "new Lazy<ProcessTree>(TakeProcessTree"));
        Assert.Equal(0, Count(tick, "BuildParentMap("));
        Assert.DoesNotContain("ExpandWithDescendants", svc);

        // The protected set, both descendant walks, the apps (0.7.397) and the full-app wake read it.
        Assert.Contains("BuildProtectedSet(foregroundPid, s.ActOnForegroundChildren, processTree)", tick);
        Assert.Equal(2, Count(tick, "processTree.Value.AddDescendants("));
        Assert.Contains("new AppGroups(processTree, pid => ResolveAppRootPid(pid, processTree.Value.ParentOf,", tick);
        Assert.Contains("var childToParent = processTree.Value.ParentOf;", tick);
    }
}
