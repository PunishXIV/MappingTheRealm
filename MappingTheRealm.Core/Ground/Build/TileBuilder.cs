using System.Diagnostics;
using MappingTheRealm.Geometry;
using MappingTheRealm.Transfers;

namespace MappingTheRealm.Ground.Build;

public sealed record TileBuildStats(
    int Samples, int Walkable, int Regions, int Chains, int RefinedPoints, int KeptPoints, int Polygons, int Corners, int FallbackRegions, int FailedRegions, int DroppedRegions,
    double SampleMs, double ConnectMs, double OutlineMs, double RefineMs, double SimplifyMs, double AssembleMs, double TransferMs = 0)
{
    public double TotalMs => SampleMs + ConnectMs + OutlineMs + RefineMs + SimplifyMs + AssembleMs + TransferMs;
}

public sealed record TileDebugData(SampleGrid Grid, Connectivity Connectivity, Outlines Outlines, ChainPoints[] ChainPoints);

public sealed record TileBuildResult(NavTile? Tile, TileBuildStats Stats, TileDebugData? Debug);

public sealed class TileBuilder(BodyQueries body, BodyParams bodyParams, BuilderSettings settings)
{
    public static int TileId(int tileX, int tileZ) => (tileZ + 1024) * 2048 + tileX + 1024;

    public int MaxParallelism { get; init; } = -1;

    public TileBuildResult Build(int tileX, int tileZ, float yMin, float yMax, bool keepDebug = false, CancellationToken cancel = default)
    {
        var timer = Stopwatch.StartNew();
        double Lap()
        {
            var ms = timer.Elapsed.TotalMilliseconds;
            timer.Restart();
            return ms;
        }

        var (grid, preparedConnectivity) = SampleGrid.BuildForTile(body, bodyParams, settings, tileX, tileZ, yMin, yMax, MaxParallelism, cancel);
        var sampleMs = Lap();
        cancel.ThrowIfCancellationRequested();
        var conn = preparedConnectivity ?? Connectivity.Build(grid, body, bodyParams, settings, MaxParallelism, cancel);
        var connectMs = Lap();
        var outlines = Outlines.Build(grid, conn, body, bodyParams, settings);
        var outlineMs = Lap();
        cancel.ThrowIfCancellationRequested();
        var points = ChainGeometry.Refine(grid, outlines, body, bodyParams, settings, MaxParallelism);
        var refineMs = Lap();
        ChainGeometry.Simplify(grid, outlines, points, settings);
        var simplifyMs = Lap();
        NavTile? tile = null;
        var (fallback, failed) = (0, 0);
        if (conn.RegionCount > 0)
            tile = TileAssembler.Assemble(TileId(tileX, tileZ), grid, conn, outlines, points, body, bodyParams, out fallback, out failed);
        if (tile != null && conn.RegionCount > 1)
            tile.Walks = NarrowWalks.Build(tile, grid, conn, body, bodyParams);
        var assembleMs = Lap();
        if (settings.Transfers && tile != null)
            tile = tile.WithTransfers(new TransferGenerator(body, bodyParams, new JumpPhysics()).Generate(tile, cancel));
        var transferMs = Lap();

        var corners = 0;
        if (tile != null)
        {
            var flags = new bool[tile.VertexCount];
            for (var p = 0; p < tile.PolyCount; p++)
                for (var e = tile.PolyStart[p]; e < tile.PolyStart[p + 1]; e++)
                    if (tile.EdgeKinds[e] != EdgeKind.Internal)
                    {
                        flags[tile.PolyVerts[e]] = true;
                        flags[tile.PolyVerts[e + 1 < tile.PolyStart[p + 1] ? e + 1 : tile.PolyStart[p]]] = true;
                    }
            for (var v = 0; v < flags.Length; v++)
                if (flags[v]) corners++;
        }
        var stats = new TileBuildStats(
            grid.SampleCount, grid.Walkable.Count(w => w), conn.RegionCount, outlines.Chains.Count,
            points.Sum(p => p.Points.Count), points.Sum(p => p.Kept.Count), tile?.PolyCount ?? 0, corners, fallback, failed, conn.DroppedRegions,
            sampleMs, connectMs, outlineMs, refineMs, simplifyMs, assembleMs, transferMs);
        if (BuildProfile.Current is { } profile)
        {
            profile.MeshMs[0] = sampleMs;
            profile.MeshMs[1] = connectMs;
            profile.MeshMs[2] = outlineMs;
            profile.MeshMs[3] = refineMs;
            profile.MeshMs[4] = simplifyMs;
            profile.MeshMs[5] = assembleMs;
        }
        return new(tile, stats, keepDebug ? new(grid, conn, outlines, points) : null);
    }
}
