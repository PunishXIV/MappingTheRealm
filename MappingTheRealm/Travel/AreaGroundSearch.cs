using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace MappingTheRealm;

internal static class AreaGroundSearch
{
    internal static void ValidateSnapDistance(float distance)
    {
        if (!float.IsFinite(distance) || distance < 0)
            throw new ArgumentOutOfRangeException(nameof(distance), distance, "MaxGroundSnapDistance must be finite and nonnegative.");
    }

    internal static Vector3[] GroundSnapCandidates(Vector3 start, Vector3 point, float distance,
        Func<Vector3, float, float, Vector3?> nearest) =>
        distance > 0 ? FindCandidates(start, point, distance, true, nearest, _ => null, preferCenter: true) : [];

    internal static bool InRange(Vector3 point, Vector3 center, float radius, bool includeHeight)
    {
        var delta = point - center;
        if (!includeHeight) delta.Y = 0;
        return delta.LengthSquared() <= radius * radius;
    }

    internal static bool AtDiveVista(Vector3 point, Vector3 center, float radius, bool diving) =>
        diving && InRange(point, center, radius, includeHeight: true);

    internal static async Task<bool?> HasDirectApproachAsync(Vector3 point, bool flightFirst,
        Func<Vector3, Task<bool?>> flight, Func<Vector3, Task<bool>> walk)
    {
        if (!flightFirst && await walk(point).ConfigureAwait(false)) return true;
        var result = await flight(point).ConfigureAwait(false);
        if (flightFirst && result != true && await walk(point).ConfigureAwait(false)) return true;
        return result;
    }

    internal static IEnumerable<Vector3> VistaLandingsAlongPath(IReadOnlyList<Vector3> path, Vector3 floor, Func<Vector3, bool> canLand)
    {
        for (int i = path.Count - 2; i > 0; --i)
            if (path[i].Y > floor.Y && canLand(path[i])) yield return path[i];
    }

    internal static async Task<Vector3?> FindVistaWalkAsync(Vector3[] candidates, Func<Vector3, Task<bool>> reachable,
        Vector3? crossingGoal = null, Vector3? alreadyChecked = null)
    {
        foreach (var point in candidates)
        {
            if (point == alreadyChecked || crossingGoal.HasValue && point != crossingGoal) continue;
            if (await reachable(point).ConfigureAwait(false)) return point;
        }
        return null;
    }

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
