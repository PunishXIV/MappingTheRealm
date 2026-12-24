using System;
using System.IO;
using System.Numerics;
using System.Threading;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed class RemoteFlight : IDisposable
{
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

    internal float? Measure(Vector3 from, Vector3 to, CancellationToken token)
    {
        if (map.Volume is not { } volume) return null;
        token.ThrowIfCancellationRequested();
        (ulong Leaf, Vector3 Position)? Air(Vector3 point)
        {
            for (float height = 0; height <= 3; height += .25f)
            {
                var p = point + height * Vector3.UnitY;
                var (leaf, empty) = volume.FindLeafVoxel(p);
                if (leaf != VoxelMap.InvalidVoxel && empty) return (leaf, p);
            }
            return null;
        }

        if (Air(from) is not { } start || Air(to) is not { } goal) return null;
        var query = new VoxelPathfind(volume, null, null, map.Sheets, new Random(0), static (_, _) => { });
        if (query.IsolatedGoal(start.Leaf, goal.Leaf, cancel: token) != null) return null;
        var route = query.FindPath(start.Leaf, goal.Leaf, start.Position, goal.Position, true, false, token);
        if (!query.HasClearFlightLegs(route, goal.Leaf, goal.Position, token, out _)) return null;
        var previous = start.Position;
        float length = Vector3.Distance(from, previous);
        foreach (var point in route)
        {
            length += Vector3.Distance(previous, point.p);
            previous = point.p;
        }
        length += Vector3.Distance(previous, goal.Position) + Vector3.Distance(goal.Position, to);
        return float.IsFinite(length) ? length : null;
    }
}
