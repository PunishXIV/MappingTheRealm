using System.Numerics;
using Lumina.Data.Parsing.Layer;

namespace MappingTheRealm.WorldTravel.Models;

[Flags]
internal enum MovementRestriction
{
    None = 0,
    Flight = 1,
    Mount = 2,
}

internal readonly record struct MovementRestrictionVolume(
    uint SubAreaId, Matrix4x4 ToLocal, TriggerBoxShape Shape, MovementRestriction Restrictions)
{
    internal static (Vector3 From, Vector3 Entry, uint SubAreaId)? FindFirst(
        MovementRestrictionVolume[] volumes, MovementRestriction restriction, Vector3 start, IReadOnlyList<Vector3> waypoints)
    {
        if (volumes.Length == 0)
            return null;
        foreach (var next in waypoints)
        {
            var entry = float.PositiveInfinity;
            uint subAreaId = 0;
            foreach (var volume in volumes)
            {
                if ((volume.Restrictions & restriction) != 0 && volume.Intersects(start, next, out var parameter) && parameter < entry)
                {
                    entry = parameter;
                    subAreaId = volume.SubAreaId;
                }
            }
            if (float.IsFinite(entry))
                return (start, Vector3.Lerp(start, next, entry), subAreaId);
            start = next;
        }
        return null;
    }

    internal bool Intersects(Vector3 start, Vector3 end, out float entry)
    {
        var from = Vector3.Transform(start, ToLocal);
        var delta = Vector3.Transform(end, ToLocal) - from;
        entry = 0;
        var exit = 1f;
        if (Shape == TriggerBoxShape.TriggerBoxShapeBox)
            return ClipAxis(from.X, delta.X, ref entry, ref exit) &&
                   ClipAxis(from.Y, delta.Y, ref entry, ref exit) &&
                   ClipAxis(from.Z, delta.Z, ref entry, ref exit);

        if (Shape == TriggerBoxShape.TriggerBoxShapeCylinder)
        {
            if (!ClipAxis(from.Y, delta.Y, ref entry, ref exit))
                return false;
            from.Y = delta.Y = 0;
        }

        var a = delta.LengthSquared();
        var c = from.LengthSquared() - 1f;
        if (a == 0)
            return c <= 0;
        var b = Vector3.Dot(from, delta);
        var discriminant = b * b - a * c;
        if (discriminant < 0)
            return false;
        var root = MathF.Sqrt(discriminant);
        entry = MathF.Max(entry, (-b - root) / a);
        exit = MathF.Min(exit, (-b + root) / a);
        return entry <= exit;
    }

    private static bool ClipAxis(float from, float delta, ref float entry, ref float exit)
    {
        if (delta == 0)
            return MathF.Abs(from) <= 1f;
        var first = (-1f - from) / delta;
        var last = (1f - from) / delta;
        entry = MathF.Max(entry, MathF.Min(first, last));
        exit = MathF.Min(exit, MathF.Max(first, last));
        return entry <= exit;
    }
}
