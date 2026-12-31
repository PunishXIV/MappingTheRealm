using System.Numerics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Scene;

public sealed class GroundLimits
{
    internal static bool Disabled { get; set; }

    private const float HeightSlack = 2f;
    private const float WallDepth = 1.5f;

    private readonly record struct Area(InstanceKind Kind, Matrix4x4 ToLocal, Aabb Bounds)
    {
        public bool Contains(Vector3 p) => GroundLimits.Contains(Kind, Vector3.Transform(p, ToLocal));
    }

    private readonly record struct Exit(Matrix4x4 ToLocal, Vector3 Wall)
    {
        public bool Contains(Vector3 p) => GroundLimits.Contains(InstanceKind.Box, Vector3.Transform(p, ToLocal));
    }

    private readonly bool bounded;
    private readonly Area[] areas;
    private readonly Exit[] exits;

    private GroundLimits(bool bounded, Area[] areas, Exit[] exits) => (this.bounded, this.areas, this.exits) = (bounded, areas, exits);

    public static bool IsRange(InstanceSource source) => source is InstanceSource.ExitRange or InstanceSource.MapRange;

    public static SceneInstance MapArea(ulong key, InstanceKind kind, Matrix4x4 transform, Aabb bounds) =>
        new(key, kind, "", transform, bounds, 0, 0, InstanceSource.MapRange);

    // The running direction is stored in the material so that tile fingerprints include it.
    public static SceneInstance ZoneExit(ulong key, Matrix4x4 transform, Aabb bounds, float heading) =>
        new(key, InstanceKind.Box, "", transform, bounds, BitConverter.SingleToUInt32Bits(heading), 0, InstanceSource.ExitRange);

    public static GroundLimits? From(IEnumerable<SceneInstance> ranges, Aabb region)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        var bounded = false;
        var inside = false;
        var areas = new List<Area>();
        var exits = new List<Exit>();
        foreach (var range in ranges)
        {
            if (!IsRange(range.Source) || !Matrix4x4.Invert(range.Transform, out var toLocal)) continue;
            if (range.Source == InstanceSource.MapRange)
            {
                bounded = true;
                var bounds = range.Bounds.Expand(HeightSlack);
                if (inside || !bounds.Intersects(region)) continue;
                var area = new Area(range.Kind, toLocal, bounds);
                inside = Covers(area, region);
                areas.Add(area);
            }
            else if (range.Bounds.Intersects(region))
            {
                var (x, z) = MathF.SinCos(BitConverter.UInt32BitsToSingle((uint)range.Material));
                var heading = new Vector3(x, 0, z);
                var local = Vector3.Abs(Vector3.TransformNormal(heading, toLocal));
                var depth = 1 / MathF.Max(local.X, MathF.Max(local.Y, local.Z));
                exits.Add(new(toLocal, heading * MathF.Min(WallDepth, depth / 2)));
            }
        }
        bounded &= !inside;
        return bounded || exits.Count > 0 ? new(bounded, bounded ? [.. areas] : [], [.. exits]) : null;
    }

    // An exit can be entered, but the strip along its far side is closed.
    public bool Allows(Vector3 feet)
    {
        foreach (var exit in exits)
            if (exit.Contains(feet) && !exit.Contains(feet + exit.Wall)) return false;
        if (!bounded) return true;
        foreach (var area in areas)
            if (area.Contains(feet) || area.Contains(feet with { Y = feet.Y + HeightSlack }) || area.Contains(feet with { Y = feet.Y - HeightSlack }))
                return true;
        return false;
    }

    public bool MayAllow(Aabb box)
    {
        if (!bounded) return true;
        foreach (var area in areas)
            if (area.Bounds.Intersects(box)) return true;
        return false;
    }

    public bool LeavesExit(Vector3 from, Vector3 to)
    {
        foreach (var exit in exits)
            if (!exit.Contains(to) && Touches(Vector3.Transform(from, exit.ToLocal), Vector3.Transform(to, exit.ToLocal)))
                return true;
        return false;
    }

    private static bool Contains(InstanceKind kind, Vector3 p) => kind switch
    {
        InstanceKind.Box => MathF.Abs(p.X) <= 1 && MathF.Abs(p.Y) <= 1 && MathF.Abs(p.Z) <= 1,
        InstanceKind.Sphere => p.LengthSquared() <= 1,
        InstanceKind.Cylinder => MathF.Abs(p.Y) <= 1 && p.X * p.X + p.Z * p.Z <= 1,
        _ => false,
    };

    private static bool Covers(in Area area, Aabb box)
    {
        for (var i = 0; i < 8; i++)
            if (!area.Contains(new((i & 1) == 0 ? box.Min.X : box.Max.X, (i & 2) == 0 ? box.Min.Y : box.Max.Y,
                (i & 4) == 0 ? box.Min.Z : box.Max.Z)))
                return false;
        return true;
    }

    private static bool Touches(Vector3 from, Vector3 to)
    {
        var (enter, leave) = (0f, 1f);
        for (var axis = 0; axis < 3; axis++)
        {
            var (start, delta) = (from[axis], to[axis] - from[axis]);
            if (MathF.Abs(delta) < 1e-9f)
            {
                if (MathF.Abs(start) > 1) return false;
                continue;
            }
            var (first, last) = ((-1 - start) / delta, (1 - start) / delta);
            enter = MathF.Max(enter, MathF.Min(first, last));
            leave = MathF.Min(leave, MathF.Max(first, last));
            if (enter > leave) return false;
        }
        return true;
    }
}
