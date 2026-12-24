using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Search;
using MappingTheRealm.Transfers;

namespace MappingTheRealm.Navigation.Terrain;

public static partial class GroundRoutes
{
    private const int MaxRideRounds = 256;
    private const float RideSpread = MathF.PI / 12;

    internal static RouteResult FindRide(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 to,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, Func<Aabb, BodyQueries?> collision, BodyParams body,
        JumpPhysics physics, float[] rates, IReadOnlySet<(int, int)>? excluded, float maxDrop, CancellationToken cancel)
    {
        static RouteResult None(string reason) => new(false, reason, [], 0, default, [], [], 0);

        if (!LocateStart(locator, ref from, out var start)) return None("start off mesh");
        var goal = locator.Locate(to, 2f);
        var end = to;
        if (goal == PolyRef.None && !locator.Nearest(to, new(5, 5), 5, out goal, out end)) return None("goal off mesh");

        var reach = PieceReach.Get(world);
        var filter = new TransferFilter(world, excluded, maxDrop, sprintReady: false, dropsOnly: true);
        var landings = new Dictionary<(int, int), (Vector3 Point, long Poly)?>();
        var points = new List<Vector3>();
        var transfers = new List<PathTransfer>();
        var plans = new List<JumpPlan>();
        var (at, poly, drops) = (from, start, 0);
        for (var round = 1; round <= MaxRideRounds; round++)
        {
            cancel.ThrowIfCancellationRequested();
            var path = reach.CanReach(poly, goal, filter.Allows, cancel)
                ? search.Find(world, at, poly, end, goal, filter.Allows, cancel: cancel) : GroundPath.NotFound(default);
            if (!path.Found)
            {
                if (drops == 0) return None(path.Stats.NodeLimitHit ? "node limit" : "no path");
                Restart(transfers.FindLast(static t => t.Kind == TransferKind.Drop));
                continue;
            }
            var legs = path.Transfers ?? [];
            var next = Array.FindIndex(legs, static t => t.Kind == TransferKind.Drop);
            (Vector3 Point, long Poly) landing = default;
            if (next >= 0)
            {
                var id = (legs[next].Tile, legs[next].Index);
                if (!landings.TryGetValue(id, out var known))
                    landings[id] = known = RideLanding(world, locator, reach, collision, body, physics, rates, legs[next], maxDrop, cancel);
                if (known is not { } found || transfers.Exists(t => (t.Tile, t.Index) == id))
                {
                    Restart(legs[next]);
                    continue;
                }
                landing = found;
            }
            var offset = points.Count;
            points.AddRange(next < 0 ? path.Points : path.Points.AsSpan(0, legs[next].Takeoff + 1));
            foreach (var leg in next < 0 ? legs : legs.AsSpan(0, next + 1))
            {
                transfers.Add(leg with { Takeoff = leg.Takeoff + offset });
                plans.Add(new(leg.Kind, 0, 0, leg.Direction));
            }
            if (next >= 0)
            {
                (at, poly) = landing;
                drops++;
                continue;
            }
            if (drops == 0) return None("no useful drop");
            var ride = new GroundPath(true, 0, [.. points], path.Stats, [.. transfers]);
            var (route, length, crosses) = Finish(ref ride, locator, end, to, blocked, [.. plans], collision, body);
            if (crosses) return None("crosses collider change");
            var walk = FindRoute(world, locator, search, from, to, blocked, false, null, null, null, null, cancel);
            return walk.Found && walk.Length <= length ? None("riding around is shorter")
                : new(true, "found", route, length, path.Stats, ride.Transfers ?? [], [.. plans], round);
        }
        return None("no safe drop");

        void Restart(PathTransfer failed)
        {
            filter.Failed.Add((failed.Tile, failed.Index));
            points.Clear();
            transfers.Clear();
            plans.Clear();
            (at, poly, drops) = (from, start, 0);
        }
    }

    private static (Vector3 Point, long Poly)? RideLanding(NavWorld world, PointLocator locator, PieceReach reach,
        Func<Aabb, BodyQueries?> collision, BodyParams body, JumpPhysics physics, float[] rates, PathTransfer drop,
        float maxDrop, CancellationToken cancel)
    {
        var stored = world.Tiles[drop.Tile].Transfers;
        var takeoff = stored.Takeoff[drop.Index];
        maxDrop = MathF.Min(maxDrop, takeoff.Y - stored.Landing[drop.Index].Y + ReplayMargin.X);
        var range = physics.RunSpeed * physics.FallTime(0, -maxDrop) + ReplayMargin.X;
        if (collision(new Aabb(takeoff - new Vector3(range, maxDrop + ReplayMargin.Y, range),
                takeoff + new Vector3(range, ReplayMargin.Y, range))) is not { } queries)
            return null;

        (Vector3 Point, long Poly)? landing = null;
        foreach (var speed in (ReadOnlySpan<float>)[physics.RunSpeed, physics.RunSpeed / 2])
        {
            var generator = new TransferGenerator(queries, body, physics with { RunSpeed = speed });
            foreach (var turn in (ReadOnlySpan<float>)[0, -RideSpread, RideSpread])
                foreach (var rate in rates)
                {
                    cancel.ThrowIfCancellationRequested();
                    var direction = Vector2.Transform(drop.Direction, Matrix3x2.CreateRotation(turn));
                    if (generator.DropLanding(takeoff, direction, maxDrop, rate) is not { } point ||
                        takeoff.Y - point.Y > maxDrop || TransferGenerator.InWater(queries, point) ||
                        locator.Locate(point, body.StepHeight) is var poly && poly == PolyRef.None ||
                        landing is { } first && !reach.CanWalk(poly, first.Poly, cancel))
                        return null;
                    landing ??= (point, poly);
                }
        }
        return landing;
    }
}
