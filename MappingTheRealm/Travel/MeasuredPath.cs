using MappingTheRealm.Navigation.Movement;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm;

internal sealed class MeasuredPath : List<Vector3>, IWalkingEndpoint
{
    internal List<Waypoint> Route { get; }
    internal object Scene { get; }
    private readonly bool endsOnGround;
    internal bool IncludesDive { get; }

    public bool HasMeasuredGroundEnd => endsOnGround && Count > 0 && Count == Route.Count &&
        this[^1] == Route[^1].Position;

    public bool EndsWithTransfer => HasMeasuredGroundEnd && Count >= 2 &&
        this[^2] == Route[^2].Position && Route[^2].Transfer?.Landing == this[^1];

    internal MeasuredPath(List<Waypoint> route, object scene) : base(route.Count)
    {
        Route = route;
        Scene = scene;
        CollectionsMarshal.SetCount(this, route.Count);
        var source = CollectionsMarshal.AsSpan(route);
        var target = CollectionsMarshal.AsSpan(this);
        endsOnGround = route is GroundRoute;
        for (int i = 0; i < source.Length; i++)
        {
            target[i] = source[i].Position;
            if (source[i].Type == Navigation.WaypointKind.Dive)
            {
                IncludesDive = true;
                endsOnGround = false;
            }
            else if (source[i].Type == Navigation.WaypointKind.Surface)
                endsOnGround = route is GroundRoute;
        }
    }

    internal bool Apply()
    {
        var points = CollectionsMarshal.AsSpan(Route);
        var positions = CollectionsMarshal.AsSpan(this);
        if (positions.IsEmpty || positions.Length > points.Length || points[positions.Length - 1].Transfer != null)
            return false;
        for (int i = 0; i < positions.Length; ++i)
            if (!points[i].Position.Equals(positions[i]))
                return false;
        if (points.Length != positions.Length)
            Route.RemoveRange(positions.Length, points.Length - positions.Length);
        return true;
    }
}
