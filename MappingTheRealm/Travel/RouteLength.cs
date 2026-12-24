using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm;

internal static class RouteLength
{
    internal static float Measure(List<Vector3> path, Vector3 start, Vector3 destination, int? count = null)
    {
        var points = CollectionsMarshal.AsSpan(path);
        var length = 0f;
        foreach (var point in points[..(count ?? points.Length)])
        {
            length += Vector3.Distance(start, point);
            start = point;
        }
        return length + Vector3.Distance(start, destination);
    }
}
