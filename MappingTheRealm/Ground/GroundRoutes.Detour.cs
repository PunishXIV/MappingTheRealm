using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Terrain;

public static partial class GroundRoutes
{
    internal static Vector3? Detour(PointLocator locator, BodyQueries body, Vector3 from, Vector3 to, bool oscillating = false,
        Vector3? failed = null)
    {
        var endPoly = locator.Locate(to, 1f);
        if (endPoly == PolyRef.None) return null;
        to.Y = locator.HeightAt(endPoly, to.X, to.Z);
        var wide = oscillating || to.Y - from.Y > GroundTiles.Body.StepHeight;
        if (!wide && body.SweepClear(from, to)) return null;
        var forward = Vector3.Normalize(to - from);
        var side = new Vector3(-forward.Z, 0, forward.X);
        Vector3? best = null;
        var shortest = float.PositiveInfinity;
        for (int i = -4; i <= 4; ++i)
        for (int j = -6; j <= 6; ++j)
        {
            if (j == 0 || wide && Math.Abs(j) * .25f <= GroundTiles.Body.Radius) continue;
            var point = from + (forward * i + side * j) * .25f;
            if (failed is { } previous && Vector2.Distance(new(point.X, point.Z), new(previous.X, previous.Z)) < 2 * GroundTiles.Body.Radius)
                continue;
            var poly = locator.Locate(point, .6f);
            if (poly == PolyRef.None) continue;
            point.Y = locator.HeightAt(poly, point.X, point.Z);
            var distance = Vector3.Distance(from, point);
            var length = distance + Vector3.Distance(point, to);
            if (distance < .5f || length >= shortest || !Clear(from, point) || !Clear(point, to)) continue;
            shortest = length;
            best = point;
        }
        return best;

        bool Clear(Vector3 a, Vector3 b)
        {
            if (!body.SweepClear(a, b)) return false;
            var samples = (int)MathF.Ceiling(Vector3.Distance(a, b) / .2f);
            for (int k = 1; k <= samples; ++k)
                if (locator.Locate(Vector3.Lerp(a, b, (float)k / samples), .25f) == PolyRef.None) return false;
            return true;
        }
    }
}
