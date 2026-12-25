using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Transfers;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed class FurnitureCollision
{
    internal static readonly Aabb Region = new(new(-1e9f), new(1e9f));
    internal readonly object Version = new();
    internal readonly IReadOnlyList<SoupInput> Inputs;
    internal readonly IReadOnlyList<SoupInput> Exteriors;
    private readonly Dictionary<uint, Aabb> plots = [];
    private readonly BodyQueries body;
    private static readonly JumpPhysics Physics = new();

    private FurnitureCollision(IReadOnlyList<SoupInput> inputs, CollisionSoup soup, IReadOnlyList<SoupInput> exteriors)
    {
        Inputs = inputs;
        Exteriors = exteriors;
        foreach (var part in exteriors)
        {
            var id = (uint)(part.Instance.Key >> 32);
            plots[id] = plots.GetValueOrDefault(id, Aabb.Empty).Union(part.Instance.Bounds);
        }
        body = new(soup, new CollisionBvh(soup), GroundTiles.Body);
    }

    internal static FurnitureCollision? Create(IReadOnlyList<SoupInput> inputs, IReadOnlyList<SoupInput>? exteriors = null)
    {
        var soup = GroundSoupAdapter.Build(inputs, Region, GroundTiles.Body).Body;
        return soup.Count == 0 ? null : new(inputs, soup, exteriors ?? []);
    }

    internal List<(Vector2 Min, Vector2 Max)> EndpointPlots(Vector3 start, Vector3 to)
    {
        List<(Vector2, Vector2)> areas = [];
        foreach (var bounds in plots.Values)
        {
            var plot = bounds.Expand(1);
            if (plot.Contains(start with { Y = plot.Center.Y }) || plot.Contains(to with { Y = plot.Center.Y }))
                areas.Add((new(plot.Min.X, plot.Min.Z), new(plot.Max.X, plot.Max.Z)));
        }
        return areas;
    }

    internal int FirstHit(Vector3 from, IReadOnlyList<Waypoint> path, bool checkTransfers = false)
    {
        var ground = (path is RouteCursor cursor ? cursor.Source : path) as GroundRoute;
        for (var i = 0; i < path.Count; i++)
        {
            var to = path[i].Position;
            if (i > 0 && path[i - 1].Transfer is { } transfer)
            {
                if (checkTransfers)
                {
                    var speed = transfer.Plan.Kind == TransferKind.Drop ? 0 : Physics.JumpSpeed;
                    var duration = Physics.FallTime(speed, to.Y - from.Y);
                    var steps = Math.Max(1, (int)MathF.Ceiling(duration * 30));
                    var previous = from;
                    for (int j = 1; j <= steps; j++)
                    {
                        var u = (float)j / steps;
                        var next = Vector3.Lerp(from, to, u);
                        if (j < steps) next.Y = from.Y + Physics.Height(duration * u, speed);
                        if (body.SweepFirstHit(previous, next, 0, out _, out _, out var hit)) return hit;
                        previous = next;
                    }
                }
            }
            else if (body.SweepFirstHit(from, to, 0, out _, out _, out var triangle))
            {
                if (ground?.Floor is not { } floor) return triangle;
                var hit = WalkHit(from, to, floor, triangle);
                if (hit >= 0) return hit;
            }
            from = to;
        }
        return -1;
    }

    private int WalkHit(Vector3 from, Vector3 to, Func<Vector3, float?> floor, int fallback)
    {
        var steps = (int)MathF.Ceiling(Vector3.Distance(from, to) / GroundTiles.Body.Radius);
        var previous = from;
        for (var i = 1; i < steps; i++)
        {
            var point = Vector3.Lerp(from, to, (float)i / steps);
            if (floor(point with { Y = previous.Y }) is not { } height) return fallback;
            point.Y = height;
            if (body.SweepFirstHit(previous, point, 0, out _, out _, out var hit)) return hit;
            previous = point;
        }
        if (MathF.Abs(previous.Y - to.Y) > GroundTiles.Body.StepHeight) return fallback;
        return body.SweepFirstHit(previous, to, 0, out _, out _, out var last) ? last : -1;
    }

    internal AvoidCut? Cut(NavWorld world, PointLocator locator, int triangle)
    {
        var soup = body.Soup;
        var bounds = soup.TriangleBounds[triangle];
        var player = GroundTiles.Body;
        int first = triangle, last = triangle;
        if ((soup.Flags[triangle] & TriangleFlags.Analytic) != 0)
        {
            var instance = soup.Instance[triangle];
            while (first > 0 && soup.Instance[first - 1] == instance) --first;
            while (last + 1 < soup.Count && soup.Instance[last + 1] == instance) ++last;
        }
        var vertices = new HashSet<Vector2>();
        for (int i = first; i <= last; i++)
        {
            bounds = bounds.Union(soup.TriangleBounds[i]);
            vertices.Add(new(soup.A[i].X, soup.A[i].Z));
            vertices.Add(new(soup.B[i].X, soup.B[i].Z));
            vertices.Add(new(soup.C[i].X, soup.C[i].Z));
        }
        var ring = Footprint(vertices, player.Radius);
        return AvoidCut.Create(world, locator, ring, bounds.Min.Y - player.CenterHeight - player.Radius,
            bounds.Max.Y - player.CenterHeight + player.Radius, GroundTiles.Settings.SeamHeightTolerance, out _);
    }

    private static Vector2[] Footprint(HashSet<Vector2> vertices, float radius)
    {
        var points = new Vector2[vertices.Count * AvoidCut.Sides];
        int index = 0;
        var outer = radius / MathF.Cos(MathF.PI / AvoidCut.Sides);
        for (int i = 0; i < AvoidCut.Sides; i++)
        {
            var angle = (2 * i + 1) * MathF.PI / AvoidCut.Sides;
            var offset = outer * new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            foreach (var vertex in vertices) points[index++] = vertex + offset;
        }
        Array.Sort(points, (p, q) => p.X == q.X ? p.Y.CompareTo(q.Y) : p.X.CompareTo(q.X));
        var hull = new List<Vector2>();
        foreach (var p in points) Append(p, 0);
        var lower = hull.Count - 1;
        for (int i = points.Length - 2; i >= 0; --i) Append(points[i], lower);
        hull.RemoveAt(hull.Count - 1);
        return hull.ToArray();

        void Append(Vector2 p, int start)
        {
            while (hull.Count >= start + 2)
            {
                var u = hull[^1] - hull[^2];
                var v = p - hull[^1];
                if (u.X * v.Y > u.Y * v.X) break;
                hull.RemoveAt(hull.Count - 1);
            }
            hull.Add(p);
        }
    }
}
