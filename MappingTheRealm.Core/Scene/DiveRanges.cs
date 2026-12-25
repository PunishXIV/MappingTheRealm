using System.Numerics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Scene;

public sealed class DiveRanges
{
    public readonly record struct Range(InstanceKind Shape, Matrix4x4 Transform, ushort Priority, bool Divable, bool Underwater = false);

    private readonly Range[] ranges;
    private readonly Matrix4x4[] inverse;
    private readonly Aabb[] bounds;

    public DiveRanges(IReadOnlyList<Range> ranges)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        var kept = new List<Range>(ranges.Count);
        var inverses = new List<Matrix4x4>(ranges.Count);
        var boxes = new List<Aabb>(ranges.Count);
        for (var i = 0; i < ranges.Count; i++)
        {
            var range = ranges[i];
            if (range.Shape is not (InstanceKind.Box or InstanceKind.Sphere or InstanceKind.Cylinder) || range.Priority == 0 ||
                !Matrix4x4.Invert(range.Transform, out var inv))
                continue;
            var box = Aabb.Empty;
            for (var c = 0; c < 8; c++)
                box = box.Encapsulate(Vector3.Transform(new Vector3((c & 1) != 0 ? 1 : -1, (c & 2) != 0 ? 1 : -1, (c & 4) != 0 ? 1 : -1), range.Transform));
            kept.Add(range);
            inverses.Add(inv);
            boxes.Add(box);
        }
        this.ranges = [.. kept];
        inverse = [.. inverses];
        bounds = [.. boxes];
    }

    public int Count => ranges.Length;

    public ReadOnlySpan<Range> Ranges => ranges;

    public bool Divable(Vector3 point) => Deciding(point) is var i && i >= 0 && ranges[i].Divable;

    public bool IsSubmergedLand(Vector3 point) =>
        Deciding(point) is var i && i >= 0 && ranges[i] is { Divable: false, Underwater: true };

    public int Deciding(Vector3 point)
    {
        var best = -1;
        for (var i = 0; i < ranges.Length; i++)
        {
            if ((best < 0 || ranges[i].Priority > ranges[best].Priority) && bounds[i].Contains(point) &&
                Contains(ranges[i].Shape, Vector3.Transform(point, inverse[i])))
                best = i;
        }
        return best;
    }

    private static bool Contains(InstanceKind shape, Vector3 local) => shape switch
    {
        InstanceKind.Box => MathF.Abs(local.X) <= 1 && MathF.Abs(local.Y) <= 1 && MathF.Abs(local.Z) <= 1,
        InstanceKind.Sphere => local.LengthSquared() <= 1,
        InstanceKind.Cylinder => local.X * local.X + local.Z * local.Z <= 1 && MathF.Abs(local.Y) <= 1,
        _ => false,
    };
}
