using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using MappingTheRealm.Navigation.Render;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

public sealed partial class WorldOverlay
{
    private Vector3 Project(Vector4 clip)
    {
        float reciprocal = 1 / clip.W;
        float x = 0.5f * ViewportSize.X * (1 + clip.X * reciprocal);
        float y = 0.5f * ViewportSize.Y * (1 - clip.Y * reciprocal);
        return new(x + offset.X, y + offset.Y, Math.Clamp(clip.Z * reciprocal, 0, 1));
    }

    public void DrawWorldLine(Vector3 start, Vector3 end, uint color, int thickness = 1)
        => Edge(Vertex(start), Vertex(end), color, thickness);

    internal readonly record struct OverlayVertex(Vector3 World, Vector4 Clip, Vector3 Screen, int Outside);

    internal OverlayVertex Vertex(Vector3 point)
    {
        var clip = Vector4.Transform(point, ViewProj);
        if (!float.IsFinite(clip.X) || !float.IsFinite(clip.Y) || !float.IsFinite(clip.Z) || !float.IsFinite(clip.W))
            return new(point, clip, default, -1);
        int outside = (clip.X < -clip.W ? 1 : 0) | (clip.X > clip.W ? 2 : 0) |
            (clip.Y < -clip.W ? 4 : 0) | (clip.Y > clip.W ? 8 : 0) |
            (clip.Z < 0 ? 16 : 0) | (clip.Z >= clip.W ? 32 : 0);
        if (outside == 0 && clip.W <= 0)
            return new(point, clip, default, -1);
        return new(point, clip, outside == 0 ? Project(clip) : default, outside);
    }

    private static float PlaneDistance(Vector4 clip, int plane) => plane switch
    {
        1 => clip.W + clip.X,
        2 => clip.W - clip.X,
        4 => clip.W + clip.Y,
        8 => clip.W - clip.Y,
        16 => clip.Z,
        _ => clip.W - clip.Z
    };

    private bool ProjectEdge(in OverlayVertex start, in OverlayVertex end,
        out Vector3 from, out Vector3 to, out float first, out float last)
    {
        from = start.Screen;
        to = end.Screen;
        first = 0;
        last = 1;
        if (start.Outside < 0 || end.Outside < 0 || (start.Outside & end.Outside) != 0)
            return false;

        int planes = start.Outside | end.Outside;
        for (int plane = 1; plane <= planes; plane <<= 1)
        {
            if ((planes & plane) == 0) continue;
            float a = PlaneDistance(start.Clip, plane);
            float b = PlaneDistance(end.Clip, plane);
            float t = a / (a - b);
            if ((start.Outside & plane) != 0) first = Math.Max(first, t);
            else last = Math.Min(last, t);
        }

        if (first >= last) return false;
        if (start.Outside != 0)
        {
            var clipped = Vector4.Lerp(start.Clip, end.Clip, first);
            if (!(clipped.W > 0)) return false;
            from = Project(clipped);
        }
        if (end.Outside != 0)
        {
            var clipped = Vector4.Lerp(start.Clip, end.Clip, last);
            if (!(clipped.W > 0)) return false;
            to = Project(clipped);
        }
        return true;
    }

    internal void Marker(in OverlayVertex point, float radius, uint color, OverlayShape shape = OverlayShape.Circle)
    {
        if (point.Outside == 0) circles.Add((point.Screen, radius, color, shape));
    }

    internal void Heart(in OverlayVertex point, float radius, uint color) => Marker(point, radius, color, OverlayShape.Heart);

    internal void Edge(in OverlayVertex start, in OverlayVertex end, uint color, int thickness = 1)
    {
        if (ProjectEdge(start, end, out var from, out var to, out _, out _))
            lines.Add((from, to, color, thickness));
    }

    internal int LineCount => lines.Count;

    internal void FillRouteGradient(int first, Func<float, uint> color)
    {
        var end = lines.Count;
        float Length(int i) => new Vector2(lines[i].To.X - lines[i].From.X, lines[i].To.Y - lines[i].From.Y).Length();
        var total = 0f;
        for (var i = first; i < end; i++) total += Length(i);
        if (!(total > 0) || !float.IsFinite(total)) return;

        var repeats = MathF.Max(1, MathF.Round(total / 280));
        var distance = 0f;
        for (var i = first; i < end; i++)
        {
            var line = lines[i];
            var length = Length(i);
            var count = Math.Clamp((int)MathF.Ceiling(length / 3), 1, 512);
            var from = line.From;
            for (var j = 1; j <= count; j++)
            {
                var to = j == count ? line.To : Vector3.Lerp(line.From, line.To, (float)j / count);
                var t = (distance + length * (j - 0.5f) / count) * repeats / total;
                lines.Add((from, to, color(t - MathF.Floor(t)), 3));
                from = to;
            }
            distance += length;
        }
    }

    internal void RouteEdge(in OverlayVertex start, in OverlayVertex end, uint? accent, uint ink, uint light)
    {
        if (!ProjectEdge(start, end, out var a, out var b, out float first, out float last)) return;
        if (accent is { } solid) lines.Add((a, b, solid, 3));
        var delta = b - a;
        float length = new Vector2(delta.X, delta.Y).Length();
        float worldLength = Vector3.Distance(start.World, end.World);
        if (!(length >= 64) || !float.IsFinite(length) || !float.IsFinite(worldLength)) return;

        var forward = delta / length;
        var wing = new Vector3(-forward.Y, forward.X, 0) * 6;
        float spacing = Math.Max(8, worldLength / 256);
        float endOffset = Math.Min(spacing * 0.5f, worldLength * 0.5f);
        int firstArrow = Math.Max(0, (int)MathF.Ceiling(((1 - last) * worldLength - endOffset) / spacing));
        float lastArrow = ((1 - first) * worldLength - endOffset) / spacing;
        float previous = -48;
        for (int i = firstArrow; i <= lastArrow; i++)
        {
            var tip = Project(Vector4.Lerp(end.Clip, start.Clip, (endOffset + i * spacing) / worldLength));
            float along = (b.X - tip.X) * forward.X + (b.Y - tip.Y) * forward.Y;
            if (along < 12 || along > length - 12 || along - previous < 60) continue;
            previous = along;
            var tail = tip - forward * 8;
            lines.Add((tail + wing, tip, ink, 6));
            lines.Add((tail - wing, tip, ink, 6));
            lines.Add((tail + wing, tip, light, 3));
            lines.Add((tail - wing, tip, light, 3));
        }
    }

    // Spacing and crowding gap at intensity 1; higher intensity divides both.
    private const float SparkleSpacing = 2.5f;
    private const float SparkleMinScreenGap = 10;
    private const long SparkleDriftMs = 1200;
    private const long SparkleTwinkleMs = 1600;
    private const float RainbowLength = 40;
    private const float SparkleSideScatter = 1.2f;
    private const float SparkleLiftScatter = 0.5f;

    // Sparkles sit at fixed route distances, so the trail stays put in the world and only drifts towards the goal.
    private float SparkleEdge(OverlayVertex start, OverlayVertex end, float travelled, float intensity, Func<float, uint> color, uint ink, uint light)
    {
        float worldLength = Vector3.Distance(start.World, end.World);
        if (!(worldLength > 0) || !float.IsFinite(worldLength)) return travelled;
        if (!ProjectEdge(start, end, out _, out _, out float first, out float last)) return travelled + worldLength;

        var along = end.World - start.World;
        var sideways = new Vector3(-along.Z, 0, along.X);
        sideways = sideways.LengthSquared() > 0 ? Vector3.Normalize(sideways) : Vector3.UnitX;
        float spacing = SparkleSpacing / intensity;
        long driftCycles = Environment.TickCount64 / SparkleDriftMs;
        float drift = Environment.TickCount64 % SparkleDriftMs / (float)SparkleDriftMs;
        float twinkle = Environment.TickCount64 % SparkleTwinkleMs / (float)SparkleTwinkleMs;
        int firstSparkle = (int)MathF.Ceiling((travelled + first * worldLength) / spacing - drift);
        float lastSparkle = (travelled + last * worldLength) / spacing - drift;
        for (int index = firstSparkle; index <= lastSparkle; index++)
        {
            // Each drift cycle moves every sparkle up one index, so this stays the same for a sparkle's whole life.
            long sparkleId = index - driftCycles;
            float distance = (index + drift) * spacing;
            var onPath = SparkleAt(distance);
            var next = SparkleAt(distance + spacing);
            var screenSpacing = new Vector2(next.X - onPath.X, next.Y - onPath.Y).Length();
            if ((sparkleId & (ThinningStride(screenSpacing, SparkleMinScreenGap / intensity) - 1)) != 0) continue;

            // Cubed so most sparkles hug the path and only a few stray out.
            float stray = MathF.Pow(SignedNoise(sparkleId, 1), 3);
            var scattered = Vector3.Lerp(start.World, end.World, (distance - travelled) / worldLength)
                + sideways * (stray * SparkleSideScatter)
                + Vector3.UnitY * (MathF.Abs(stray) * SignedNoise(sparkleId, 2) * SparkleLiftScatter);
            var vertex = Vertex(scattered);
            if (vertex.Outside != 0) continue;

            float radius = (5 + 2.5f * MathF.Sin(MathF.Tau * (twinkle + sparkleId * 0.618f))) * (1 - 0.4f * MathF.Abs(stray));
            float hue = distance / RainbowLength;
            circles.Add((vertex.Screen, radius + 2.5f, ink, OverlayShape.Sparkle));
            circles.Add((vertex.Screen, radius, color(hue - MathF.Floor(hue)), OverlayShape.Sparkle));
            circles.Add((vertex.Screen, radius * 0.25f, light, OverlayShape.Circle));
        }
        return travelled + worldLength;

        Vector3 SparkleAt(float distance) => Project(Vector4.Lerp(start.Clip, end.Clip, (distance - travelled) / worldLength));
    }

    // Repeatable value in [-1, 1] per sparkle; salt picks an independent stream.
    private static float SignedNoise(long sparkleId, uint salt)
    {
        uint hash = unchecked((uint)sparkleId * 0x9E3779B9u ^ salt * 0x85EBCA6Bu);
        hash ^= hash >> 15;
        hash *= 0x2C1B3C6Du;
        hash ^= hash >> 12;
        return hash / (float)uint.MaxValue * 2 - 1;
    }

    // Keep every 2nd, 4th, ... sparkle where they would crowd together in the distance.
    private static int ThinningStride(float screenSpacing, float minScreenGap)
    {
        int stride = 1;
        while (stride < 64 && screenSpacing * stride < minScreenGap) stride <<= 1;
        return stride;
    }

    public void DrawWorldTriangle(Vector3 a, Vector3 b, Vector3 c, uint color, int thickness = 1)
    {
        var first = Vertex(a);
        var second = Vertex(b);
        var third = Vertex(c);
        Edge(first, second, color, thickness);
        Edge(second, third, color, thickness);
        Edge(third, first, color, thickness);
    }

    internal void DrawWorldQuad(Vector3 a, Vector3 b, Vector3 c, Vector3 d, uint color, int thickness = 1)
    {
        var first = Vertex(a);
        var second = Vertex(b);
        var third = Vertex(c);
        var fourth = Vertex(d);
        Edge(first, second, color, thickness);
        Edge(second, third, color, thickness);
        Edge(third, fourth, color, thickness);
        Edge(fourth, first, color, thickness);
    }

    public void DrawWorldAABB(AABB bounds, uint color, int thickness = 1)
        => DrawBounds((bounds.Min, bounds.Max), color, thickness);

    internal void DrawBounds((Vector3 min, Vector3 max) bounds, uint color, int thickness = 1)
    {
        var center = (bounds.min + bounds.max) * 0.5f;
        var extent = (bounds.max - bounds.min) * 0.5f;
        DrawWorldAABB(center, extent, color, thickness);
    }

    public void DrawWorldAABB(Vector3 origin, Vector3 halfSize, uint color, int thickness = 1)
    {
        var min = origin - halfSize;
        var max = origin + halfSize;
        Span<Vector3> corners = stackalloc Vector3[8];
        for (int i = 0; i < corners.Length; i++)
            corners[i] = new((i & 4) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 1) == 0 ? min.Z : max.Z);
        DrawBoxEdges(corners, color, thickness);
    }

    internal void DrawBoxEdges(ReadOnlySpan<Vector3> corners, uint color, int thickness = 1)
    {
        Span<OverlayVertex> vertices = stackalloc OverlayVertex[8];
        int outside = 63;
        for (int i = 0; i < vertices.Length; ++i)
        {
            vertices[i] = Vertex(corners[i]);
            outside &= vertices[i].Outside;
        }
        if (outside != 0) return;
        ReadOnlySpan<byte> pairs = [0,1, 1,5, 5,4, 4,0, 2,3, 3,7, 7,6, 6,2, 0,2, 1,3, 4,6, 5,7];
        for (int i = 0; i < pairs.Length; i += 2)
            Edge(vertices[pairs[i]], vertices[pairs[i + 1]], color, thickness);
    }

    public void DrawWorldSphere(Vector3 center, float radius, uint color, int thickness = 1)
    {
        var xz = Vertex(center + new Vector3(0, 0, radius));
        var yz = Vertex(center + new Vector3(0, radius, 0));
        var xy = Vertex(center + new Vector3(radius, 0, 0));
        foreach (var direction in OverlayCircle.WorldRing(radius))
        {
            Chord(ref xz, new(direction.X, 0, direction.Y));
            Chord(ref yz, new(0, direction.Y, direction.X));
            Chord(ref xy, new(direction.Y, direction.X, 0));
        }

        void Chord(ref OverlayVertex previous, Vector3 axis)
        {
            var next = Vertex(center + radius * axis);
            Edge(next, previous, color, thickness);
            previous = next;
        }
    }

    internal void DrawWorldCylinder(Matrix4x3 world, uint color)
    {
        var top = Vertex(world.TransformCoordinate(new(0, 1, 1)));
        var bottom = Vertex(world.TransformCoordinate(new(0, -1, 1)));
        foreach (var axis in OverlayCircle.WorldRing(world.Row0.Length()))
        {
            var upper = Vertex(world.TransformCoordinate(new(axis.X, 1, axis.Y)));
            var lower = Vertex(world.TransformCoordinate(new(axis.X, -1, axis.Y)));
            Edge(upper, top, color);
            Edge(lower, bottom, color);
            Edge(upper, lower, color);
            top = upper;
            bottom = lower;
        }
    }

    public void DrawWorldPointFilled(Vector3 position, float radius, uint color)
        => Marker(Vertex(position), radius, color);

    public void DrawWorldArrowPoint(Vector3 tip, Vector3 tail, float length, uint color, int thickness = 1)
    {
        var start = Vertex(tip);
        if (start.Outside != 0 || !ProjectEdge(start, Vertex(tail), out var point, out var end, out _, out _)) return;
        var projectedTail = end - point;
        var axis = new Vector2(projectedTail.X, projectedTail.Y);
        if (!(axis.LengthSquared() > 0)) return;
        var direction = new Vector3(Vector2.Normalize(axis) * length, 0);
        var wing = new Vector3(-direction.Y, direction.X, 0) * 0.5f;
        var middle = point + direction;
        lines.Add((point, middle + wing, color, thickness));
        lines.Add((point, middle - wing, color, thickness));
    }

    internal void RouteSegment(OverlayVertex start, OverlayVertex end, bool arc, bool outline, uint? accent, uint ink, uint light)
    {
        var previous = start;
        if (arc)
            for (int i = 1; i < 8; ++i)
                DrawTo(Vertex(ArcPoint(start.World, end.World, i / 8f)));
        DrawTo(end);

        void DrawTo(OverlayVertex next)
        {
            if (outline) Edge(previous, next, ink, 6);
            else RouteEdge(previous, next, accent, ink, light);
            previous = next;
        }
    }

    internal float SparkleSegment(OverlayVertex start, OverlayVertex end, bool arc, float travelled, float intensity, Func<float, uint> color, uint ink, uint light)
    {
        var previous = start;
        if (arc)
            for (int i = 1; i < 8; ++i)
                DrawTo(Vertex(ArcPoint(start.World, end.World, i / 8f)));
        DrawTo(end);
        return travelled;

        void DrawTo(OverlayVertex next)
        {
            travelled = SparkleEdge(previous, next, travelled, intensity, color, ink, light);
            previous = next;
        }
    }

    private static Vector3 ArcPoint(Vector3 start, Vector3 end, float t)
    {
        var point = Vector3.Lerp(start, end, t);
        point.Y += Vector3.Distance(start, end) * t * (1 - t);
        return point;
    }
}
