// ════════════════════════════════════════════════════════════════════════════
// AppGroups.cs  ·  The apps one engine pass sees, and which processes each one runs
// ════════════════════════════════════════════════════════════════════════════
//
// The Systema Engine naps an app as a unit (0.7.397): when any nap rule picks up a process, the
// whole app it belongs to goes to sleep with it, and "is it idle" and "is it busy" are asked of
// the whole app. An app is its top process (found by climbing only through the same app:
// Core/AppGroupRules.cs, TaskSleepService.ResolveAppRootPid) and every process under it.
//
// Worked out lazily and once per pass: the first question about a process climbs its tree, and
// every later question about the same app reads the answer.
//
// Related: TaskSleepService.Tick (builds it), TaskSleepService.NapTriggers.cs (asks it),
// ProcessTree (the one snapshot it reads), WholeAppNapTests.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Services.TaskSleep;

internal sealed class AppGroups
{
    private readonly Lazy<ProcessTree> _tree;
    private readonly Func<int, int> _findTop;
    private readonly Dictionary<int, int> _topOf = new();
    private readonly Dictionary<int, List<int>> _processesOf = new();

    /// <param name="tree">The pass's one process-tree snapshot.</param>
    /// <param name="findTop">Climbs from a process to its app's top process.</param>
    public AppGroups(Lazy<ProcessTree> tree, Func<int, int> findTop)
    {
        _tree = tree;
        _findTop = findTop;
    }

    /// <summary>The top process of the app <paramref name="pid"/> belongs to.</summary>
    public int TopOf(int pid)
    {
        if (!_topOf.TryGetValue(pid, out int top)) _topOf[pid] = top = _findTop(pid);
        return top;
    }

    /// <summary>Every process of the app <paramref name="pid"/> belongs to, its top process first.</summary>
    public List<int> AppOf(int pid)
    {
        int top = TopOf(pid);
        if (!_processesOf.TryGetValue(top, out var app)) _processesOf[top] = app = _tree.Value.TreeFrom(top);
        return app;
    }

    /// <summary>The whole app's CPU use: the sum of its processes', in the engine's units.</summary>
    public double CpuOf(int pid, Dictionary<int, double> cpuMap)
    {
        double total = 0;
        foreach (int p in AppOf(pid))
            if (cpuMap.TryGetValue(p, out double cpu)) total += cpu;
        return total;
    }
}
