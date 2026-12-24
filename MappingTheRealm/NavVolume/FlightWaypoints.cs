using System.Collections.Generic;
using System.Numerics;
using Point = MappingTheRealm.Navigation.NavVolume.VoxelPathfind.PathPoint;

namespace MappingTheRealm.Navigation.NavVolume;

internal static class FlightWaypoints
{
    internal static List<Movement.Waypoint> Assemble(List<Point> path,
        Vector3 originalStart, Vector3 start, Vector3 approach, Vector3 destination, bool allowBlending = true)
    {
        bool escape = originalStart != start;
        bool land = destination != approach;
        var result = new List<Movement.Waypoint>(path.Count + 1 + (escape ? 1 : 0) + (land ? 1 : 0));
        if (escape)
            result.Add(new(originalStart));

        for (int i = 0; i < path.Count; ++i)
        {
            var point = path[i];
            var target = point.p;
            if (point.area == WaypointKind.ClientPathEnd)
                target = i + 1 < path.Count ? path[i + 1].p : approach;
            result.Add(new(target, point.area) { BlendFlight = allowBlending && point.Rounded });
        }

        result.Add(new(approach));
        if (land)
            result.Add(new(destination));
        return result;
    }
}
