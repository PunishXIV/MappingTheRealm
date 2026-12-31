using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed class FlightExits
{
    internal const float Reach = 2.5f;
    internal const float EntryDepth = 0.5f;
    private const float EntryGap = 0.75f;
    private readonly (ExitBox Box, ulong PortalVoxel)[] entries;
    private readonly FlightBoundsBatch[] barriers;
    private readonly FlightBoundsBatch[] portals = [];

    internal bool HasPortals => portals.Length != 0;
    internal ref readonly (ExitBox Box, ulong PortalVoxel) this[int index] => ref entries[index];

    internal FlightExits(VoxelMap volume, IReadOnlyList<ExitBox>? exits, Action<TraceLevel, string> report)
    {
        int count = exits?.Count ?? 0;
        const int width = FlightBoundsBatch.Width;
        entries = count == 0 ? [] : new (ExitBox, ulong)[count];
        barriers = count == 0 ? [] : new FlightBoundsBatch[(count + width - 1) / width];
        for (int i = 0; i < count; ++i)
        {
            var box = exits![i];
            var portal = box.Pop is { } pop ? VoxelSearch.FindNearestEmptyVoxel(volume, pop, new(5)) : VoxelMap.InvalidVoxel;
            entries[i] = (box, portal);
            barriers[i / width].Set(i % width, box.Bounds.Min, box.Bounds.Max);
            if (portal == VoxelMap.InvalidVoxel)
            {
                if (box.Pop != null)
                    report(TraceLevel.Warning, $"Exit {box.Id:X}: no empty voxel at its pop point {box.Pop}, the box is a wall");
                continue;
            }

            if (!HasPortals) portals = new FlightBoundsBatch[barriers.Length];
            portals[i / width].Set(i % width, box.Bounds.Min - new Vector3(Reach), box.Bounds.Max + new Vector3(Reach));
        }
    }

    internal static List<(ulong Voxel, Vector3 Position)> OpenPointsBeside(VoxelMap volume, ExitBox exit, float minimumY)
    {
        var points = new List<(ulong Voxel, Vector3 Position)>();
        foreach (var (voxel, empty) in VoxelSearch.EnumerateLeafVoxels(volume, exit.Center,
            (exit.Bounds.Max - exit.Bounds.Min) / 2 + new Vector3(EntryGap)))
        {
            if (!empty) continue;
            var point = exit.Center;
            for (int i = 0; i < 4; ++i)
                point = VoxelSearch.FindClosestVoxelPoint(volume, voxel, exit.ClosestPoint(point, out _));
            exit.ClosestPoint(point, out var gap);
            if (gap <= EntryGap && point.Y >= minimumY) points.Add((voxel, point));
        }
        return points;
    }

    internal FlightBoundsBatch.Matches Nearby(Vector3 position) => new(portals, position, position);

    internal int Holding(Vector3 position)
    {
        foreach (int i in Nearby(position))
            if (entries[i].Box.Contains(position)) return i;
        return -1;
    }

    internal int FirstHit(Vector3 a, Vector3 b, Vector3 goal, bool endInside, out float t0, out float t1)
    {
        (t0, t1) = (float.MaxValue, 0f);
        int hit = -1;
        if (entries.Length == 0) return hit;

        foreach (int i in new FlightBoundsBatch.Matches(barriers, Vector3.Min(a, b), Vector3.Max(a, b)))
        {
            ref readonly var box = ref entries[i].Box;
            if (box.Enters(a, b, out var enter, out var leave) && enter < t0 &&
                !box.Contains(goal) && !(endInside && box.Contains(b)))
                (hit, t0, t1) = (i, enter, leave);
        }
        return hit;
    }
}
