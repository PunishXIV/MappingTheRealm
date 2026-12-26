using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace MappingTheRealm;

internal static class AreaGroundSearch
{
    internal static bool InRange(Vector3 point, Vector3 center, float radius, bool includeHeight)
    {
        var delta = point - center;
        if (!includeHeight) delta.Y = 0;
        return delta.LengthSquared() <= radius * radius;
    }

    internal static bool AtDiveVista(Vector3 point, Vector3 center, float radius, bool diving) =>
        diving && InRange(point, center, radius, includeHeight: true);

    internal static Vector3[] FindCandidates(Vector3 start, Vector3 center, float radius, bool includeHeight,
        Func<Vector3, float, float, Vector3?> findNearbyGround, Func<Vector3, Vector3?> findMapFlagFloor,
        bool preferCenter = false, Func<Vector3, Vector3?>? findHeightMatchedFloor = null)
    {
        var points = new HashSet<Vector3>();
        var heading = MathF.Atan2(start.Z - center.Z, start.X - center.X);

        void Sample(Vector3 probe, float halfExtentXZ)
        {
            if (findNearbyGround(probe, halfExtentXZ, radius) is { } ground && InRange(ground, center, radius, includeHeight))
            {
                points.Add(ground);
                if (includeHeight) return;
            }
            var support = includeHeight ? findHeightMatchedFloor?.Invoke(probe) : findMapFlagFloor(probe);
            if (support is { } floor && InRange(floor, center, radius, includeHeight))
                points.Add(floor);
        }

        Sample(center, radius);
        foreach (var fraction in new[] { 0.85f, 0.45f })
        {
            for (var index = 0; index < 8; index++)
            {
                var angle = heading + index * MathF.Tau / 8f;
                var probe = center + new Vector3(MathF.Cos(angle), 0f, MathF.Sin(angle)) * (radius * fraction);
                Sample(probe, Math.Min(radius, 0.75f));
            }
        }
        if (preferCenter)
            return points.OrderBy(point => Vector3.DistanceSquared(center, point)).ToArray();

        return points.OrderBy(point => !InRange(point, center, Math.Max(0f, radius - 0.25f), includeHeight))
            .ThenBy(point => Vector3.DistanceSquared(start, point)).ToArray();
    }
}
