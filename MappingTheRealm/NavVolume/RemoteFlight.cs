using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed class RemoteFlight : IDisposable
{
    private const int MaxSearchSteps = 256 * 1024;

    private readonly BinaryReader input;
    private readonly TerritoryMap map;

    internal RemoteFlight(FileInfo file, int version, FlightTileCache cache, CancellationToken token)
    {
        input = new BinaryReader(file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        try { map = FlightCache.Read(input, version, cache, token); }
        catch { input.Dispose(); throw; }
    }

    public void Dispose()
    {
        if (map.Volume is { } volume) volume.RootTile.Fetch = null;
        input.Dispose();
    }

    internal float? Measure(Vector3 from, Vector3 to, out bool unfinished, CancellationToken token)
    {
        unfinished = false;
        if (map.Volume is not { } volume) return null;
        token.ThrowIfCancellationRequested();
        if (Air(volume, from) is not { } start || Air(volume, to) is not { } goal) return null;
        var query = Query(volume);
        if (query.IsolatedGoal(start.Leaf, goal.Leaf, cancel: token) != null) return null;
        var route = query.FindPath(start.Leaf, goal.Leaf, start.Position, goal.Position, true, false, token);
        if (!query.HasClearFlightLegs(route, goal.Leaf, goal.Position, token, out _))
        {
            unfinished = query.StepLimitHit;
            return null;
        }
        return Length([from, start.Position, .. route.Select(static point => point.p), goal.Position, to]);
    }

    internal float? MeasureToAny(Vector3 from, Vector3[] floors, out bool unfinished, CancellationToken token)
    {
        unfinished = false;
        if (map.Volume is not { } volume || Air(volume, from) is not { } start) return null;
        token.ThrowIfCancellationRequested();
        var goals = new List<(ulong Voxel, Vector3 Position)>();
        foreach (var floor in floors)
            if (Air(volume, floor, .5f) is { } goal) goals.Add(goal);
        if (goals.Count == 0) return null;
        var query = Query(volume);
        var route = query.FindPathToAny(start.Leaf, start.Position, goals, float.NegativeInfinity, true, token);
        if (route.Count == 0 || !query.HasClearFlightLegs(route, route[^1].voxel, route[^1].p, token, out _))
        {
            unfinished = query.StepLimitHit;
            return null;
        }
        return Length([from, start.Position, .. route.Select(static point => point.p)]);
    }

    private VoxelPathfind Query(VoxelMap volume) =>
        new(volume, null, null, map.Sheets, new Random(0), static (_, _) => { }) { MaxSteps = MaxSearchSteps };

    private static (ulong Leaf, Vector3 Position)? Air(VoxelMap volume, Vector3 point, float lowest = 0)
    {
        for (float height = lowest; height <= 3; height += .25f)
        {
            var p = point + height * Vector3.UnitY;
            var (leaf, empty) = volume.FindLeafVoxel(p);
            if (leaf != VoxelMap.InvalidVoxel && empty) return (leaf, p);
        }
        return null;
    }

    private static float? Length(Vector3[] points)
    {
        float length = 0;
        for (int i = 1; i < points.Length; i++)
            length += Vector3.Distance(points[i - 1], points[i]);
        return float.IsFinite(length) ? length : null;
    }
}
