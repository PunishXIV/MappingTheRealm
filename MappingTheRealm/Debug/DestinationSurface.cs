using MappingTheRealm.Navigation.Terrain;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal readonly record struct DestinationSurface(Vector3 Point, Vector3 Normal)
{
    internal const float ProbeDepth = 3;
    private static readonly (ulong, ulong)[] RouteFilters = [(0x2C00, 0x2000), (0x2C10, 0x2410)];
    private static readonly (ulong, ulong)[] ProbeFilters = [(0x2800, 0x2000)];
    internal static ReadOnlySpan<(ulong Mask, ulong Value)> PickFilters(bool ignoreBarriers) =>
        ignoreBarriers ? RouteFilters : ProbeFilters;
    private static readonly float MinUp = (float)GroundTiles.Body.CosMaxSlope;

    internal static DestinationSurface FromHit(Vector3 point, Vector3 normal, Vector3 a, Vector3 b, Vector3 c, Vector3 direction)
    {
        var face = Vector3.Cross(b - a, c - a);
        if (face.LengthSquared() > 1e-12f)
        {
            normal = Vector3.Normalize(face);
            if (Vector3.Dot(normal, direction) > 0)
                normal = -normal;
        }
        else if (normal.LengthSquared() > 1e-12f)
            normal = Vector3.Normalize(normal);
        else
            normal = Vector3.UnitY;
        return new(point, normal);
    }

    internal bool IsFloor => Normal.Y >= MinUp;

    internal Vector3 ProbeOrigin(Vector3 eye)
    {
        var offset = eye - Point;
        var distance = offset.Length();
        return distance <= GroundTiles.Body.Radius ? eye : Point + offset * (GroundTiles.Body.Radius / distance);
    }

    internal bool SupportsPick(DestinationSurface candidate)
    {
        var drop = Point.Y - candidate.Point.Y;
        return candidate.IsFloor && drop >= 0 && drop <= ProbeDepth;
    }

    internal Vector3 RingPoint(float dx, float dz)
    {
        var dy = IsFloor ? -(Normal.X * dx + Normal.Z * dz) / Normal.Y : 0;
        return Point + new Vector3(dx, dy + 0.01f, dz);
    }
}
