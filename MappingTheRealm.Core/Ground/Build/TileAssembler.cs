using System.Numerics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Ground.Build;

public static class TileAssembler
{
    private enum Detail { Simplified, Refined, Staircase }

    public static float DetailHeightStep(float min, float max) => MathF.Max(5 * .001f, (max - min) / 65534);

    public static ushort EncodeDetailHeight(float height, float min, float step) =>
        float.IsNaN(height) ? ushort.MaxValue : (ushort)Math.Clamp((int)MathF.Round((height - min) / step), 0, 65534);

    public static NavTile Assemble(int tileId, SampleGrid grid, Connectivity conn, Outlines outlines, ChainPoints[] chainPoints,
        BodyQueries body, BodyParams bodyParams, out int fallbackRegions, out int failedRegions)
    {
        var verts = new VertexTable(grid, outlines, chainPoints, body, bodyParams);
        var polygons = new List<int[]>();
        var polyRegions = new List<int>();
        var constrainedKind = new Dictionary<(int, int), BoundaryKind>();
        var loops = new List<int[]>();
        fallbackRegions = 0;
        failedRegions = 0;

        for (var r = 0; r < outlines.Regions.Length; r++)
        {
            List<int[]>? regionPolys = null;
            for (var detail = Detail.Simplified; detail <= Detail.Staircase; detail++)
            {
                loops.Clear();
                var valid = outlines.Regions[r].Loops.Count > 0;
                foreach (var loop in outlines.Regions[r].Loops)
                {
                    var vertices = verts.Loop(loop, r, detail, constrainedKind);
                    loops.Add(vertices);
                    if (vertices.Length < 3)
                        valid = false;
                }
                if (!valid)
                    continue;
                try
                {
                    regionPolys = Triangulate(verts, loops);
                    if (detail != Detail.Simplified)
                        fallbackRegions++;
                    break;
                }
                catch (ArgumentException)
                {
                }
            }
            if (regionPolys != null)
            {
                polygons.AddRange(regionPolys);
                for (var p = 0; p < regionPolys.Count; p++) polyRegions.Add(r);
            }
            else
                failedRegions++;
        }
        return verts.ToTile(tileId, polygons, polyRegions, conn, constrainedKind);
    }

    private static List<int[]> Triangulate(VertexTable verts, List<int[]> loops)
    {
        var byPosition = new Dictionary<(float, float), int>();
        var ids = new List<int>();
        var points = new List<Point2>();
        var localLoops = new List<IReadOnlyList<int>>();
        foreach (var loop in loops)
        {
            var l = new List<int>(loop.Length);
            foreach (var v in loop)
            {
                var p = verts.Position(v);
                if (!byPosition.TryGetValue((p.X, p.Z), out var li))
                {
                    li = points.Count;
                    byPosition[(p.X, p.Z)] = li;
                    ids.Add(v);
                    points.Add(new(p.X, p.Z));
                }
                if (l.Count == 0 || l[^1] != li)
                    l.Add(li);
            }
            while (l.Count > 1 && l[0] == l[^1])
                l.RemoveAt(l.Count - 1);
            if (l.Count >= 3)
                localLoops.Add(l);
        }
        if (localLoops.Count == 0)
            return [];
        var tri = Cdt.Triangulate(points, localLoops);
        var projected = new (double X, double Z)[points.Count];
        for (var i = 0; i < points.Count; i++)
            projected[i] = (points[i].X, points[i].Z);
        var merged = ConvexMerge.Merge(projected, tri.Triangles, tri.IsConstrained);
        for (var p = 0; p < merged.Count; p++)
        {
            var poly = merged[p];
            for (var i = 0; i < poly.Length; i++)
                poly[i] = ids[poly[i]];
        }
        return merged;
    }

    private sealed class VertexTable(SampleGrid grid, Outlines outlines, ChainPoints[] chainPoints, BodyQueries body, BodyParams bodyParams)
    {
        private readonly List<Vector3> positions = [];
        private readonly Dictionary<(int corner, int region), int> junction = [];
        private readonly Dictionary<(int chain, int point), int> chainPoint = [];
        private readonly Dictionary<(int corner, int region), int> staircase = [];
        private readonly Dictionary<(int, int), (int, int)> parent = BuildPortalGroups(outlines);

        public Vector3 Position(int id) => positions[id];

        private static Dictionary<(int, int), (int, int)> BuildPortalGroups(Outlines outlines)
        {
            var parent = new Dictionary<(int, int), (int, int)>();
            (int, int) Find((int, int) x)
            {
                while (parent.TryGetValue(x, out var p) && p != x)
                    x = p;
                return x;
            }
            foreach (var c in outlines.Chains.Where(c => c.Kind == BoundaryKind.Portal))
                foreach (var corner in new[] { c.StartCorner, c.EndCorner })
                {
                    var (a, b) = (Find((corner, c.Region)), Find((corner, c.OtherRegion)));
                    if (a != b)
                        parent[b] = a;
                }
            return parent;
        }

        private (int, int) Group(int corner, int region)
        {
            var x = (corner, region);
            while (parent.TryGetValue(x, out var p) && p != x)
                x = p;
            return x;
        }

        private int Junction(int corner, int region, float guessHeight)
        {
            var key = Group(corner, region);
            if (junction.TryGetValue(key, out var id))
                return id;
            id = Add(ChainGeometry.Corner(grid, corner), guessHeight);
            junction[key] = id;
            return id;
        }

        private int Add(Vector2 p, float guessHeight)
        {
            var y = body.HighestSupport(new(p.X, guessHeight, p.Y), bodyParams.StepHeight, out var h) ? h : guessHeight;
            positions.Add(new(p.X, y, p.Y));
            return positions.Count - 1;
        }

        public int[] Loop(ChainRef[] loop, int region, Detail detail, Dictionary<(int, int), BoundaryKind> constrainedKind)
        {
            var ids = new List<int>();
            var kinds = new List<BoundaryKind>();
            foreach (var r in loop)
            {
                var chain = outlines.Chains[r.Chain];
                var sequence = ChainVertices(r.Chain, chain, region, detail);
                if (r.Reversed)
                {
                    var end = Junction(chain.EndCorner, region, Guess(chain, ^1));
                    sequence.RemoveAt(0);
                    sequence.Reverse();
                    sequence.Insert(0, end);
                }
                foreach (var v in sequence)
                {
                    if (ids.Count > 0 && ids[^1] == v)
                        continue;
                    ids.Add(v);
                    kinds.Add(chain.Kind);
                }
            }
            while (ids.Count > 1 && ids[0] == ids[^1])
            {
                ids.RemoveAt(ids.Count - 1);
                kinds.RemoveAt(kinds.Count - 1);
            }
            for (var i = 0; i < ids.Count; i++)
            {
                var (a, b) = (ids[i], ids[(i + 1) % ids.Count]);
                constrainedKind[(Math.Min(a, b), Math.Max(a, b))] = kinds[i];
            }
            return [.. ids];
        }

        private float Guess(Chain chain, Index edge) => grid.Height[chain.Edges[edge].Sample];

        private List<int> ChainVertices(int chainIndex, Chain chain, int region, Detail detail)
        {
            var owner = chain.Region;
            var list = new List<int> { Junction(chain.StartCorner, owner == region ? region : owner, Guess(chain, 0)) };
            if (detail == Detail.Staircase)
            {
                foreach (var e in chain.Edges.Take(chain.Edges.Length - 1))
                {
                    var corner = EndCorner(e);
                    var key = (corner, chain.Region);
                    if (!staircase.TryGetValue(key, out var id))
                        staircase[key] = id = Add(ChainGeometry.Corner(grid, corner), grid.Height[e.Sample]);
                    list.Add(id);
                }
                return list;
            }
            var cp = chainPoints[chainIndex];
            IEnumerable<int> indices = detail == Detail.Simplified ? cp.Kept : Enumerable.Range(0, cp.Points.Count);
            foreach (var k in indices)
            {
                if (!chainPoint.TryGetValue((chainIndex, k), out var id))
                {
                    positions.Add(cp.Points[k]);
                    chainPoint[(chainIndex, k)] = id = positions.Count - 1;
                }
                list.Add(id);
            }
            return list;
        }

        private int EndCorner(BoundaryEdge e)
        {
            var c = grid.SampleColumn[e.Sample];
            var (i, j) = (c % grid.Size, c / grid.Size);
            (int ei, int ej) = e.Dir switch { 0 => (1, 1), 1 => (0, 0), 2 => (0, 1), _ => (1, 0) };
            return (j + ej) * (grid.Size + 1) + i + ei;
        }

        public NavTile ToTile(int tileId, List<int[]> polygons, List<int> polyRegions, Connectivity conn,
            Dictionary<(int, int), BoundaryKind> constrainedKind)
        {
            var remap = new Dictionary<int, int>();
            var x = new List<float>();
            var z = new List<float>();
            var y = new List<float>();
            var polyStart = new List<int> { 0 };
            var polyVerts = new List<int>();
            foreach (var poly in polygons)
            {
                foreach (var v in poly)
                {
                    if (!remap.TryGetValue(v, out var nv))
                    {
                        remap[v] = nv = x.Count;
                        x.Add(positions[v].X);
                        z.Add(positions[v].Z);
                        y.Add(positions[v].Y);
                    }
                    polyVerts.Add(nv);
                }
                polyStart.Add(polyVerts.Count);
            }

            var kinds = new EdgeKind[polyVerts.Count];
            var data = new int[polyVerts.Count];
            var directed = new Dictionary<(int, int), int>();
            for (var p = 0; p < polygons.Count; p++)
                for (var i = polyStart[p]; i < polyStart[p + 1]; i++)
                    directed[(polyVerts[i], polyVerts[i + 1 < polyStart[p + 1] ? i + 1 : polyStart[p]])] = p;
            for (var p = 0; p < polygons.Count; p++)
                for (var i = polyStart[p]; i < polyStart[p + 1]; i++)
                {
                    var (a, b) = (polyVerts[i], polyVerts[i + 1 < polyStart[p + 1] ? i + 1 : polyStart[p]]);
                    if (directed.TryGetValue((b, a), out var neighbour))
                    {
                        kinds[i] = EdgeKind.Internal;
                        data[i] = neighbour;
                        continue;
                    }
                    var (oa, ob) = (polygons[p][i - polyStart[p]], polygons[p][(i - polyStart[p] + 1) % polygons[p].Length]);
                    kinds[i] = constrainedKind.TryGetValue((Math.Min(oa, ob), Math.Max(oa, ob)), out var kind) ? kind switch
                    {
                        BoundaryKind.Seam => EdgeKind.Seam,
                        BoundaryKind.Wall => EdgeKind.Wall,
                        BoundaryKind.Ledge => EdgeKind.Ledge,
                        BoundaryKind.StepUp => EdgeKind.StepUp,
                        _ => EdgeKind.Obstacle,
                    } : EdgeKind.Obstacle;
                }
            var tile = new NavTile(tileId, [.. x], [.. z], [.. y], [.. polyStart], [.. polyVerts], kinds, data);
            var rasters = new DetailRaster[polygons.Count];
            var heights = new List<ushort>();
            for (var p = 0; p < polygons.Count; p++)
            {
                rasters[p] = new DetailRaster(-1, 0, 0, 0, 0, 0);
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                for (var v = tile.PolyStart[p]; v < tile.PolyStart[p + 1]; v++)
                {
                    var id = tile.PolyVerts[v];
                    minX = MathF.Min(minX, tile.X[id]); maxX = MathF.Max(maxX, tile.X[id]);
                    minZ = MathF.Min(minZ, tile.Z[id]); maxZ = MathF.Max(maxZ, tile.Z[id]);
                }
                var x0 = Math.Clamp((int)MathF.Floor((minX - grid.MinX) / grid.Spacing), 0, grid.Size - 1);
                var x1 = Math.Clamp((int)MathF.Floor((maxX - grid.MinX) / grid.Spacing), 0, grid.Size - 1);
                var z0 = Math.Clamp((int)MathF.Floor((minZ - grid.MinZ) / grid.Spacing), 0, grid.Size - 1);
                var z1 = Math.Clamp((int)MathF.Floor((maxZ - grid.MinZ) / grid.Spacing), 0, grid.Size - 1);
                var needsDetail = false;
                for (var j = z0; j <= z1 && !needsDetail; j++)
                    for (var i = x0; i <= x1 && !needsDetail; i++)
                    {
                        var c = j * grid.Size + i;
                        for (var s = grid.ColumnStart[c]; s < grid.ColumnStart[c + 1]; s++)
                        {
                            if (conn.Region[s] != polyRegions[p]) continue;
                            var pos = grid.Position(s);
                            if (PointLocator.Contains(tile, p, pos.X, pos.Z) &&
                                MathF.Abs(PointLocator.FanHeight(tile, p, pos.X, pos.Z) - grid.Height[s]) > 0.1f)
                            {
                                needsDetail = true;
                                break;
                            }
                        }
                    }
                if (!needsDetail) continue;
                var nx = x1 - x0 + 1;
                float min = float.MaxValue, max = float.MinValue;
                for (var j = z0; j <= z1; j++)
                    for (var i = x0; i <= x1; i++)
                    {
                        var c = j * grid.Size + i;
                        for (var s = grid.ColumnStart[c]; s < grid.ColumnStart[c + 1]; s++)
                            if (conn.Region[s] == polyRegions[p])
                            {
                                min = MathF.Min(min, grid.Height[s]);
                                max = MathF.Max(max, grid.Height[s]);
                                break;
                            }
                    }
                if (min == float.MaxValue) min = max = 0;
                var step = DetailHeightStep(min, max);
                rasters[p] = new DetailRaster(heights.Count, grid.CellX(x0), grid.CellZ(z0), grid.Spacing, nx, z1 - z0 + 1, min, step);
                for (var j = z0; j <= z1; j++)
                    for (var i = x0; i <= x1; i++)
                    {
                        var h = float.NaN;
                        var c = j * grid.Size + i;
                        for (var s = grid.ColumnStart[c]; s < grid.ColumnStart[c + 1]; s++)
                            if (conn.Region[s] == polyRegions[p]) { h = grid.Height[s]; break; }
                        heights.Add(EncodeDetailHeight(h, min, step));
                    }
            }
            return heights.Count == 0 ? tile : new NavTile(tileId, tile.X, tile.Z, tile.Y, tile.PolyStart, tile.PolyVerts,
                kinds, data, rasters, [.. heights]);
        }
    }
}
