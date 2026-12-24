using System.Numerics;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground.Build;

namespace MappingTheRealm.Ground;

internal sealed class NarrowWalks
{
    internal readonly record struct Edge(int From, int To, Vector3 A, Vector3 B);
    internal readonly Edge[] Edges;
    internal readonly int[] Start;

    internal NarrowWalks(int polygons, List<Edge> pairs, bool ordered = false)
    {
        for (var i = 0; i < pairs.Count; i++)
        {
            var e = pairs[i];
            if (e.From > e.To) pairs[i] = new(e.To, e.From, e.B, e.A);
        }
        if (!ordered)
            pairs.Sort(static (a, b) => a.From != b.From ? a.From.CompareTo(b.From) : a.To.CompareTo(b.To));
        Start = new int[polygons + 1];
        foreach (var e in pairs)
        {
            Start[e.From + 1]++;
            Start[e.To + 1]++;
        }
        for (var p = 0; p < polygons; p++) Start[p + 1] += Start[p];
        Edges = new Edge[pairs.Count * 2];
        var next = (int[])Start.Clone();
        foreach (var e in pairs)
        {
            Edges[next[e.From]++] = e;
            Edges[next[e.To]++] = new(e.To, e.From, e.B, e.A);
        }
    }

    internal static NarrowWalks? Build(NavTile tile, SampleGrid grid, Connectivity conn, BodyQueries body, BodyParams bp)
    {
        PointLocator? locator = null;
        var scratch = new List<float>();
        var best = new Dictionary<(int, int), Edge>();
        for (var s = 0; s < grid.SampleCount; s++)
        {
            if (conn.Region[s] < 0 || grid.Bridge[s]) continue;
            var links = 0;
            for (var d = 0; d < 4; d++)
                if (conn.Link[s * 4 + d] >= 0) links++;
            if (links > 1) continue;
            var c = grid.SampleColumn[s];
            var a = grid.Position(s);
            for (var dj = -2; dj <= 2; dj++)
                for (var di = -2; di <= 2; di++)
                {
                    if (di * di + dj * dj is < 2 or > 5) continue;
                    int i = c % grid.Size + di, j = c / grid.Size + dj;
                    if ((uint)i >= grid.Size || (uint)j >= grid.Size) continue;
                    var column = j * grid.Size + i;
                    for (var t = grid.ColumnStart[column]; t < grid.ColumnStart[column + 1]; t++)
                    {
                        if (grid.Bridge[t] || conn.Region[t] < 0 || conn.Region[t] == conn.Region[s]
                            || Math.Abs(grid.Height[t] - a.Y) > bp.StepHeight) continue;
                        var b = grid.Position(t);
                        var key = (Math.Min(conn.Region[s], conn.Region[t]), Math.Max(conn.Region[s], conn.Region[t]));
                        if (best.TryGetValue(key, out var old) && Vector3.DistanceSquared(old.A, old.B) <= Vector3.DistanceSquared(a, b)) continue;
                        if (!Connectivity.SupportedWalk(body, bp, a, b, scratch)) continue;
                        locator ??= new PointLocator(NavWorld.Unlinked(tile));
                        if (!Locate(a, out var from, out var p) || !Locate(b, out var to, out var q) || from == to) continue;
                        if ((p != a || q != b) && !Connectivity.SupportedWalk(body, bp, p, q, scratch)) continue;
                        best[key] = new(PolyRef.Poly(from), PolyRef.Poly(to), p, q);
                    }
                }
        }
        return best.Count == 0 ? null : new(tile.PolyCount, [.. best.Values]);

        bool Locate(Vector3 p, out long poly, out Vector3 point)
        {
            point = p;
            poly = locator!.Locate(p, 0.1f);
            if (poly != PolyRef.None) return true;
            if (!locator.Nearest(p, new(0.1f), 0.1f, out poly, out point)
                || !body.HighestSupport(point, bp.StepHeight, out var h) || Math.Abs(h - p.Y) > 0.1f) return false;
            point.Y = h;
            return body.Clear(point);
        }
    }
}
