using MappingTheRealm.Navigation.Terrain;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation.Movement;

public readonly record struct Waypoint(Vector3 Position, WaypointKind Type = WaypointKind.Default, GroundTransfer? Transfer = null)
{
    internal bool BlendFlight { get; init; }
    internal bool BlendGround { get; init; }

    internal static int NearestSegment(List<Waypoint> path, Vector3 start, Vector3 position)
    {
        float nearest = 12f * 12f;
        int next = -1;
        for (int i = 0; i < path.Count; i++)
        {
            var end = path[i].Position;
            var delta = end - start;
            var length = delta.LengthSquared();
            var fraction = length > 0 ? Math.Clamp(Vector3.Dot(position - start, delta) / length, 0f, 1f) : 0f;
            var distance = Vector3.DistanceSquared(position, start + delta * fraction);
            if (distance <= nearest)
            {
                nearest = distance;
                next = i;
            }
            start = end;
        }
        return next;
    }

    public void Deconstruct(out Vector3 position, out WaypointKind type) => (position, type) = (Position, Type);
}
