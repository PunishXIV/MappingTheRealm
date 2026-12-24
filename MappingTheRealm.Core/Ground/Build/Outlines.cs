using MappingTheRealm.Geometry;

namespace MappingTheRealm.Ground.Build;

public enum BoundaryKind : byte
{
    Wall,
    Ledge,
    StepUp,
    Seam = 4,
    Portal,
}

public readonly record struct BoundaryEdge(int Sample, int Dir);

public sealed class Chain
{
    public required int Region { get; init; }
    public required int OtherRegion { get; init; }
    public required BoundaryKind Kind { get; init; }
    public required int StartCorner { get; init; }
    public required int EndCorner { get; init; }
    public required bool Closed { get; init; }
    public required BoundaryEdge[] Edges { get; init; }
}

public readonly record struct ChainRef(int Chain, bool Reversed);

public sealed class RegionOutline
{
    public List<ChainRef[]> Loops { get; } = [];
}

public sealed class Outlines
{
    public List<Chain> Chains { get; } = [];
    public RegionOutline[] Regions { get; }

    private Outlines(int regionCount)
    {
        Regions = new RegionOutline[regionCount];
        for (var r = 0; r < regionCount; r++)
            Regions[r] = new();
    }

    private static readonly (int si, int sj, int ei, int ej)[] Side = [(1, 0, 1, 1), (0, 1, 0, 0), (1, 1, 0, 1), (0, 0, 1, 0)];
    private static readonly (int dx, int dz)[] Walk = [(0, 1), (0, -1), (-1, 0), (1, 0)];

    public static Outlines Build(SampleGrid grid, Connectivity conn, BodyQueries body, BodyParams bodyParams, BuilderSettings settings)
    {
        var outlines = new Outlines(conn.RegionCount);
        var size = grid.Size;

        var edgesByRegion = new List<(BoundaryEdge edge, BoundaryKind kind, int other)>[conn.RegionCount];
        for (var r = 0; r < conn.RegionCount; r++)
            edgesByRegion[r] = [];
        for (var s = 0; s < grid.SampleCount; s++)
        {
            var region = conn.Region[s];
            if (region < 0)
                continue;
            var c = grid.SampleColumn[s];
            var (i, j) = (c % size, c / size);
            for (var d = 0; d < 4; d++)
            {
                var (ni, nj) = (i + Connectivity.Directions[d].di, j + Connectivity.Directions[d].dj);
                if (ni >= 0 && nj >= 0 && ni < size && nj < size && ColumnHasRegion(grid, conn, nj * size + ni, region))
                    continue;
                var (kind, other) = Classify(grid, conn, body, bodyParams, settings, s, d, ni, nj);
                edgesByRegion[region].Add((new(s, d), kind, other));
            }
        }

        var portalChains = new Dictionary<(int, int, int, int), int>();
        var corners = (size + 1) * (size + 1);
        var firstOutgoing = new int[corners];
        var lastOutgoing = new int[corners];
        var touchedCorners = new List<int>();
        Array.Fill(firstOutgoing, -1);
        Array.Fill(lastOutgoing, -1);
        for (var r = 0; r < conn.RegionCount; r++)
            foreach (var loop in TraceLoops(grid, edgesByRegion[r], firstOutgoing, lastOutgoing, touchedCorners))
                outlines.Regions[r].Loops.Add(SplitIntoChains(grid, outlines, portalChains, r, loop));
        foreach (var region in outlines.Regions)
            region.Loops.Sort((a, b) => Area(grid, outlines, b).CompareTo(Area(grid, outlines, a)));
        return outlines;
    }

    private static bool ColumnHasRegion(SampleGrid grid, Connectivity conn, int column, int region)
    {
        for (var t = grid.ColumnStart[column]; t < grid.ColumnStart[column + 1]; t++)
            if (conn.Region[t] == region)
                return true;
        return false;
    }

    private static (BoundaryKind, int) Classify(SampleGrid grid, Connectivity conn, BodyQueries body, BodyParams bodyParams,
        BuilderSettings settings, int s, int d, int ni, int nj)
    {
        var size = grid.Size;
        if (ni < 0 || nj < 0 || ni >= size || nj >= size)
            return (BoundaryKind.Seam, -1);
        var linked = conn.Link[s * 4 + d];
        if (linked >= 0 && conn.Region[linked] >= 0)
            return (BoundaryKind.Portal, conn.Region[linked]);

        var h = grid.Height[s];
        var nc = nj * size + ni;
        var (x, z) = (grid.CellX(ni), grid.CellZ(nj));
        if (!body.Clear(new(x, h, z)))
        {
            var reach = (int)MathF.Ceiling((bodyParams.Radius + grid.Spacing) / grid.Spacing);
            var (di, dj) = Connectivity.Directions[d];
            for (var k = 0; k < reach; k++)
            {
                var (ci, cj) = (ni + di * k, nj + dj * k);
                if (ci < 0 || cj < 0 || ci >= size || cj >= size)
                    break;
                var cc = cj * size + ci;
                for (var t = grid.ColumnStart[cc]; t < grid.ColumnStart[cc + 1]; t++)
                {
                    var rise = grid.Height[t] - h;
                    if (grid.Walkable[t] && rise > bodyParams.StepHeight && rise <= settings.MaxRise)
                        return (BoundaryKind.StepUp, -1);
                }
            }
            return (BoundaryKind.Wall, -1);
        }
        for (var t = grid.ColumnStart[nc]; t < grid.ColumnStart[nc + 1]; t++)
            if (MathF.Abs(grid.Height[t] - h) <= bodyParams.StepHeight)
                return (BoundaryKind.Wall, -1);
        return (BoundaryKind.Ledge, -1);
    }

    private static (int start, int end) Corners(SampleGrid grid, BoundaryEdge e)
    {
        var c = grid.SampleColumn[e.Sample];
        var (i, j) = (c % grid.Size, c / grid.Size);
        var (si, sj, ei, ej) = Side[e.Dir];
        var stride = grid.Size + 1;
        return ((j + sj) * stride + i + si, (j + ej) * stride + i + ei);
    }

    private static List<List<(BoundaryEdge edge, BoundaryKind kind, int other)>> TraceLoops(SampleGrid grid,
        List<(BoundaryEdge edge, BoundaryKind kind, int other)> edges,
        int[] firstOutgoing, int[] lastOutgoing, List<int> touchedCorners)
    {
        System.Diagnostics.Debug.Assert(touchedCorners.Count == 0);
        var nextOutgoing = new int[edges.Count];
        for (var k = 0; k < edges.Count; k++)
        {
            var (start, _) = Corners(grid, edges[k].edge);
            if (firstOutgoing[start] < 0)
            {
                firstOutgoing[start] = k;
                touchedCorners.Add(start);
            }
            else
                nextOutgoing[lastOutgoing[start]] = k;
            lastOutgoing[start] = k;
            nextOutgoing[k] = -1;
        }
        var used = new bool[edges.Count];
        var loopEdges = new int[edges.Count];
        var loops = new List<List<(BoundaryEdge, BoundaryKind, int)>>();
        for (var first = 0; first < edges.Count; first++)
        {
            if (used[first])
                continue;
            var length = 0;
            var k = first;
            while (!used[k])
            {
                used[k] = true;
                loopEdges[length++] = k;
                var (_, end) = Corners(grid, edges[k].edge);
                var next = -1;
                var bestTurn = int.MinValue;
                var (dx, dz) = Walk[edges[k].edge.Dir];
                for (var cand = firstOutgoing[end]; cand >= 0; cand = nextOutgoing[cand])
                {
                    if (used[cand] && cand != first)
                        continue;
                    var (ex, ez) = Walk[edges[cand].edge.Dir];
                    var cross = dx * ez - dz * ex;
                    if (cross > bestTurn)
                        (bestTurn, next) = (cross, cand);
                }
                if (next < 0)
                    throw new InvalidOperationException("open boundary loop");
                k = next;
            }
            var loop = new List<(BoundaryEdge, BoundaryKind, int)>(length);
            for (var i = 0; i < length; i++)
                loop.Add(edges[loopEdges[i]]);
            loops.Add(loop);
        }
        foreach (var corner in touchedCorners)
            firstOutgoing[corner] = lastOutgoing[corner] = -1;
        touchedCorners.Clear();
        return loops;
    }

    private static ChainRef[] SplitIntoChains(SampleGrid grid, Outlines outlines, Dictionary<(int, int, int, int), int> portalChains,
        int region, List<(BoundaryEdge edge, BoundaryKind kind, int other)> loop)
    {
        static bool SameRun((BoundaryEdge, BoundaryKind kind, int other) a, (BoundaryEdge, BoundaryKind kind, int other) b)
            => a.kind == b.kind && a.other == b.other;

        var n = loop.Count;
        var startAt = -1;
        for (var k = 0; k < n; k++)
            if (!SameRun(loop[k], loop[(k + n - 1) % n]))
            {
                startAt = k;
                break;
            }
        var refs = new List<ChainRef>();
        if (startAt < 0)
        {
            var lowest = 0;
            for (var k = 1; k < n; k++)
                if (Corners(grid, loop[k].edge).start < Corners(grid, loop[lowest].edge).start)
                    lowest = k;
            var edges = Enumerable.Range(0, n).Select(k => loop[(lowest + k) % n].edge).ToArray();
            var corner = Corners(grid, edges[0]).start;
            if (loop[0].kind == BoundaryKind.Portal && portalChains.TryGetValue((loop[0].other, region, corner, corner), out var shared))
                return [new(shared, true)];
            outlines.Chains.Add(new() { Region = region, OtherRegion = loop[0].other, Kind = loop[0].kind, StartCorner = corner, EndCorner = corner, Closed = true, Edges = edges });
            if (loop[0].kind == BoundaryKind.Portal)
                portalChains[(region, loop[0].other, corner, corner)] = outlines.Chains.Count - 1;
            refs.Add(new(outlines.Chains.Count - 1, false));
            return [.. refs];
        }

        var run = new List<BoundaryEdge>();
        for (var step = 0; step < n; step++)
        {
            var k = (startAt + step) % n;
            run.Add(loop[k].edge);
            var nextK = (k + 1) % n;
            if (step == n - 1 || !SameRun(loop[k], loop[nextK]))
            {
                var startCorner = Corners(grid, run[0]).start;
                var endCorner = Corners(grid, run[^1]).end;
                var (kind, other) = (loop[k].kind, loop[k].other);
                if (kind == BoundaryKind.Portal)
                {
                    if (portalChains.TryGetValue((other, region, endCorner, startCorner), out var existing))
                        refs.Add(new(existing, true));
                    else
                    {
                        outlines.Chains.Add(new() { Region = region, OtherRegion = other, Kind = kind, StartCorner = startCorner, EndCorner = endCorner, Closed = false, Edges = [.. run] });
                        portalChains[(region, other, startCorner, endCorner)] = outlines.Chains.Count - 1;
                        refs.Add(new(outlines.Chains.Count - 1, false));
                    }
                }
                else
                {
                    outlines.Chains.Add(new() { Region = region, OtherRegion = -1, Kind = kind, StartCorner = startCorner, EndCorner = endCorner, Closed = false, Edges = [.. run] });
                    refs.Add(new(outlines.Chains.Count - 1, false));
                }
                run.Clear();
            }
        }
        return [.. refs];
    }

    private static double Area(SampleGrid grid, Outlines outlines, ChainRef[] loop)
    {
        var stride = grid.Size + 1;
        double area = 0;
        foreach (var r in loop)
        {
            var chain = outlines.Chains[r.Chain];
            var edges = r.Reversed ? chain.Edges.Reverse() : chain.Edges;
            foreach (var e in edges)
            {
                var (a, b) = Corners(grid, e);
                if (r.Reversed)
                    (a, b) = (b, a);
                area += (double)(a % stride) * (b / stride) - (double)(b % stride) * (a / stride);
            }
        }
        return area / 2;
    }
}
