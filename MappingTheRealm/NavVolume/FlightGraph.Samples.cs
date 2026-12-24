using System;
using System.Buffers;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed partial class FlightGraph
{
    private readonly record struct Sample(Vector3 Point, float DistanceSquared);

    internal Vector3? EscapeStart(Vector3 from, ulong nearest, Func<Vector3, List<Vector3>, bool, int> sweep)
    {
        var candidates = FreePoints(from, []);
        candidates.Insert(0, VoxelSearch.FindClosestVoxelPoint(map, nearest, from));
        var pick = sweep(from, candidates, true);
        return pick < 0 ? null : candidates[pick];
    }

    internal List<Vector3> FreePoints(Vector3 centre, HashSet<ulong>? pocket)
    {
        bool escape = pocket != null;
        float radius = escape ? 5f : 3f;
        float step = escape ? 0.5f : 0.25f;
        var buffer = ArrayPool<Sample>.Shared.Rent(escape ? 21 * 21 * 21 : 12 * 13 * 13);
        try
        {
            int count = 0;
            for (float dy = escape ? -5f : 0.25f; dy <= radius; dy += step)
            for (float dx = -radius; dx <= radius; dx += 0.5f)
            for (float dz = -radius; dz <= radius; dz += 0.5f)
            {
                var point = centre + new Vector3(dx, dy, dz);
                var leaf = map.FindLeafVoxel(point);
                if (!leaf.empty || pocket?.Contains(Representative(leaf.voxel)) == true)
                    continue;
                buffer[count++] = new(point, Vector3.DistanceSquared(point, centre));
            }

            buffer.AsSpan(0, count).Sort(static (a, b) => a.DistanceSquared.CompareTo(b.DistanceSquared));
            var points = new List<Vector3>(count);
            CollectionsMarshal.SetCount(points, count);
            var positions = CollectionsMarshal.AsSpan(points);
            for (int i = 0; i < count; ++i)
                positions[i] = buffer[i].Point;
            return points;
        }
        finally
        {
            ArrayPool<Sample>.Shared.Return(buffer);
        }
    }
}
