namespace MappingTheRealm.Transfers;

internal sealed class PieceGraph
{
    private readonly List<int>?[] edges;
    private readonly bool[]?[] reachable;
    private readonly int[] seenVersion;
    private readonly int[] queue;
    private int version = 1;

    public PieceGraph(int[][] component, HashSet<(int, int)> linked)
    {
        var count = 0;
        foreach (var tile in component)
            foreach (var piece in tile)
                count = Math.Max(count, piece + 1);
        edges = new List<int>?[count];
        reachable = new bool[]?[count];
        seenVersion = new int[count];
        queue = new int[count];
        foreach (var (source, target) in linked)
            Add(source, target);
    }

    public void Add(int source, int target)
    {
        var outgoing = edges[source] ??= [];
        if (outgoing.Contains(target))
            return;
        outgoing.Add(target);
        version++;
    }

    public bool Reaches(int source, int target)
    {
        var seen = reachable[source] ??= new bool[edges.Length];
        if (seenVersion[source] != version)
        {
            Array.Clear(seen);
            var head = 0;
            var tail = 0;
            queue[tail++] = source;
            seen[source] = true;
            while (head < tail)
            {
                var outgoing = edges[queue[head++]];
                if (outgoing is null)
                    continue;
                foreach (var next in outgoing)
                    if (!seen[next])
                    {
                        seen[next] = true;
                        queue[tail++] = next;
                    }
            }
            seenVersion[source] = version;
        }
        return seen[target];
    }
}
