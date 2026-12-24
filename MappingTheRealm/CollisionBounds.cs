using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal static class CollisionBounds
{
    internal static AABB Empty => new() { Min = new(float.MaxValue), Max = new(float.MinValue) };

    internal static void Include(ref AABB bounds, Vector3 point)
    {
        bounds.Min = Vector3.Min(bounds.Min, point);
        bounds.Max = Vector3.Max(bounds.Max, point);
    }

    public static AABB Corners(in Matrix4x3 world, bool plane)
    {
        var bounds = Empty;
        int layers = plane ? 1 : 2;
        for (int layer = 0; layer < layers; layer++)
        for (int corner = 0; corner < 4; corner++)
        {
            var xy = ((corner & 1) == 0 ? -world.Row0 : world.Row0) + (corner < 2 ? -world.Row1 : world.Row1);
            if (!plane)
                xy += layer == 0 ? -world.Row2 : world.Row2;
            Include(ref bounds, xy + world.Row3);
        }
        return bounds;
    }

    public static AABB Sphere(ulong id, in Matrix4x3 world, Action<string>? warn)
    {
        float radius = world.Row0.Length();
        if (Math.Abs(radius - world.Row1.Length()) > .1 || Math.Abs(radius - world.Row2.Length()) > .1)
            warn?.Invoke($"Sphere {id:X} has non-uniform scale");
        var extent = new Vector3(radius);
        return new() { Min = world.Row3 - extent, Max = world.Row3 + extent };
    }
}
