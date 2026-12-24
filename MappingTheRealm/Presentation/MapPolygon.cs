using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal sealed class MapPolygon
{
    internal List<Vector2> Corners { get; } = [];

    internal bool IsAtStart(Vector2 mouse, Func<Vector2, Vector2> screen, float radius) =>
        Corners.Count > 0 && Vector2.DistanceSquared(mouse, screen(Corners[0])) <= radius * radius;

    internal bool Click(Vector2 corner, Vector2 mouse, Func<Vector2, Vector2> screen, float radius)
    {
        if (IsAtStart(mouse, screen, radius)) return true;
        if (Corners.Count < 64) Corners.Add(corner);
        return false;
    }
}
