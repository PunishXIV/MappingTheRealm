using MappingTheRealm.Geometry;
using MappingTheRealm.Navigation.NavVolume;
using System;
using System.Numerics;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

public class FlightMapBuilder
{
    public FlightMapSettings Settings;
    public SceneExtractor Scene;
    public Vector3 BoundsMin = new(-1024);
    public Vector3 BoundsMax = new(1024);
    public int NumTilesX, NumTilesZ;
    public TerritoryMap Map;
    internal int ColumnCount => NumTilesX * NumTilesZ;

    private readonly RasterLayout layout;

    private readonly struct RasterLayout
    {
        private readonly float width, padding;
        private readonly int border, resolution;
        internal readonly int Radius, Height;

        internal RasterLayout(FlightMapSettings settings, float columnWidth)
        {
            width = columnWidth;
            Radius = (int)MathF.Ceiling(settings.VolumeAgentRadius / settings.CellSize);
            Height = (int)MathF.Ceiling(settings.VolumeAgentHeight / settings.CellHeight);
            border = 3 + Radius;
            padding = border * settings.CellSize;
            resolution = (int)MathF.Ceiling(width / settings.CellSize) + 2 * border;
        }

        internal FlightTileAxis Axis(float origin, int start, int count) => new(origin, width, padding, count, start);

        internal VoxelGrid Grid(FlightTileBatch batch, int x, int z, float bottom, float top, FlightMapSettings settings) =>
            new(resolution, resolution, new(batch.X.Min(x), bottom, batch.Z.Min(z)),
                new(batch.X.Max(x), top, batch.Z.Max(z)), settings.CellSize, settings.CellHeight, border);
    }

    public FlightMapBuilder(SceneDefinition scene)
        : this(new SceneExtractor(scene), TerritoryRules.IsFlyingSupported(scene)) { }

    public FlightMapBuilder(SceneExtractor scene, bool flyable)
    {
        Settings = new();

        Scene = scene;

        NumTilesX = NumTilesZ = Settings.NumTiles[0];
        Svc.Log?.Debug($"Building {NumTilesX}x{NumTilesZ} flight volume");

        var volume = flyable ? new VoxelMap(BoundsMin, BoundsMax, Settings.NumTiles) : null;
        Map = new(TerritoryRules.Version, volume);
        if (volume != null && Scene.Meshes.TryGetValue(SceneExtractor.KeyPlaneOneSided, out var planes))
            foreach (var plane in planes.Instances)
                if ((plane.SetFlags & TriangleFlags.FlyThrough) == 0)
                    Map.Sheets.Add(new(plane.WorldTransform));

        layout = new(Settings, (BoundsMax.X - BoundsMin.X) / NumTilesX);
    }

    private sealed class ColumnWorker
    {
        private readonly FlightSlabCache scratch = new();
        private (float Bottom, float Top, float CellHeight)? validated;

        internal List<VoxelMap.ColumnCell>? Prepare(FlightMapBuilder builder, VoxelMap volume, FlightTileBatch batch, int index)
        {
            var vertical = (builder.BoundsMin.Y, builder.BoundsMax.Y, builder.Settings.CellHeight);
            if (batch[index].IsEmpty && validated == vertical) return null;

            int x = index % batch.X.Count, z = index / batch.X.Count;
            var voxels = builder.Rasterize(volume, batch, x, z, scratch);
            validated = vertical;
            var column = volume.PrepareColumn(voxels, x, z);
            voxels.ReleaseSlabs();
            return column;
        }
    }

    public void BuildTiles(Action? onTileFinished = null)
        => BuildTiles(onTileFinished, NavigationPreferences.Current.Ground.WorkerCount);

    internal void BuildTiles(Action? onTileFinished, int wantedThreads)
        => BuildTiles(onTileFinished, wantedThreads, default);

    internal FlightTileAxis ColumnAxis => layout.Axis(BoundsMin.X, 0, NumTilesX);

    internal static int ResolveWorkerCount(int wantedThreads)
    {
        int cores = Environment.ProcessorCount;
        return Math.Clamp(wantedThreads > 0 ? wantedThreads : cores + wantedThreads, 1, cores);
    }

    internal void BuildTiles(Action? onTileFinished, int wantedThreads, CancellationToken token,
        HashSet<(int X, int Z)>? changed = null, IReadOnlyDictionary<(int X, int Z), List<VoxelMap.ColumnCell>>? stored = null)
    {
        var priority = NavigationPreferences.Current.Ground.BuildPriority;
        var previous = Thread.CurrentThread.Priority;
        Thread.CurrentThread.Priority = priority;
        try { BuildColumns(onTileFinished, ResolveWorkerCount(wantedThreads), priority, token, changed, stored); }
        finally { Thread.CurrentThread.Priority = previous; }
    }

    private void BuildColumns(Action? onTileFinished, int workers, ThreadPriority priority, CancellationToken token,
        HashSet<(int X, int Z)>? changed, IReadOnlyDictionary<(int X, int Z), List<VoxelMap.ColumnCell>>? stored)
    {
        var volume = Map.Volume;
        int total = ColumnCount;
        var columns = volume == null ? null : new List<VoxelMap.ColumnCell>?[total];
        var batch = volume == null ? null : SelectTiles(0, 0, NumTilesX, NumTilesZ, token);

        void Prepare(int index, ColumnWorker? worker)
        {
            token.ThrowIfCancellationRequested();
            if (volume != null)
            {
                var cell = (index % NumTilesX, index / NumTilesX);
                columns![index] = stored != null && stored.TryGetValue(cell, out var saved) ? saved
                    : changed != null && !changed.Contains(cell) ? volume.ReadColumn(cell.Item1, cell.Item2)
                    : worker!.Prepare(this, volume, batch!, index);
            }
            onTileFinished?.Invoke();
        }

        ColumnWorker? CreateWorker() => volume == null ? null : new ColumnWorker();
        if (workers == 1)
        {
            var worker = CreateWorker();
            for (int i = 0; i < total; i++)
                Prepare(i, worker);
        }
        else
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token };
            Parallel.For(0, total, options, () =>
                {
                    var worker = CreateWorker();
                    var previous = Thread.CurrentThread.Priority;
                    Thread.CurrentThread.Priority = priority;
                    return (Worker: worker, Previous: previous);
                },
                (index, _, local) =>
                {
                    Prepare(index, local.Worker);
                    return local;
                }, static local => Thread.CurrentThread.Priority = local.Previous);
        }

        if (volume != null)
        {
            if (changed != null)
            {
                Array.Clear(volume.RootTile.Contents);
                volume.RootTile.Subdivision.Clear();
            }
            foreach (var column in columns!)
                if (column != null)
                    volume.Attach(column);
        }
    }

    internal FlightTileBatch SelectTiles(int x, int z, int width, int depth, CancellationToken token) =>
        new(Scene, layout.Axis(BoundsMin.X, x, width), layout.Axis(BoundsMin.Z, z, depth), token);

    private Voxelizer Rasterize(VoxelMap volume, FlightTileBatch batch, int x, int z, FlightSlabCache? scratch = null)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var grid = layout.Grid(batch, x, z, BoundsMin.Y, BoundsMax.Y, Settings);
        var vox = volume.CreateColumn(scratch);
        var rasterizer = new VoxelRasterizer(grid, vox, layout.Radius, layout.Height);
        rasterizer.Rasterize(batch[z * batch.X.Count + x], Scene.ExitRangeBounds);
        vox.FinishDeferredDilation();

        Svc.Log?.Debug($"built volume tile {batch.X.Start + x}x{batch.Z.Start + z} in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds}ms");
        return vox;
    }
}
