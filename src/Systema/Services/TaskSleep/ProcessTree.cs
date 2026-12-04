// ════════════════════════════════════════════════════════════════════════════
// ProcessTree.cs  ·  Which process started which, from ONE snapshot per tick
// ════════════════════════════════════════════════════════════════════════════
//
// The engine's tick needs the process tree in several places: the foreground app's
// children, the whole tree of every app you're using, a hidden app's family, the
// parent map for napping an app's children, and the full-app wake. Each of those
// used to take its own Toolhelp snapshot, up to five per tick. One snapshot costs
// about 4 ms on a quiet PC with 230 processes (measured on an i7-11800H; about 12 ms
// while builds were running), so the engine spent around 2% of a core every second on
// them while anything was napped, and more on a busy PC.
// Now the tick takes one, the first time a step needs it, and every step reads it.
//
// Related: TaskSleepService.Tick (TakeProcessTree), ProcessTreeTests.
// ════════════════════════════════════════════════════════════════════════════

namespace Systema.Services.TaskSleep;

internal sealed class ProcessTree
{
    /// <summary>child pid → parent pid. Shared by the whole tick: read it, never change it.</summary>
    public Dictionary<int, int> ParentOf { get; }

    public ProcessTree(Dictionary<int, int> parentOf) => ParentOf = parentOf;

    private Dictionary<int, List<int>>? _childrenOf;

    /// <summary>parent pid → its children, worked out once from <see cref="ParentOf"/>.</summary>
    private Dictionary<int, List<int>> ChildrenOf
    {
        get
        {
            if (_childrenOf != null) return _childrenOf;
            var map = new Dictionary<int, List<int>>();
            foreach (var (child, parent) in ParentOf)
            {
                if (!map.TryGetValue(parent, out var kids)) map[parent] = kids = new List<int>();
                kids.Add(child);
            }
            return _childrenOf = map;
        }
    }

    /// <summary>
    /// <paramref name="root"/> and every process under it, root first. A pid Windows reused can
    /// loop back on itself; each pid is listed once, so that's safe.
    /// </summary>
    public List<int> TreeFrom(int root)
    {
        var tree = new List<int>();
        var seen = new HashSet<int> { root };
        var queue = new Queue<int>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            int cur = queue.Dequeue();
            tree.Add(cur);
            if (ChildrenOf.TryGetValue(cur, out var kids))
                foreach (int k in kids)
                    if (seen.Add(k)) queue.Enqueue(k);
        }
        return tree;
    }

    /// <summary>
    /// Adds every descendant of the pids already in <paramref name="family"/> to it: children,
    /// grandchildren and so on. A pid Windows reused can make the snapshot loop back on itself,
    /// which is safe here, because a pid already in the set is never added twice.
    /// </summary>
    public void AddDescendants(HashSet<int> family)
    {
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var (child, parent) in ParentOf)
                if (family.Contains(parent) && family.Add(child))
                    changed = true;
        }
    }
}
