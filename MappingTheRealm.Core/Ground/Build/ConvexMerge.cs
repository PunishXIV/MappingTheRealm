namespace MappingTheRealm.Ground.Build;

public static class ConvexMerge
{
    private struct Edge
    {
        public int Start;
        public int Triangle;
        public int Next;
        public int Prev;
        public int Twin;
        public bool Removed;
    }

    private readonly record struct Candidate(int Edge, double LengthSquared);

    public static List<int[]> Merge(IReadOnlyList<(double X, double Z)> points,
        IReadOnlyList<(int A, int B, int C)> triangles, Func<int, int, bool> isConstrained)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(triangles);
        ArgumentNullException.ThrowIfNull(isConstrained);

        var count = triangles.Count;
        var edges = new Edge[count * 3];
        var owners = new int[count];
        var sizes = new int[count];
        var pending = new Dictionary<long, int>(count * 2);
        var candidates = new List<Candidate>(edges.Length / 2);

        for (var i = 0; i < count; i++)
        {
            owners[i] = i;
            sizes[i] = 1;
            var (a, b, c) = triangles[i];
            var ab = 3 * i;
            var bc = ab + 1;
            var ca = ab + 2;
            edges[ab] = new Edge { Start = a, Triangle = i, Next = bc, Prev = ca, Twin = -1 };
            edges[bc] = new Edge { Start = b, Triangle = i, Next = ca, Prev = ab, Twin = -1 };
            edges[ca] = new Edge { Start = c, Triangle = i, Next = ab, Prev = bc, Twin = -1 };
            Pair(ab, b);
            Pair(bc, c);
            Pair(ca, a);
        }

        foreach (var candidate in candidates)
            TryMerge(candidate.Edge);
        var surviving = 0;
        for (var i = 0; i < candidates.Count; i++)
            if (!edges[candidates[i].Edge].Removed)
                candidates[surviving++] = candidates[i];
        candidates.RemoveRange(surviving, candidates.Count - surviving);
        candidates.Sort(static (a, b) => b.LengthSquared.CompareTo(a.LengthSquared));
        foreach (var candidate in candidates)
            TryMerge(candidate.Edge);

        var result = new List<int[]>();
        var visited = new bool[edges.Length];
        var polygon = new List<int>();
        for (var edge = 0; edge < edges.Length; edge++)
        {
            if (edges[edge].Removed || visited[edge])
                continue;
            polygon.Clear();
            var cursor = edge;
            do
            {
                if (visited[cursor])
                    throw new InvalidOperationException("Polygon boundary is not a cycle.");
                visited[cursor] = true;
                polygon.Add(edges[cursor].Start);
                cursor = edges[cursor].Next;
            } while (cursor != edge);
            result.Add(polygon.ToArray());
        }
        return result;

        void Pair(int edge, int end)
        {
            var key = MeshEdgeKey.Undirected(edges[edge].Start, end);
            if (pending.Remove(key, out var other))
            {
                edges[edge].Twin = other;
                edges[other].Twin = edge;
                var a = points[edges[edge].Start];
                var b = points[end];
                var dx = a.X - b.X;
                var dz = a.Z - b.Z;
                candidates.Add(new(other, dx * dx + dz * dz));
            }
            else
                pending.Add(key, edge);
        }

        int Root(int triangle)
        {
            while (owners[triangle] != triangle)
            {
                owners[triangle] = owners[owners[triangle]];
                triangle = owners[triangle];
            }
            return triangle;
        }

        bool Convex(int before, int at, int after)
        {
            var a = points[before];
            var b = points[at];
            var c = points[after];
            var ux = b.X - a.X;
            var uz = b.Z - a.Z;
            var vx = c.X - b.X;
            var vz = c.Z - b.Z;
            var cross = ux * vz - uz * vx;
            return cross >= -1e-12 * Math.Sqrt((ux * ux + uz * uz) * (vx * vx + vz * vz));
        }

        void TryMerge(int edge)
        {
            if (edges[edge].Removed || edges[edge].Twin < 0)
                return;
            var rootA = Root(edges[edge].Triangle);
            var rootB = Root(edges[edges[edge].Twin].Triangle);
            if (rootA == rootB)
                return;

            var first = edge;
            var last = edge;
            while (edges[edges[first].Prev].Twin == edges[edges[first].Twin].Next)
                first = edges[first].Prev;
            while (edges[edges[last].Next].Twin == edges[edges[last].Twin].Prev)
                last = edges[last].Next;

            var cursor = first;
            do
            {
                if (isConstrained(edges[cursor].Start, edges[edges[cursor].Next].Start))
                    return;
                if (cursor == last)
                    break;
                cursor = edges[cursor].Next;
            } while (true);

            var leftA = edges[first].Prev;
            var leftB = edges[edges[first].Twin].Next;
            var rightA = edges[last].Next;
            var rightB = edges[edges[last].Twin].Prev;
            if (!Convex(edges[leftA].Start, edges[first].Start, edges[edges[leftB].Next].Start) ||
                !Convex(edges[rightB].Start, edges[rightA].Start, edges[edges[rightA].Next].Start))
                return;

            cursor = first;
            while (true)
            {
                edges[cursor].Removed = true;
                edges[edges[cursor].Twin].Removed = true;
                if (cursor == last)
                    break;
                cursor = edges[cursor].Next;
            }
            edges[leftA].Next = leftB;
            edges[leftB].Prev = leftA;
            edges[rightB].Next = rightA;
            edges[rightA].Prev = rightB;

            if (sizes[rootA] < sizes[rootB])
                (rootA, rootB) = (rootB, rootA);
            owners[rootB] = rootA;
            sizes[rootA] += sizes[rootB];
        }
    }
}
