using System.Numerics;
using MappingTheRealm.Ground.Build;

namespace MappingTheRealm.Ground;

public sealed class AvoidCut
{
    public const int Sides = 16;
    private const double Snap = 1e-3;
    private const double MinArea = 1e-3;
    private const float Speck = 0.01f;
    private const int CutLabel = 0;

    private readonly HashSet<long> cut;

    public NavWorld World { get; }
    public PointLocator Locator { get; }
    public int CutCount => cut.Count;

    private AvoidCut(NavWorld world, PointLocator locator, HashSet<long> cut) => (World, Locator, this.cut) = (world, locator, cut);

    public bool IsCut(long polyRef) => cut.Contains(polyRef);

    private readonly record struct Corner(double X, double Z, int Label);
    private readonly record struct LoopVertex(float X, float Z, float Y, int Label);

    public static AvoidCut? Create(NavWorld world, PointLocator locator, Vector2 center, float radius, double seamHeightTolerance) =>
        Create(world, locator, center, radius, seamHeightTolerance, out _);

    public static AvoidCut? Create(NavWorld world, PointLocator locator, Vector2 center, float radius, double seamHeightTolerance,
        out string? failure)
    {
        var ring = new Corner[Sides];
        var outer = radius / Math.Cos(Math.PI / Sides);
        for (var k = 0; k < Sides; k++)
        {
            var angle = 2 * Math.PI * k / Sides;
            ring[k] = new((float)(center.X + outer * Math.Cos(angle)), (float)(center.Y + outer * Math.Sin(angle)), k);
        }
        return Create(world, locator, ring, center, float.NegativeInfinity, float.PositiveInfinity, seamHeightTolerance, out failure);
    }

    public static AvoidCut? Create(NavWorld world, PointLocator locator, IReadOnlyList<Vector2> area, float minY, float maxY,
        double seamHeightTolerance, out string? failure)
    {
        var signedArea = 0.0;
        var center = Vector2.Zero;
        for (var k = 0; k < area.Count; k++)
        {
            var (a, b) = (area[k], area[(k + 1) % area.Count]);
            signedArea += (double)a.X * b.Y - (double)b.X * a.Y;
            center += a / area.Count;
        }
        var ring = new Corner[area.Count];
        for (var k = 0; k < area.Count; k++)
        {
            var p = area[signedArea >= 0 ? k : area.Count - 1 - k];
            ring[k] = new(p.X, p.Y, k);
        }
        return Create(world, locator, ring, center, minY, maxY, seamHeightTolerance, out failure);
    }

    private static AvoidCut? Create(NavWorld world, PointLocator locator, Corner[] ring, Vector2 center, float minY, float maxY,
        double seamHeightTolerance, out string? failure)
    {
        failure = null;
        float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
        foreach (var c in ring)
            (minX, maxX, minZ, maxZ) = (MathF.Min(minX, (float)c.X), MathF.Max(maxX, (float)c.X), MathF.Min(minZ, (float)c.Z), MathF.Max(maxZ, (float)c.Z));
        var firstId = -1;
        foreach (var tile in world.Tiles)
            firstId = Math.Min(firstId, tile.Id - 1);

        var touched = new List<(int Tile, int Poly, List<Corner> Overlap)>();
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var tile = world.Tiles[t];
            if (tile.PolyCount == 0 || tile.BoundsMax.X < minX || tile.BoundsMin.X > maxX || tile.BoundsMax.Z < minZ || tile.BoundsMin.Z > maxZ)
                continue;
            for (var p = 0; p < tile.PolyCount; p++)
            {
                float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
                for (var i = tile.PolyStart[p]; i < tile.PolyStart[p + 1]; i++)
                {
                    var v = tile.PolyVerts[i];
                    (x0, x1, z0, z1) = (MathF.Min(x0, tile.X[v]), MathF.Max(x1, tile.X[v]), MathF.Min(z0, tile.Z[v]), MathF.Max(z1, tile.Z[v]));
                }
                if (x1 < minX || x0 > maxX || z1 < minZ || z0 > maxZ || tile.PolyMaxY[p] < minY || tile.PolyMinY[p] > maxY)
                    continue;
                if (Clip(ring, tile, p) is { } overlap && Area(overlap) > MinArea)
                    touched.Add((t, p, overlap));
            }
        }
        var trimmed = new Dictionary<int, NarrowWalks?>();
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var tile = world.Tiles[t];
            if (tile.Walks is not { } walks || tile.BoundsMax.X < minX || tile.BoundsMin.X > maxX
                || tile.BoundsMax.Z < minZ || tile.BoundsMin.Z > maxZ) continue;
            var kept = new List<NarrowWalks.Edge>();
            foreach (var edge in walks.Edges)
                if (edge.From < edge.To && (Math.Max(edge.A.Y, edge.B.Y) < minY || Math.Min(edge.A.Y, edge.B.Y) > maxY
                    || !Crosses(edge.A, edge.B, ring)))
                    kept.Add(edge);
            if (kept.Count * 2 != walks.Edges.Length)
                trimmed[t] = kept.Count == 0 ? null : new NarrowWalks(tile.PolyCount, kept);
        }
        if (touched.Count == 0 && trimmed.Count == 0)
        {
            failure = "no polygon in the cut area";
            return null;
        }

        var tiles = new List<NavTile>(world.Tiles.Count + touched.Count);
        for (var t = 0; t < world.Tiles.Count; t++)
            tiles.Add(world.Tiles[t]);
        var cut = new HashSet<long>();
        foreach (var (t, p, _) in touched)
            cut.Add(PolyRef.Make(t, p));
        var current = (Tile: 0, Poly: 0);
        var restOf = new Dictionary<long, int>();
        try
        {
            foreach (var (t, p, overlap) in touched)
            {
                current = (t, p);
                if (Remainder(world.Tiles[t], PolyRef.Make(t, p), overlap, ring, locator, firstId - (tiles.Count - world.Tiles.Count)) is { } rest)
                {
                    restOf[PolyRef.Make(t, p)] = tiles.Count;
                    tiles.Add(rest);
                }
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            failure = $"tile {world.Tiles[current.Tile].Id} polygon {current.Poly}: {e.Message}";
            return null;
        }

        var targets = new SortedSet<int>();
        foreach (var (t, walks) in trimmed)
        {
            tiles[t] = tiles[t].WithTransfers(tiles[t].Transfers);
            tiles[t].Walks = walks;
            targets.Add(t);
        }
        for (var i = world.Tiles.Count; i < tiles.Count; i++)
            targets.Add(i);
        var byTile = new Dictionary<int, List<(int Poly, List<Corner> Overlap)>>();
        foreach (var (t, p, overlap) in touched)
        {
            if (!byTile.TryGetValue(t, out var list))
                byTile.Add(t, list = []);
            list.Add((p, overlap));
        }
        foreach (var (t, list) in byTile)
        {
            tiles[t] = Walled(tiles[t], t, list, cut, center);
            targets.Add(t);
            var seams = world.Seams[t];
            foreach (var (p, _) in list)
                for (var e = world.Tiles[t].PolyStart[p]; e < world.Tiles[t].PolyStart[p + 1]; e++)
                    for (var s = seams.Start[e]; s < seams.Start[e + 1]; s++)
                        if (seams.Neighbour[s] != PolyRef.None)
                            targets.Add(PolyRef.Tile(seams.Neighbour[s]));
        }
        Retarget(world, tiles, restOf);
        var sources = new SortedSet<int>(targets);
        foreach (var t in targets)
            if (t < world.Tiles.Count)
                foreach (var neighbour in world.Seams[t].Neighbour)
                    if (neighbour != PolyRef.None)
                        sources.Add(PolyRef.Tile(neighbour));

        int[] order = [.. targets];
        var linked = TileLinker.Link(tiles, order, [.. sources], seamHeightTolerance);
        var seamTables = new SeamPieces[tiles.Count];
        for (var t = 0; t < world.Tiles.Count; t++)
            seamTables[t] = world.Seams[t];
        for (var k = 0; k < order.Length; k++)
            seamTables[order[k]] = linked[k];
        var result = NavWorld.WithSeams([.. tiles], seamTables, world);
        return new(result, new PointLocator(result, locator), cut);
    }

    private static List<Corner>? Clip(Corner[] ring, NavTile tile, int poly)
    {
        var current = new List<Corner>(ring);
        var next = new List<Corner>(ring.Length + 8);
        var (s, e) = (tile.PolyStart[poly], tile.PolyStart[poly + 1]);
        for (var i = s; i < e && current.Count >= 3; i++)
        {
            int va = tile.PolyVerts[i], vb = tile.PolyVerts[i + 1 < e ? i + 1 : s];
            double ax = tile.X[va], az = tile.Z[va], ex = tile.X[vb] - ax, ez = tile.Z[vb] - az;
            next.Clear();
            for (var k = 0; k < current.Count; k++)
            {
                var c = current[k];
                var d = current[k + 1 < current.Count ? k + 1 : 0];
                var sc = ex * (c.Z - az) - ez * (c.X - ax);
                var sd = ex * (d.Z - az) - ez * (d.X - ax);
                if (sc >= 0)
                    next.Add(c);
                if (sc >= 0 != sd >= 0)
                {
                    var u = sc / (sc - sd);
                    next.Add(new(c.X + (d.X - c.X) * u, c.Z + (d.Z - c.Z) * u, sc >= 0 ? -1 - (i - s) : c.Label));
                }
            }
            (current, next) = (next, current);
        }
        DropNear(current);
        return current.Count >= 3 ? current : null;
    }

    private static void DropNear<T>(List<T> loop, Func<T, (double X, double Z)> at)
    {
        for (var k = 0; k < loop.Count && loop.Count >= 3;)
        {
            var (a, b) = (at(loop[k]), at(loop[k + 1 < loop.Count ? k + 1 : 0]));
            if (Math.Abs(a.X - b.X) <= Snap && Math.Abs(a.Z - b.Z) <= Snap)
                loop.RemoveAt(k);
            else
                k++;
        }
    }

    private static void DropNear(List<Corner> loop) => DropNear(loop, static c => (c.X, c.Z));

    private static double Area<T>(List<T> loop, Func<T, (double X, double Z)> at)
    {
        var area = 0.0;
        for (var k = 0; k < loop.Count; k++)
        {
            var (a, b) = (at(loop[k]), at(loop[k + 1 < loop.Count ? k + 1 : 0]));
            area += a.X * b.Z - b.X * a.Z;
        }
        return area / 2;
    }

    private static double Area(List<Corner> loop) => Area(loop, static c => (c.X, c.Z));

    private static NavTile? Remainder(NavTile tile, long polyRef, List<Corner> overlap, Corner[] ring, PointLocator locator, int id)
    {
        var poly = PolyRef.Poly(polyRef);
        var (s, e) = (tile.PolyStart[poly], tile.PolyStart[poly + 1]);
        var n = e - s;
        LoopVertex Vertex(int j) => new(tile.X[tile.PolyVerts[s + j]], tile.Z[tile.PolyVerts[s + j]], tile.Y[tile.PolyVerts[s + j]], -1 - j);
        double Perimeter(Corner c)
        {
            var (best, bestD) = (0.0, double.MaxValue);
            for (var j = 0; j < n; j++)
            {
                var (a, b) = (Vertex(j), Vertex((j + 1) % n));
                double dx = b.X - a.X, dz = b.Z - a.Z, length = dx * dx + dz * dz;
                var u = length > 0 ? Math.Clamp(((c.X - a.X) * dx + (c.Z - a.Z) * dz) / length, 0, 1) : 0;
                double ex = a.X + dx * u - c.X, ez = a.Z + dz * u - c.Z;
                if (ex * ex + ez * ez < bestD)
                    (best, bestD) = (j + Math.Min(u, 1 - 1e-9), ex * ex + ez * ez);
            }
            return best;
        }
        LoopVertex OnEdge(Corner c, double at, int label)
        {
            var j = (int)at;
            var (a, b) = (Vertex(j), Vertex((j + 1) % n));
            return new((float)c.X, (float)c.Z, (float)(a.Y + (b.Y - a.Y) * (at - j)), label);
        }
        LoopVertex Inside(Corner c) => new((float)c.X, (float)c.Z, locator.HeightAt(polyRef, (float)c.X, (float)c.Z), CutLabel);

        var loops = new List<List<List<LoopVertex>>>();
        var touchesEdge = false;
        var crossesCut = false;
        foreach (var c in overlap)
            if (c.Label < 0) touchesEdge = true;
            else crossesCut = true;
        if (!crossesCut)
            return null;
        if (!touchesEdge)
        {
            var hull = new List<LoopVertex>(n);
            for (var j = 0; j < n; j++)
                hull.Add(Vertex(j));
            var hole = new List<LoopVertex>(ring.Length);
            for (var k = ring.Length - 1; k >= 0; k--)
                hole.Add(Inside(ring[k]));
            loops.Add([hull, hole]);
        }
        else
        {
            var m = overlap.Count;
            for (var k = 0; k < m; k++)
            {
                if (overlap[(k + m - 1) % m].Label >= 0 || overlap[k].Label < 0)
                    continue;
                var run = new List<Corner> { overlap[k] };
                var i = k;
                do
                {
                    i = (i + 1) % m;
                    run.Add(overlap[i]);
                } while (overlap[i].Label >= 0);
                var (atA, atB) = (Perimeter(run[0]), Perimeter(run[^1]));
                var span = atB - atA;
                if (span <= 0)
                    span += n;
                var piece = new List<LoopVertex> { OnEdge(run[0], atA, -1 - (int)atA) };
                for (var step = 1; step <= n; step++)
                {
                    var v = ((int)atA + step) % n;
                    var ahead = v - atA;
                    if (ahead <= 0)
                        ahead += n;
                    if (ahead >= span)
                        break;
                    piece.Add(Vertex(v));
                }
                piece.Add(OnEdge(run[^1], atB, CutLabel));
                for (var r = run.Count - 2; r >= 1; r--)
                    piece.Add(Inside(run[r]));
                loops.Add([piece]);
            }
        }

        var x = new List<float>();
        var z = new List<float>();
        var y = new List<float>();
        var index = new Dictionary<(float, float), int>();
        var labels = new Dictionary<(int, int), int>();
        var polygons = new List<int[]>();
        foreach (var region in loops)
        {
            var points = new List<Point2>();
            var ids = new List<int>();
            var cdtLoops = new List<IReadOnlyList<int>>();
            foreach (var loop in region)
            {
                DropNear(loop, static v => (v.X, v.Z));
                if (loop.Count < 3 || Math.Abs(Area(loop, static v => (v.X, v.Z))) <= MinArea)
                    continue;
                var local = new List<int>(loop.Count);
                foreach (var v in loop)
                {
                    if (!index.TryGetValue((v.X, v.Z), out var global))
                    {
                        index.Add((v.X, v.Z), global = x.Count);
                        x.Add(v.X);
                        z.Add(v.Z);
                        y.Add(v.Y);
                    }
                    local.Add(points.Count);
                    points.Add(new(v.X, v.Z));
                    ids.Add(global);
                }
                for (var k = 0; k < loop.Count; k++)
                {
                    var (a, b) = (ids[local[k]], ids[local[(k + 1) % loop.Count]]);
                    labels[(Math.Min(a, b), Math.Max(a, b))] = loop[k].Label;
                }
                cdtLoops.Add(local);
            }
            if (cdtLoops.Count == 0)
                continue;
            var triangulation = Cdt.Triangulate(points, cdtLoops);
            var projected = new (double X, double Z)[points.Count];
            for (var k = 0; k < points.Count; k++)
                projected[k] = (points[k].X, points[k].Z);
            foreach (var merged in ConvexMerge.Merge(projected, triangulation.Triangles, triangulation.IsConstrained))
            {
                for (var k = 0; k < merged.Length; k++)
                    merged[k] = ids[merged[k]];
                polygons.Add(merged);
            }
        }
        if (polygons.Count == 0)
            return null;

        var polyStart = new int[polygons.Count + 1];
        var polyVerts = new List<int>();
        var owner = new Dictionary<(int, int), int>();
        for (var p = 0; p < polygons.Count; p++)
        {
            for (var k = 0; k < polygons[p].Length; k++)
            {
                owner[(polygons[p][k], polygons[p][(k + 1) % polygons[p].Length])] = p;
                polyVerts.Add(polygons[p][k]);
            }
            polyStart[p + 1] = polyVerts.Count;
        }
        var kinds = new EdgeKind[polyVerts.Count];
        var data = new int[polyVerts.Count];
        for (var p = 0; p < polygons.Count; p++)
            for (var k = 0; k < polygons[p].Length; k++)
            {
                var (a, b) = (polygons[p][k], polygons[p][(k + 1) % polygons[p].Length]);
                var at = polyStart[p] + k;
                if (owner.TryGetValue((b, a), out var neighbour))
                    (kinds[at], data[at]) = (EdgeKind.Internal, neighbour);
                else if (labels.TryGetValue((Math.Min(a, b), Math.Max(a, b)), out var label) && label < 0)
                    kinds[at] = tile.EdgeKinds[s - 1 - label] is EdgeKind.Internal or EdgeKind.Seam ? EdgeKind.Seam : tile.EdgeKinds[s - 1 - label];
                else
                    kinds[at] = EdgeKind.Obstacle;
            }

        DetailRaster[]? rasters = null;
        ushort[]? heights = null;
        if (tile.DetailRasters.Length != 0 && tile.DetailRasters[poly].Offset >= 0)
        {
            var raster = tile.DetailRasters[poly];
            heights = tile.DetailHeights.AsSpan(raster.Offset, raster.Nx * raster.Nz).ToArray();
            rasters = new DetailRaster[polygons.Count];
            Array.Fill(rasters, raster with { Offset = 0 });
        }
        var rest = new NavTile(id, [.. x], [.. z], [.. y], polyStart, [.. polyVerts], kinds, data, rasters, heights);

        var own = tile.Transfers;
        var moved = new List<(int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly, Vector2 Direction,
            TransferKind Kind, float Cost, float FromRest)>();
        for (var i = own.PolyStart[poly]; i < own.PolyStart[poly + 1]; i++)
            for (var p = 0; p < rest.PolyCount; p++)
                if (PointLocator.Contains(rest, p, own.Takeoff[i].X, own.Takeoff[i].Z))
                {
                    moved.Add((p, own.Takeoff[i], own.Landing[i], own.LandingTile[i], own.LandingPoly[i], own.Direction[i], own.Kind[i],
                        own.Cost[i], own.Rest[i]));
                    break;
                }
        return moved.Count == 0 ? rest : rest.WithTransfers(TileTransfers.Group(rest.PolyCount, moved));
    }

    private static void Retarget(NavWorld world, List<NavTile> tiles, Dictionary<long, int> restOf)
    {
        if (restOf.Count == 0)
            return;
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var transfers = tiles[t].Transfers;
            var landingTiles = world.LandingTile[t];
            int[]? landingTile = null, landingPoly = null;
            for (var i = 0; i < transfers.Count; i++)
            {
                if (landingTiles[i] < 0 || !restOf.TryGetValue(PolyRef.Make(landingTiles[i], transfers.LandingPoly[i]), out var r) ||
                    PolygonAt(tiles[r], transfers.Landing[i]) is not (>= 0 and var poly))
                    continue;
                landingTile ??= (int[])transfers.LandingTile.Clone();
                landingPoly ??= (int[])transfers.LandingPoly.Clone();
                (landingTile[i], landingPoly[i]) = (tiles[r].Id, poly);
            }
            if (landingTile is not null)
                tiles[t] = tiles[t].WithTransfers(new TileTransfers(transfers.PolyStart, transfers.Takeoff, transfers.Landing, landingTile,
                    landingPoly!, transfers.Direction, transfers.Kind, transfers.Cost, transfers.Rest));
        }
    }

    private static int PolygonAt(NavTile tile, Vector3 point)
    {
        for (var p = 0; p < tile.PolyCount; p++)
        {
            int start = tile.PolyStart[p], end = tile.PolyStart[p + 1];
            bool left = false, right = false;
            for (var i = start; i < end; i++)
            {
                int a = tile.PolyVerts[i], b = tile.PolyVerts[i + 1 < end ? i + 1 : start];
                double ex = tile.X[b] - tile.X[a], ez = tile.Z[b] - tile.Z[a];
                var cross = (ex * (point.Z - tile.Z[a]) - ez * (point.X - tile.X[a])) / Math.Max(Math.Sqrt(ex * ex + ez * ez), 1e-9);
                left |= cross > 1e-3;
                right |= cross < -1e-3;
            }
            if (!(left && right))
                return p;
        }
        return -1;
    }

    private static bool Crosses(Vector3 a, Vector3 b, Corner[] ring)
    {
        double lo = 0, hi = 1;
        for (var i = 0; i < ring.Length; i++)
        {
            var p = ring[i];
            var q = ring[(i + 1) % ring.Length];
            double Side(Vector3 v) => (q.X - p.X) * (v.Z - p.Z) - (q.Z - p.Z) * (v.X - p.X);
            var u = Side(a);
            var v = Side(b);
            if (u < 0 && v < 0) return false;
            if (u < 0) lo = Math.Max(lo, u / (u - v));
            if (v < 0) hi = Math.Min(hi, u / (u - v));
            if (lo > hi) return false;
        }
        return true;
    }

    private static NavTile Walled(NavTile tile, int tileIndex, List<(int Poly, List<Corner> Overlap)> cutPolys, HashSet<long> cut,
        Vector2 center)
    {
        var extra = 0;
        foreach (var (p, _) in cutPolys)
            extra += tile.EdgeCount(p);
        var x = new float[tile.VertexCount + extra];
        var z = new float[x.Length];
        var y = new float[x.Length];
        tile.X.CopyTo(x, 0);
        tile.Z.CopyTo(z, 0);
        tile.Y.CopyTo(y, 0);
        var polyVerts = (int[])tile.PolyVerts.Clone();
        var kinds = (EdgeKind[])tile.EdgeKinds.Clone();
        var data = (int[])tile.EdgeData.Clone();
        var next = tile.VertexCount;
        foreach (var (p, _) in cutPolys)
        {
            var count = tile.EdgeCount(p);
            for (var k = 0; k < count; k++)
            {
                var angle = 2 * Math.PI * k / count;
                (x[next], z[next], y[next]) = ((float)(center.X + Speck * Math.Cos(angle)), (float)(center.Y + Speck * Math.Sin(angle)), tile.PolyMinY[p]);
                polyVerts[tile.PolyStart[p] + k] = next++;
                (kinds[tile.PolyStart[p] + k], data[tile.PolyStart[p] + k]) = (EdgeKind.Obstacle, 0);
            }
        }
        for (var p = 0; p < tile.PolyCount; p++)
        {
            if (cut.Contains(PolyRef.Make(tileIndex, p)))
                continue;
            for (var i = tile.PolyStart[p]; i < tile.PolyStart[p + 1]; i++)
                if (kinds[i] == EdgeKind.Internal && cut.Contains(PolyRef.Make(tileIndex, data[i])))
                    (kinds[i], data[i]) = (EdgeKind.Seam, 0);
        }
        var kept = tile.Walks?.Edges.Where(e => e.From < e.To && !cut.Contains(PolyRef.Make(tileIndex, e.From))
            && !cut.Contains(PolyRef.Make(tileIndex, e.To))).ToList();
        return new NavTile(tile.Id, x, z, y, tile.PolyStart, polyVerts, kinds, data, tile.DetailRasters, tile.DetailHeights)
            { Transfers = tile.Transfers, Walks = kept is { Count: > 0 } ? new NarrowWalks(tile.PolyCount, kept) : null };
    }
}
