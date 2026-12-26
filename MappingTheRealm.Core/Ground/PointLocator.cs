using System.Numerics;

namespace MappingTheRealm.Ground;

public sealed class PointLocator
{
    private const float CellSize = 4f;
    private const double Eps = 1e-6;

    private readonly struct CellEntry(int polygon, int preceding)
    {
        private readonly int packed = (polygon << 2) | preceding;
        public int Polygon => packed >>> 2;
        public bool Repeats(int query) => (packed & query) != 0;
        public static int Preceding(int x, int z, int firstX, int firstZ)
            => (x > firstX ? 1 : 0) | (z > firstZ ? 2 : 0);
    }

    private sealed class TileGrid
    {
        public float MinX, MinZ;
        public int Nx, Nz;
        public int[] CellStart = [];
        public CellEntry[] CellPolys = [];
        public float[] PolyBounds = [];

        public (int X0, int X1, int Z0, int Z1) CellRange(float x0, float x1, float z0, float z1) => (
            Math.Clamp((int)MathF.Floor((x0 - MinX) / CellSize), 0, Nx - 1),
            Math.Clamp((int)MathF.Floor((x1 - MinX) / CellSize), 0, Nx - 1),
            Math.Clamp((int)MathF.Floor((z0 - MinZ) / CellSize), 0, Nz - 1),
            Math.Clamp((int)MathF.Floor((z1 - MinZ) / CellSize), 0, Nz - 1));
    }

    private readonly NavTile[] tiles;
    private readonly TileGrid[] grids;

    public (float MinX, float MaxX, float MinZ, float MaxZ) PolygonBounds(int tile, int polygon)
    {
        var bounds = grids[tile].PolyBounds;
        var i = polygon * 4;
        return (bounds[i], bounds[i + 1], bounds[i + 2], bounds[i + 3]);
    }

    public PointLocator(NavWorld world, PointLocator? previous = null)
    {
        tiles = world.TileArray;
        grids = new TileGrid[tiles.Length];
        for (var i = 0; i < tiles.Length; i++)
            grids[i] = previous != null && i < previous.tiles.Length && previous.tiles[i].SharesGeometry(tiles[i])
                ? previous.grids[i] : Build(tiles[i]);
    }

    private static TileGrid Build(NavTile t)
    {
        var bounds = new float[t.PolyCount * 4];
        float minX = float.MaxValue, minZ = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue;
        for (var p = 0; p < t.PolyCount; p++)
        {
            float x0 = float.MaxValue, x1 = float.MinValue, z0 = float.MaxValue, z1 = float.MinValue;
            for (var i = t.PolyStart[p]; i < t.PolyStart[p + 1]; i++)
            {
                var v = t.PolyVerts[i];
                x0 = MathF.Min(x0, t.X[v]); x1 = MathF.Max(x1, t.X[v]);
                z0 = MathF.Min(z0, t.Z[v]); z1 = MathF.Max(z1, t.Z[v]);
            }
            (bounds[p * 4], bounds[p * 4 + 1], bounds[p * 4 + 2], bounds[p * 4 + 3]) = (x0, x1, z0, z1);
            minX = MathF.Min(minX, x0); maxX = MathF.Max(maxX, x1);
            minZ = MathF.Min(minZ, z0); maxZ = MathF.Max(maxZ, z1);
        }
        var nx = Math.Max(1, (int)MathF.Ceiling((maxX - minX) / CellSize));
        var nz = Math.Max(1, (int)MathF.Ceiling((maxZ - minZ) / CellSize));
        var g = new TileGrid { MinX = minX, MinZ = minZ, Nx = nx, Nz = nz, PolyBounds = bounds, CellStart = new int[nx * nz + 1] };

        int[]? fill = null;
        for (var pass = 0; pass < 2; pass++)
        {
            for (var p = 0; p < t.PolyCount; p++)
            {
                var (x0, x1, z0, z1) = g.CellRange(bounds[p * 4], bounds[p * 4 + 1], bounds[p * 4 + 2], bounds[p * 4 + 3]);
                for (var cz = z0; cz <= z1; cz++)
                    for (var cx = x0; cx <= x1; cx++)
                    {
                        var c = cz * nx + cx;
                        if (fill == null) g.CellStart[c + 1]++;
                        else g.CellPolys[fill[c]++] = new(p, CellEntry.Preceding(cx, cz, x0, z0));
                    }
            }
            if (fill != null) break;
            for (var c = 0; c < nx * nz; c++) g.CellStart[c + 1] += g.CellStart[c];
            g.CellPolys = new CellEntry[g.CellStart[^1]];
            fill = (int[])g.CellStart.Clone();
        }
        return g;
    }

    public long Locate(Vector3 p, float maxDy = 2f) => Locate(p, maxDy, null);

    public long Locate(Vector3 p, float maxDy, Func<long, bool>? accept)
    {
        var best = PolyRef.None;
        var bestH = 0f;
        for (var ti = 0; ti < grids.Length; ti++)
        {
            var g = grids[ti];
            if (p.X < g.MinX - Eps || p.Z < g.MinZ - Eps) continue;
            var cx = (int)MathF.Floor((p.X - g.MinX) / CellSize);
            var cz = (int)MathF.Floor((p.Z - g.MinZ) / CellSize);
            if (cx > g.Nx || cz > g.Nz) continue;
            var c = Math.Clamp(cz, 0, g.Nz - 1) * g.Nx + Math.Clamp(cx, 0, g.Nx - 1);
            for (var k = g.CellStart[c]; k < g.CellStart[c + 1]; k++)
            {
                var poly = g.CellPolys[k].Polygon;
                if (!Contains(tiles[ti], poly, p.X, p.Z)) continue;
                var h = Height(tiles[ti], poly, p.X, p.Z);
                if (MathF.Abs(h - p.Y) > maxDy || accept != null && !accept(PolyRef.Make(ti, poly))) continue;
                if (best == PolyRef.None || Better(h, bestH, p.Y))
                {
                    best = PolyRef.Make(ti, poly);
                    bestH = h;
                }
            }
        }
        return best;
    }

    private static bool Better(float h, float bestH, float y)
    {
        if (MathF.Abs(h - bestH) <= 0.1f)
            return h <= y + 0.5f && bestH > y + 0.5f;
        return MathF.Abs(h - y) < MathF.Abs(bestH - y);
    }

    public float HeightAt(long polyRef, float x, float z) => Height(tiles[PolyRef.Tile(polyRef)], PolyRef.Poly(polyRef), x, z);

    public bool Nearest(Vector3 p, Vector2 halfExtentXZ, float halfExtentY, out long polyRef, out Vector3 point) =>
        Nearest(p, halfExtentXZ, halfExtentY, null, out polyRef, out point);

    public bool Nearest(Vector3 p, Vector2 halfExtentXZ, float halfExtentY, Func<long, bool>? accept, out long polyRef, out Vector3 point)
        => NearestCore(p, halfExtentXZ, halfExtentY, accept, accept == null, out polyRef, out point);

    internal bool NearestCore(Vector3 p, Vector2 halfExtentXZ, float halfExtentY, Func<long, bool>? accept,
        bool unique, out long polyRef, out Vector3 point)
    {
        polyRef = PolyRef.None;
        point = default;
        var bestD = float.MaxValue;
        float qx0 = p.X - halfExtentXZ.X, qx1 = p.X + halfExtentXZ.X, qz0 = p.Z - halfExtentXZ.Y, qz1 = p.Z + halfExtentXZ.Y;
        for (var ti = 0; ti < grids.Length; ti++)
        {
            var g = grids[ti];
            var t = tiles[ti];
            if (qx1 < g.MinX || qz1 < g.MinZ || qx0 > g.MinX + g.Nx * CellSize || qz0 > g.MinZ + g.Nz * CellSize) continue;
            var (x0, x1, z0, z1) = g.CellRange(qx0, qx1, qz0, qz1);
            for (var cz = z0; cz <= z1; cz++)
                for (var cx = x0; cx <= x1; cx++)
                {
                    var c = cz * g.Nx + cx;
                    int preceding = unique ? CellEntry.Preceding(cx, cz, x0, z0) : 0;
                    for (var k = g.CellStart[c]; k < g.CellStart[c + 1]; k++)
                    {
                        var entry = g.CellPolys[k];
                        if (entry.Repeats(preceding)) continue;
                        var poly = entry.Polygon;
                        var b = poly * 4;
                        if (g.PolyBounds[b] > qx1 || g.PolyBounds[b + 1] < qx0 || g.PolyBounds[b + 2] > qz1 || g.PolyBounds[b + 3] < qz0
                            || t.PolyMinY[poly] > p.Y + halfExtentY || t.PolyMaxY[poly] < p.Y - halfExtentY
                            || accept != null && !accept(PolyRef.Make(ti, poly))) continue;
                        var d = Closest(t, poly, p, out var q);
                        if (d < bestD)
                        {
                            (bestD, polyRef, point) = (d, PolyRef.Make(ti, poly), q);
                            if (d == 0 && unique) return true;
                        }
                    }
                }
        }
        return polyRef != PolyRef.None;
    }

    public void Within(Vector3 p, float radius, float halfExtentY, List<(long Poly, Vector3 Point)> into)
    {
        var collector = new CollectPoints(into);
        VisitWithin(p, radius, halfExtentY, ref collector);
    }

    internal bool AtLedge(Vector3 point)
    {
        var probe = new BoundaryProbe(tiles, new(point.X, point.Z), 0.01f, 0);
        VisitWithin(point, 0.1f, 0.1f, ref probe);
        return probe.Found;
    }

    internal bool ClearForTurn(Vector3 point)
    {
        var probe = new BoundaryProbe(tiles, new(point.X, point.Z), .75f * .75f, .16f * .16f);
        VisitWithin(point, .75f, .6f, ref probe);
        return !probe.Found;
    }

    private struct BoundaryProbe(NavTile[] tiles, Vector2 position, float ledgeSquared, float wallSquared) : IPointVisitor
    {
        public bool Found;
        public readonly bool Accept(long poly) => true;
        public bool Visit(long poly, Vector3 point, float distanceSquared)
        {
            var tile = tiles[PolyRef.Tile(poly)];
            int p = PolyRef.Poly(poly);
            for (var e = 0; e < tile.EdgeCount(p); e++)
            {
                var kind = tile.EdgeKinds[tile.PolyStart[p] + e];
                var limit = kind == EdgeKind.Ledge ? ledgeSquared : wallSquared;
                if (kind == EdgeKind.Internal || limit == 0) continue;
                var a = tile.VertexOf(p, e);
                var b = tile.VertexOf(p, e + 1);
                var start = new Vector2(tile.X[a], tile.Z[a]);
                var delta = new Vector2(tile.X[b], tile.Z[b]) - start;
                var t = Math.Clamp(Vector2.Dot(position - start, delta) / MathF.Max(1e-10f, delta.LengthSquared()), 0, 1);
                if (Vector2.DistanceSquared(position, start + t * delta) <= limit)
                    return Found = true;
            }
            return false;
        }
    }

    internal interface IPointVisitor
    {
        bool Accept(long poly);
        bool Visit(long poly, Vector3 point, float distanceSquared);
    }

    private readonly struct CollectPoints(List<(long Poly, Vector3 Point)> points) : IPointVisitor
    {
        public bool Accept(long poly) => true;

        public bool Visit(long poly, Vector3 point, float distanceSquared)
        {
            points.Add((poly, point));
            return false;
        }
    }

    internal void VisitWithin<T>(Vector3 p, float radius, float halfExtentY, ref T visitor) where T : struct, IPointVisitor
    {
        float qx0 = p.X - radius, qx1 = p.X + radius, qz0 = p.Z - radius, qz1 = p.Z + radius;
        for (var ti = 0; ti < grids.Length; ti++)
        {
            var g = grids[ti];
            var t = tiles[ti];
            if (qx1 < g.MinX || qz1 < g.MinZ || qx0 > g.MinX + g.Nx * CellSize || qz0 > g.MinZ + g.Nz * CellSize) continue;
            var (x0, x1, z0, z1) = g.CellRange(qx0, qx1, qz0, qz1);
            for (var cz = z0; cz <= z1; cz++)
                for (var cx = x0; cx <= x1; cx++)
                {
                    var c = cz * g.Nx + cx;
                    int preceding = CellEntry.Preceding(cx, cz, x0, z0);
                    for (var k = g.CellStart[c]; k < g.CellStart[c + 1]; k++)
                    {
                        var entry = g.CellPolys[k];
                        if (entry.Repeats(preceding)) continue;
                        var poly = entry.Polygon;
                        var b = poly * 4;
                        if (g.PolyBounds[b] > qx1 || g.PolyBounds[b + 1] < qx0 || g.PolyBounds[b + 2] > qz1 || g.PolyBounds[b + 3] < qz0
                            || t.PolyMinY[poly] > p.Y + halfExtentY || t.PolyMaxY[poly] < p.Y - halfExtentY) continue;
                        long id = PolyRef.Make(ti, poly);
                        if (!visitor.Accept(id)) continue;
                        float distance = Closest(t, poly, p, out var q);
                        if (distance <= radius * radius && visitor.Visit(id, q, distance))
                            return;
                    }
                }
        }
    }

    public void Floors(Vector3 p, float halfExtentXZ, List<(long Poly, Vector3 Point)> into)
        => Floors(p, halfExtentXZ, into, null);

    internal void Floors(Vector3 p, float halfExtentXZ, List<(long Poly, Vector3 Point)> into, Func<long, bool>? accept)
    {
        float qx0 = p.X - halfExtentXZ, qx1 = p.X + halfExtentXZ, qz0 = p.Z - halfExtentXZ, qz1 = p.Z + halfExtentXZ;
        for (var ti = 0; ti < grids.Length; ti++)
        {
            var g = grids[ti];
            var t = tiles[ti];
            if (qx1 < g.MinX || qz1 < g.MinZ || qx0 > g.MinX + g.Nx * CellSize || qz0 > g.MinZ + g.Nz * CellSize) continue;
            var (x0, x1, z0, z1) = g.CellRange(qx0, qx1, qz0, qz1);
            for (var cz = z0; cz <= z1; cz++)
                for (var cx = x0; cx <= x1; cx++)
                {
                    var c = cz * g.Nx + cx;
                    int preceding = CellEntry.Preceding(cx, cz, x0, z0);
                    for (var k = g.CellStart[c]; k < g.CellStart[c + 1]; k++)
                    {
                        var entry = g.CellPolys[k];
                        if (entry.Repeats(preceding)) continue;
                        var poly = entry.Polygon;
                        var b = poly * 4;
                        if (g.PolyBounds[b] > qx1 || g.PolyBounds[b + 1] < qx0 || g.PolyBounds[b + 2] > qz1 || g.PolyBounds[b + 3] < qz0
                            || t.PolyMinY[poly] > p.Y || (accept != null && !accept(PolyRef.Make(ti, poly)))) continue;
                        var q = Contains(t, poly, p.X, p.Z) ? new Vector2(p.X, p.Z) : NearestOnBoundary(t, poly, new(p.X, p.Z));
                        var floor = new Vector3(q.X, Height(t, poly, q.X, q.Y), q.Y);
                        if (floor.Y <= p.Y)
                            into.Add((PolyRef.Make(ti, poly), floor));
                    }
                }
        }
    }

    public float[] SampleFloors(Vector2 origin, int size, float cell, float height, CancellationToken cancel = default)
    {
        var floors = new float[size * size];
        Array.Fill(floors, float.NaN);
        var end = origin + new Vector2(size * cell);
        for (var ti = 0; ti < grids.Length; ti++)
        {
            cancel.ThrowIfCancellationRequested();
            var g = grids[ti];
            var t = tiles[ti];
            if (end.X < g.MinX || end.Y < g.MinZ || origin.X > g.MinX + g.Nx * CellSize || origin.Y > g.MinZ + g.Nz * CellSize) continue;
            for (var poly = 0; poly < t.PolyCount; poly++)
            {
                var b = poly * 4;
                var x0 = Math.Max(0, (int)MathF.Floor((g.PolyBounds[b] - origin.X) / cell - 0.5f));
                var x1 = Math.Min(size - 1, (int)MathF.Ceiling((g.PolyBounds[b + 1] - origin.X) / cell - 0.5f));
                var z0 = Math.Max(0, (int)MathF.Floor((g.PolyBounds[b + 2] - origin.Y) / cell - 0.5f));
                var z1 = Math.Min(size - 1, (int)MathF.Ceiling((g.PolyBounds[b + 3] - origin.Y) / cell - 0.5f));
                for (var z = z0; z <= z1; z++)
                    for (var x = x0; x <= x1; x++)
                    {
                        var (px, pz) = (origin.X + (x + 0.5f) * cell, origin.Y + (z + 0.5f) * cell);
                        if (!Contains(t, poly, px, pz)) continue;
                        var h = Height(t, poly, px, pz);
                        ref var floor = ref floors[z * size + x];
                        if (float.IsNaN(floor) || MathF.Abs(h - height) < MathF.Abs(floor - height))
                            floor = h;
                    }
            }
        }
        return floors;
    }

    private static Vector2 NearestOnBoundary(NavTile t, int poly, Vector2 p)
    {
        var (s, e) = (t.PolyStart[poly], t.PolyStart[poly + 1]);
        var (best, bestD) = (p, float.MaxValue);
        for (var i = s; i < e; i++)
        {
            int va = t.PolyVerts[i], vb = t.PolyVerts[i + 1 < e ? i + 1 : s];
            Vector2 a = new(t.X[va], t.Z[va]), d = new Vector2(t.X[vb], t.Z[vb]) - a;
            var u = d.LengthSquared() > 0 ? Math.Clamp(Vector2.Dot(p - a, d) / d.LengthSquared(), 0, 1) : 0;
            var q = a + d * u;
            var distance = Vector2.DistanceSquared(p, q);
            if (distance < bestD)
                (best, bestD) = (q, distance);
        }
        return best;
    }

    private static float Closest(NavTile t, int poly, Vector3 p, out Vector3 point)
    {
        var bestD = float.MaxValue;
        point = default;
        var s = t.PolyStart[poly];
        var a = Vertex(t, t.PolyVerts[s]);
        for (var i = s + 1; i + 1 < t.PolyStart[poly + 1]; i++)
        {
            var q = Geometry.Primitives.ClosestPointOnTriangle(p, a, Vertex(t, t.PolyVerts[i]), Vertex(t, t.PolyVerts[i + 1]));
            q.Y = Height(t, poly, q.X, q.Z);
            var d = Vector3.DistanceSquared(p, q);
            if (d < bestD)
                (bestD, point) = (d, q);
        }
        return bestD;
    }

    private static Vector3 Vertex(NavTile t, int v) => new(t.X[v], t.Y[v], t.Z[v]);

    internal static bool Contains(NavTile t, int poly, float px, float pz)
    {
        var (s, e) = (t.PolyStart[poly], t.PolyStart[poly + 1]);
        for (var i = s; i < e; i++)
        {
            var a = t.PolyVerts[i];
            var b = t.PolyVerts[i + 1 < e ? i + 1 : s];
            double ex = t.X[b] - t.X[a], ez = t.Z[b] - t.Z[a];
            var cross = ex * ((double)pz - t.Z[a]) - ez * ((double)px - t.X[a]);
            if (cross < -Eps * Math.Sqrt(ex * ex + ez * ez)) return false;
        }
        return true;
    }

    internal static float Height(NavTile t, int poly, float px, float pz)
    {
        if (t.DetailRasters.Length != 0)
        {
            var raster = t.DetailRasters[poly];
            if (raster.Offset >= 0)
            {
                var ix = (int)MathF.Floor((px - raster.OriginX) / raster.Spacing + 0.5f);
                var iz = (int)MathF.Floor((pz - raster.OriginZ) / raster.Spacing + 0.5f);
                if ((uint)ix < (uint)raster.Nx && (uint)iz < (uint)raster.Nz)
                {
                    var h = t.DetailHeight(poly, raster.Offset + iz * raster.Nx + ix);
                    if (!float.IsNaN(h)) return h;
                }
            }
        }
        return FanHeight(t, poly, px, pz);
    }

    internal static float FanHeight(NavTile t, int poly, float px, float pz)
    {
        var s = t.PolyStart[poly];
        var e = t.PolyStart[poly + 1];
        int a = t.PolyVerts[s], bestB = t.PolyVerts[s + 1], bestC = t.PolyVerts[s + 2];
        var (bestW0, bestW1, bestW2) = (1.0, 0.0, 0.0);
        var bestMin = double.MinValue;
        for (var i = s + 1; i + 1 < e; i++)
        {
            int b = t.PolyVerts[i], c = t.PolyVerts[i + 1];
            double d = ((double)t.X[b] - t.X[a]) * ((double)t.Z[c] - t.Z[a]) - ((double)t.X[c] - t.X[a]) * ((double)t.Z[b] - t.Z[a]);
            if (d == 0) continue;
            var w1 = (((double)px - t.X[a]) * ((double)t.Z[c] - t.Z[a]) - ((double)t.X[c] - t.X[a]) * ((double)pz - t.Z[a])) / d;
            var w2 = (((double)t.X[b] - t.X[a]) * ((double)pz - t.Z[a]) - ((double)px - t.X[a]) * ((double)t.Z[b] - t.Z[a])) / d;
            var w0 = 1 - w1 - w2;
            var min = Math.Min(w0, Math.Min(w1, w2));
            if (min > bestMin)
                (bestMin, bestB, bestC, bestW0, bestW1, bestW2) = (min, b, c, w0, w1, w2);
        }
        return (float)(bestW0 * t.Y[a] + bestW1 * t.Y[bestB] + bestW2 * t.Y[bestC]);
    }
}
