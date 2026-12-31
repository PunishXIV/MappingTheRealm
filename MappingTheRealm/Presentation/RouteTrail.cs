using MappingTheRealm.Navigation.Debug;
using MappingTheRealm.Navigation.Render;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal enum RouteStyle { Line, Sparkles, Hearts, Stars, Paws }

internal sealed class RouteTrail(WorldOverlay overlay, RouteStyle style, float density, float travelled,
    Func<float, uint> color, uint ink, uint light)
{
    internal const float MinDensity = 0.25f, MaxDensity = 4;

    private readonly record struct Look(OverlayShape Shape, float Radius, float Pulse, float Spacing, float ScreenGap, long DriftMs, long PulseMs, OverlayShape Core, float CoreScale);

    // Spacing and crowding gap at density 1; higher density divides both.
    private readonly Look look = style switch
    {
        RouteStyle.Hearts => new(OverlayShape.Heart, 7, 1.5f, 4, 48, 2400, 1200, OverlayShape.Heart, 0.4f),
        RouteStyle.Stars => new(OverlayShape.Star, 8, 2, 3.5f, 44, 1800, 1800, OverlayShape.Star, 0.4f),
        RouteStyle.Paws => new(OverlayShape.Paw, 9, 1, 4, 52, 2800, 1600, OverlayShape.Circle, 0),
        _ => new(OverlayShape.Sparkle, 5, 2.5f, 2.5f, 10, 1200, 1600, OverlayShape.Circle, 0.25f)
    };

    private const float RainbowLength = 40;
    private const float SideScatter = 1.2f;
    private const float LiftScatter = 0.5f;

    private readonly long now = Environment.TickCount64;

    internal void Segment(WorldOverlay.OverlayVertex start, WorldOverlay.OverlayVertex end, bool arc)
    {
        var previous = start;
        if (arc)
            for (int i = 1; i < 8; ++i)
                DrawTo(overlay.Vertex(WorldOverlay.ArcPoint(start.World, end.World, i / 8f)));
        DrawTo(end);

        void DrawTo(WorldOverlay.OverlayVertex next)
        {
            Edge(previous, next);
            previous = next;
        }
    }

    // Particles sit at fixed route distances, so the trail stays put in the world and only drifts towards the goal.
    private void Edge(WorldOverlay.OverlayVertex start, WorldOverlay.OverlayVertex end)
    {
        float worldLength = Vector3.Distance(start.World, end.World);
        if (!(worldLength > 0) || !float.IsFinite(worldLength)) return;
        float edgeStart = travelled;
        travelled += worldLength;
        if (!overlay.ProjectEdge(start, end, out _, out _, out float first, out float last)) return;

        var along = end.World - start.World;
        var sideways = new Vector3(-along.Z, 0, along.X);
        sideways = sideways.LengthSquared() > 0 ? Vector3.Normalize(sideways) : Vector3.UnitX;
        float spacing = look.Spacing / density;
        long driftCycles = now / look.DriftMs;
        float drift = now % look.DriftMs / (float)look.DriftMs;
        float pulse = now % look.PulseMs / (float)look.PulseMs;
        int firstParticle = (int)MathF.Ceiling((edgeStart + first * worldLength) / spacing - drift);
        float lastParticle = (edgeStart + last * worldLength) / spacing - drift;
        for (int index = firstParticle; index <= lastParticle; index++)
        {
            // Each drift cycle moves every particle up one index, so this stays the same for a particle's whole life.
            long id = index - driftCycles;
            float distance = (index + drift) * spacing;
            var onPath = OnPath(distance);
            var next = OnPath(distance + spacing);
            var screenSpacing = new Vector2(next.X - onPath.X, next.Y - onPath.Y).Length();
            if ((id & (ThinningStride(screenSpacing, look.ScreenGap / density) - 1)) != 0) continue;

            // Cubed so most particles hug the path and only a few stray out.
            float stray = MathF.Pow(SignedNoise(id, 1), 3);
            var vertex = overlay.Vertex(Vector3.Lerp(start.World, end.World, (distance - edgeStart) / worldLength)
                + sideways * (stray * SideScatter)
                + Vector3.UnitY * (MathF.Abs(stray) * SignedNoise(id, 2) * LiftScatter));

            float radius = (look.Radius + look.Pulse * MathF.Sin(MathF.Tau * (pulse + PulsePhase(id)))) * (1 - 0.4f * MathF.Abs(stray));
            float hue = distance / RainbowLength;
            overlay.Marker(vertex, radius + 2.5f, ink, look.Shape);
            overlay.Marker(vertex, radius, color(hue - MathF.Floor(hue)), look.Shape);
            overlay.Marker(vertex, radius * look.CoreScale, light, look.Core);
        }

        Vector3 OnPath(float distance) => overlay.Project(Vector4.Lerp(start.Clip, end.Clip, (distance - edgeStart) / worldLength));
    }

    private static float PulsePhase(long id) => unchecked((uint)id * 0x9E3779B9u) / (float)uint.MaxValue;

    // Repeatable value in [-1, 1] per particle; salt picks an independent stream.
    private static float SignedNoise(long id, uint salt)
    {
        uint hash = unchecked((uint)id * 0x9E3779B9u ^ salt * 0x85EBCA6Bu);
        hash ^= hash >> 15;
        hash *= 0x2C1B3C6Du;
        hash ^= hash >> 12;
        return hash / (float)uint.MaxValue * 2 - 1;
    }

    // Keep every 2nd, 4th, ... particle where they would crowd together in the distance.
    private static int ThinningStride(float screenSpacing, float minScreenGap)
    {
        int stride = 1;
        while (stride < 64 && screenSpacing * stride < minScreenGap) stride <<= 1;
        return stride;
    }
}
