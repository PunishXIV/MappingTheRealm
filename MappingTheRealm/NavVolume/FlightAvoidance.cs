using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.NavVolume;

internal readonly struct FlightAvoidance
{
    private readonly Vector3 _center;
    private readonly float _minimumSquared;
    public bool Active { get; }

    public FlightAvoidance(Vector3 origin, Vector3 center, float radius)
    {
        _center = center;
        Active = radius > 0;
        var d = origin - center;
        _minimumSquared = MathF.Min(radius * radius, d.X * d.X + d.Z * d.Z);
    }

    public bool Contains(Vector3 point)
    {
        var offset = point - _center;
        return Active && offset.X * offset.X + offset.Z * offset.Z + .001f < _minimumSquared;
    }

    public bool Blocks(Vector3 a, Vector3 b)
    {
        if (!Active)
            return false;
        var direction = b - a;
        var offset = _center - a;
        float length = direction.X * direction.X + direction.Z * direction.Z;
        float projection = offset.X * direction.X + offset.Z * direction.Z;
        float t = length < 1e-6f ? 0 : Math.Clamp(projection / length, 0, 1);
        return Contains(a + direction * t);
    }

    public Vector3[]? Detour(Vector3 from, Vector3 to)
    {
        float radius = MathF.Sqrt(_minimumSquared) * 1.02f;
        if (radius < .1f)
            return null;

        var start = Project(from, radius);
        var end = Project(to, radius);
        Span<Vector3> first = stackalloc Vector3[2];
        Span<Vector3> last = stackalloc Vector3[2];
        if (!Tangents(start, radius, first) || !Tangents(end, radius, last))
            return null;

        Span<Vector3> candidate = stackalloc Vector3[20];
        Span<Vector3> best = stackalloc Vector3[20];
        int used = 0;
        float shortest = float.MaxValue;
        foreach (var entry in first)
        foreach (var exit in last)
        {
            int n = 0;
            candidate[n++] = from;
            if ((from - start).LengthSquared() > .01f)
                candidate[n++] = start;
            candidate[n++] = entry;
            n += Arc(entry, exit, radius, candidate[n..]);
            candidate[n++] = exit;
            if ((end - to).LengthSquared() > .01f)
                candidate[n++] = end;
            candidate[n++] = to;
            float cost = Length(candidate[..n]);
            if (cost < shortest)
            {
                shortest = cost;
                used = n;
                candidate[..n].CopyTo(best);
            }
        }
        return used == 0 ? null : best[..used].ToArray();
    }

    private float Length(ReadOnlySpan<Vector3> points)
    {
        float result = 0;
        for (int i = 1; i < points.Length; i++)
        {
            if (Blocks(points[i - 1], points[i]))
                return float.PositiveInfinity;
            result += (points[i] - points[i - 1]).Length();
        }
        return result;
    }

    private Vector3 Project(Vector3 point, float radius)
    {
        var d = point - _center;
        float length = d.X * d.X + d.Z * d.Z;
        if (length >= _minimumSquared)
            return point;
        if (length < 1e-6f)
            return new(_center.X + radius, point.Y, _center.Z);
        float scale = radius / MathF.Sqrt(length);
        return new(_center.X + d.X * scale, point.Y, _center.Z + d.Z * scale);
    }

    private bool Tangents(Vector3 point, float radius, Span<Vector3> pair)
    {
        var d = point - _center;
        float squared = d.X * d.X + d.Z * d.Z;
        float r2 = radius * radius;
        if (squared <= r2 + .001f)
            return false;
        float along = r2 / squared;
        float across = radius * MathF.Sqrt(squared - r2) / squared;
        float x = _center.X + along * d.X, z = _center.Z + along * d.Z;
        pair[0] = new(x - across * d.Z, point.Y, z + across * d.X);
        pair[1] = new(x + across * d.Z, point.Y, z - across * d.X);
        return true;
    }

    private int Arc(Vector3 a, Vector3 b, float radius, Span<Vector3> points)
    {
        float start = MathF.Atan2(a.Z - _center.Z, a.X - _center.X);
        float turn = MathF.Atan2(b.Z - _center.Z, b.X - _center.X) - start;
        if (turn < 0)
            turn += MathF.Tau;
        float reverse = turn - MathF.Tau;
        if (MathF.Abs(reverse) < turn)
            turn = reverse;
        int segments = Math.Max(1, (int)MathF.Ceiling(MathF.Abs(turn) / (MathF.PI / 12)));
        for (int i = 1; i < segments; i++)
        {
            float t = (float)i / segments;
            float angle = start + turn * t;
            points[i - 1] = new(_center.X + radius * MathF.Cos(angle),
                a.Y + (b.Y - a.Y) * t, _center.Z + radius * MathF.Sin(angle));
        }
        return segments - 1;
    }
}
