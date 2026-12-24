using System.Numerics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Ground.Build;

public sealed class ChainPoints
{
    public List<Vector3> Points { get; } = [];
    public List<int> Kept { get; } = [];
}

public static class ChainGeometry
{
    private const int SmallPiece = 8;

    public static Vector2 Corner(SampleGrid grid, int corner)
    {
        var stride = grid.Size + 1;
        return new(grid.MinX + corner % stride * grid.Spacing, grid.MinZ + corner / stride * grid.Spacing);
    }

    public static ChainPoints[] Refine(SampleGrid grid, Outlines outlines, BodyQueries body, BodyParams bodyParams, BuilderSettings settings,
        int maxParallelism = -1)
    {
        var result = new ChainPoints[outlines.Chains.Count];
        Parallel.For(0, outlines.Chains.Count, new ParallelOptions { MaxDegreeOfParallelism = maxParallelism }, c =>
        {
            var chain = outlines.Chains[c];
            var points = new ChainPoints();
            var scratch = new List<float>();
            if (chain.Kind == BoundaryKind.Seam)
                AddSeamPoints(grid, body, bodyParams, settings, chain, points);
            else
                foreach (var edge in chain.Edges)
                    points.Points.Add(RefineEdge(grid, body, bodyParams, settings, chain.Kind, edge, scratch));
            result[c] = points;
        });
        return result;
    }

    private static void AddSeamPoints(SampleGrid grid, BodyQueries body, BodyParams bodyParams, BuilderSettings settings, Chain chain, ChainPoints points)
    {
        var edges = chain.Edges;
        var all = new List<Vector3>(edges.Length + 1) { Support(Corner(grid, chain.StartCorner), grid.Height[edges[0].Sample]) };
        var keep = new List<bool>(edges.Length + 1) { true };
        for (var k = 0; k + 1 < edges.Length; k++)
        {
            var c = grid.SampleColumn[edges[k].Sample];
            var (i, j) = (c % grid.Size, c / grid.Size);
            (int ei, int ej) = edges[k].Dir switch { 0 => (1, 1), 1 => (0, 0), 2 => (0, 1), _ => (1, 0) };
            all.Add(Support(Corner(grid, (j + ej) * (grid.Size + 1) + i + ei), grid.Height[edges[k].Sample]));
            keep.Add(edges[k].Dir != edges[k + 1].Dir);
        }
        all.Add(Support(Corner(grid, chain.EndCorner), grid.Height[edges[^1].Sample]));
        keep.Add(true);
        for (int a = 0, b = 1; b < all.Count; b++)
            if (keep[b])
            {
                VerticalDouglasPeucker(all, a, b, settings.SeamHeightError, keep);
                a = b;
            }
        for (var k = 1; k + 1 < all.Count; k++)
            if (keep[k])
                points.Points.Add(all[k]);

        Vector3 Support(Vector2 p, float guess) =>
            new(p.X, body.HighestSupport(new(p.X, guess, p.Y), bodyParams.StepHeight, out var y) ? y : guess, p.Y);
    }

    private static void VerticalDouglasPeucker(List<Vector3> points, int a, int b, float tolerance, List<bool> keep)
    {
        if (b - a < 2)
            return;
        var length = Vector2.Distance(Flat(points[a]), Flat(points[b]));
        var (worst, worstError) = (-1, tolerance);
        for (var m = a + 1; m < b; m++)
        {
            var t = length > 0 ? Vector2.Distance(Flat(points[a]), Flat(points[m])) / length : 0;
            var error = MathF.Abs(points[m].Y - (points[a].Y + t * (points[b].Y - points[a].Y)));
            if (error > worstError)
                (worst, worstError) = (m, error);
        }
        if (worst < 0)
            return;
        keep[worst] = true;
        VerticalDouglasPeucker(points, a, worst, tolerance, keep);
        VerticalDouglasPeucker(points, worst, b, tolerance, keep);
    }

    private static Vector3 RefineEdge(SampleGrid grid, BodyQueries body, BodyParams bodyParams, BuilderSettings settings, BoundaryKind kind, BoundaryEdge edge,
        List<float> scratch)
    {
        var inside = grid.Position(edge.Sample);
        var h = inside.Y;
        var (di, dj) = Connectivity.Directions[edge.Dir];
        var dir = new Vector2(di, dj);
        var a = new Vector2(inside.X, inside.Z);
        var midpoint = a + dir * (grid.Spacing * 0.5f);
        var position = midpoint;
        if (kind is BoundaryKind.Wall or BoundaryKind.StepUp or BoundaryKind.Ledge)
        {
            var b = a + dir * grid.Spacing;
            if (Holds(a) && !Holds(b))
            {
                float lo = 0, hi = grid.Spacing;
                while (hi - lo > settings.RefineTolerance)
                {
                    var mid = (lo + hi) * 0.5f;
                    if (Holds(a + dir * mid))
                        lo = mid;
                    else
                        hi = mid;
                }
                position = a + dir * lo;
            }
        }
        var y = body.HighestSupport(new(position.X, h, position.Y), bodyParams.StepHeight, out var support) ? support : h;
        return new(position.X, y, position.Y);

        bool Holds(Vector2 p) => kind switch
        {
            BoundaryKind.Wall or BoundaryKind.StepUp => body.Clear(new(p.X, h, p.Y)),
            BoundaryKind.Ledge => body.NearestSupport(new(p.X, h, p.Y), bodyParams.StepHeight, out _)
                || body.HeldPastEdge(new(p.X, h, p.Y), scratch, out _),
            _ => false,
        };
    }

    public static void Simplify(SampleGrid grid, Outlines outlines, ChainPoints[] points, BuilderSettings settings)
    {
        var boundary = new Dictionary<int, int>();
        for (var c = 0; c < outlines.Chains.Count; c++)
        {
            boundary[outlines.Chains[c].Region] = boundary.GetValueOrDefault(outlines.Chains[c].Region) + points[c].Points.Count;
            if (outlines.Chains[c].OtherRegion >= 0)
                boundary[outlines.Chains[c].OtherRegion] = boundary.GetValueOrDefault(outlines.Chains[c].OtherRegion) + points[c].Points.Count;
        }
        for (var c = 0; c < outlines.Chains.Count; c++)
        {
            var chain = outlines.Chains[c];
            var kept = points[c].Kept;
            kept.Clear();
            var pts = points[c].Points;
            if (pts.Count == 0)
                continue;
            var start = Corner(grid, chain.StartCorner);
            var end = Corner(grid, chain.EndCorner);
            var (inset, tolerance) = Limits(chain.Kind, settings);
            if (chain.Kind == BoundaryKind.Seam || boundary[chain.Region] <= SmallPiece
                || (chain.OtherRegion >= 0 && boundary[chain.OtherRegion] <= SmallPiece))
            {
                kept.AddRange(Enumerable.Range(0, pts.Count));
                continue;
            }
            if (chain.Closed)
            {
                var far = 0;
                for (var i = 1; i < pts.Count; i++)
                    if (Vector2.DistanceSquared(Flat(pts[i]), start) > Vector2.DistanceSquared(Flat(pts[far]), start))
                        far = i;
                DouglasPeucker(pts, start, -1, far, inset, tolerance, kept);
                kept.Add(far);
                DouglasPeucker(pts, Flat(pts[far]), far, pts.Count, inset, tolerance, kept, end);
                if (kept.Count < 2 && pts.Count >= 2)
                {
                    var axis = Flat(pts[far]) - start;
                    var extra = Enumerable.Range(0, pts.Count).Where(i => i != far)
                        .MaxBy(i => MathF.Abs(axis.X * (pts[i].Z - start.Y) - axis.Y * (pts[i].X - start.X)));
                    kept.Add(extra);
                }
            }
            else
                DouglasPeucker(pts, start, -1, pts.Count, inset, tolerance, kept, end);
            kept.Sort();
        }
        KeepLoopsTriangles(grid, outlines, points);
        RepairIntersections(grid, outlines, points);
    }

    private static void KeepLoopsTriangles(SampleGrid grid, Outlines outlines, ChainPoints[] points)
    {
        foreach (var region in outlines.Regions)
            foreach (var loop in region.Loops)
            {
                while (true)
                {
                    var distinct = new HashSet<Vector2>();
                    foreach (var r in loop)
                    {
                        var chain = outlines.Chains[r.Chain];
                        distinct.Add(Corner(grid, chain.StartCorner));
                        distinct.Add(Corner(grid, chain.EndCorner));
                        foreach (var k in points[r.Chain].Kept)
                            distinct.Add(Flat(points[r.Chain].Points[k]));
                    }
                    if (distinct.Count >= 3)
                        break;
                    var added = false;
                    foreach (var r in loop.OrderByDescending(r => points[r.Chain].Points.Count - points[r.Chain].Kept.Count))
                    {
                        var cp = points[r.Chain];
                        var candidates = Enumerable.Range(0, cp.Points.Count).Where(i => !cp.Kept.Contains(i)).ToList();
                        if (candidates.Count == 0)
                            continue;
                        cp.Kept.Add(candidates[candidates.Count / 2]);
                        cp.Kept.Sort();
                        added = true;
                        break;
                    }
                    if (!added)
                        break;
                }
            }
    }

    private static (float inset, float tolerance) Limits(BoundaryKind kind, BuilderSettings settings) => kind switch
    {
        BoundaryKind.Wall or BoundaryKind.StepUp => (settings.WallInset, settings.SimplifyTolerance),
        _ => (settings.SimplifyTolerance, settings.SimplifyTolerance),
    };

    private static Vector2 Flat(Vector3 p) => new(p.X, p.Z);

    private static void DouglasPeucker(List<Vector3> pts, Vector2 a, int first, int last, float inset, float tolerance, List<int> kept, Vector2? endPoint = null)
    {
        var b = last >= pts.Count ? endPoint!.Value : Flat(pts[last]);
        if (last - first < 2)
            return;
        var seg = b - a;
        var len = seg.Length();
        var worst = -1;
        var worstRatio = 1.0;
        for (var i = first + 1; i < last; i++)
        {
            var p = Flat(pts[i]);
            double d = len < 1e-6f ? (p - a).Length() : (seg.X * (p.Y - a.Y) - seg.Y * (p.X - a.X)) / len;
            var ratio = d > 0 ? d / inset : -d / tolerance;
            if (ratio > worstRatio)
                (worstRatio, worst) = (ratio, i);
        }
        if (worst < 0)
            return;
        kept.Add(worst);
        DouglasPeucker(pts, a, first, worst, inset, tolerance, kept);
        DouglasPeucker(pts, Flat(pts[worst]), worst, last, inset, tolerance, kept, endPoint);
    }

    private static void RepairIntersections(SampleGrid grid, Outlines outlines, ChainPoints[] points)
    {
        var segments = new List<(Vector2 a, Vector2 b, int chain, int lo, int hi)>();
        var seen = new HashSet<int>();
        var cells = new Dictionary<(int, int), List<int>>();
        var cellLists = new List<List<int>>();
        var reported = new HashSet<(int, int)>();
        var crossings = new List<(int, int)>();
        for (var round = 0; round < 64; round++)
        {
            var changed = false;
            foreach (var region in outlines.Regions)
            {
                segments.Clear();
                seen.Clear();
                foreach (var loop in region.Loops)
                    foreach (var r in loop)
                        if (seen.Add(r.Chain))
                            AddSegments(grid, outlines.Chains[r.Chain], points[r.Chain], r.Chain, segments);
                Crossings(segments, cells, cellLists, reported, crossings);
                foreach (var (i, j) in crossings)
                {
                    changed |= Reinsert(points, segments[i]);
                    changed |= Reinsert(points, segments[j]);
                }
            }
            if (!changed)
                return;
        }
    }

    private static void AddSegments(SampleGrid grid, Chain chain, ChainPoints cp, int chainIndex, List<(Vector2, Vector2, int, int, int)> segments)
    {
        var prev = Corner(grid, chain.StartCorner);
        var prevIndex = -1;
        foreach (var k in cp.Kept)
        {
            var p = Flat(cp.Points[k]);
            segments.Add((prev, p, chainIndex, prevIndex, k));
            (prev, prevIndex) = (p, k);
        }
        segments.Add((prev, Corner(grid, chain.EndCorner), chainIndex, prevIndex, cp.Points.Count));
    }

    private static bool Reinsert(ChainPoints[] points, (Vector2 a, Vector2 b, int chain, int lo, int hi) s)
    {
        if (s.hi - s.lo < 2)
            return false;
        var cp = points[s.chain];
        var seg = s.b - s.a;
        var len = Math.Max(seg.Length(), 1e-6f);
        var best = -1;
        var bestD = -1.0;
        for (var i = s.lo + 1; i < s.hi; i++)
        {
            var p = Flat(cp.Points[i]);
            var d = Math.Abs(seg.X * (p.Y - s.a.Y) - seg.Y * (p.X - s.a.X)) / len;
            if (d > bestD)
                (bestD, best) = (d, i);
        }
        var at = cp.Kept.BinarySearch(best);
        if (at >= 0)
            return false;
        cp.Kept.Insert(~at, best);
        return true;
    }

    private static bool Conflict(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        var o1 = Predicates.Orient2D(a.X, a.Y, b.X, b.Y, c.X, c.Y);
        var o2 = Predicates.Orient2D(a.X, a.Y, b.X, b.Y, d.X, d.Y);
        var o3 = Predicates.Orient2D(c.X, c.Y, d.X, d.Y, a.X, a.Y);
        var o4 = Predicates.Orient2D(c.X, c.Y, d.X, d.Y, b.X, b.Y);
        if (o1 * o2 < 0 && o3 * o4 < 0)
            return true;
        return (o1 == 0 && c != a && c != b && OnSegment(a, b, c))
            || (o2 == 0 && d != a && d != b && OnSegment(a, b, d))
            || (o3 == 0 && a != c && a != d && OnSegment(c, d, a))
            || (o4 == 0 && b != c && b != d && OnSegment(c, d, b));
    }

    private static bool OnSegment(Vector2 a, Vector2 b, Vector2 p)
        => p.X >= MathF.Min(a.X, b.X) && p.X <= MathF.Max(a.X, b.X) && p.Y >= MathF.Min(a.Y, b.Y) && p.Y <= MathF.Max(a.Y, b.Y);

    private static void Crossings(List<(Vector2 a, Vector2 b, int chain, int lo, int hi)> segments,
        Dictionary<(int, int), List<int>> cells, List<List<int>> cellLists, HashSet<(int, int)> reported, List<(int, int)> crossings)
    {
        cells.Clear();
        reported.Clear();
        crossings.Clear();
        var usedLists = 0;
        const double Margin = 1e-3;
        for (var i = 0; i < segments.Count; i++)
        {
            var (a, b, _, _, _) = segments[i];
            double minX = Math.Min(a.X, b.X), maxX = Math.Max(a.X, b.X), dx = (double)b.X - a.X, dz = (double)b.Y - a.Y;
            for (var x = (int)Math.Floor(minX - Margin); x <= (int)Math.Floor(maxX + Margin); x++)
            {
                double z0 = Math.Min(a.Y, b.Y), z1 = Math.Max(a.Y, b.Y);
                if (dx != 0)
                {
                    var lo = Math.Max(minX, x - Margin);
                    var hi = Math.Min(maxX, x + 1 + Margin);
                    if (lo > hi)
                        continue;
                    var za = a.Y + (lo - a.X) / dx * dz;
                    var zb = a.Y + (hi - a.X) / dx * dz;
                    (z0, z1) = (Math.Max(z0, Math.Min(za, zb)), Math.Min(z1, Math.Max(za, zb)));
                }
                for (var z = (int)Math.Floor(z0 - Margin); z <= (int)Math.Floor(z1 + Margin); z++)
                {
                    if (!cells.TryGetValue((x, z), out var list))
                    {
                        if (usedLists == cellLists.Count)
                            cellLists.Add(new List<int>());
                        list = cellLists[usedLists++];
                        list.Clear();
                        cells[(x, z)] = list;
                    }
                    list.Add(i);
                }
            }
        }
        foreach (var list in cells.Values)
            for (var p = 0; p < list.Count; p++)
                for (var q = p + 1; q < list.Count; q++)
                {
                    var (i, j) = (Math.Min(list[p], list[q]), Math.Max(list[p], list[q]));
                    if (reported.Contains((i, j)))
                        continue;
                    var (a, b, _, _, _) = segments[i];
                    var (c, d, _, _, _) = segments[j];
                    if (Conflict(a, b, c, d))
                    {
                        reported.Add((i, j));
                        crossings.Add((i, j));
                    }
                }
    }
}
