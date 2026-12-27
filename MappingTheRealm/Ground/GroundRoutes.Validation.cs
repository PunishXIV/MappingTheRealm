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
    public const int MaxValidations = 16;
    private static readonly Vector3 ReplayMargin = new(3, 4, 3);

    public static ValidatedRoute FindValidated(NavWorld world, Func<Aabb, BodyQueries?> collision, BodyParams body,
        JumpPhysics physics, Vector3 from, long start, Vector3 to, long goal, float[]? rates, CancellationToken cancel,
        IReadOnlySet<(int, int)>? excluded = null, float maxDrop = 9f, bool sprintReady = false)
        => FindValidated(world, NewSearch(), collision, body, physics, from, start, to, goal, rates, excluded, maxDrop, cancel,
            sprintReady: sprintReady);

    private static ValidatedRoute FindValidated(NavWorld world, PolyanyaSearch search, Func<Aabb, BodyQueries?> collision,
        BodyParams body, JumpPhysics physics, Vector3 from, long start, Vector3 to, long goal, float[]? rates,
        IReadOnlySet<(int, int)>? excluded, float maxDrop, CancellationToken cancel,
        IReadOnlySet<(int Tile, int Index)>? fromRest = null, bool sprintReady = false, PointLocator? locator = null,
        bool dropsOnly = false)
    {
        ValidatedRoute? ordinary = null;
        if (sprintReady)
        {
            ordinary = FindValidated(world, search, collision, body, physics, from, start, to, goal, rates,
                excluded, maxDrop, cancel, fromRest, sprintReady: false, locator: locator);
            if (ordinary.Path.Found && ordinary.UnvalidatedTransfers.Length == 0)
                return ordinary;
        }
        var passed = new Dictionary<(int, int), (JumpPlan Plan, Vector3? Takeoff, Vector3 Landing)>();
        var filter = new TransferFilter(world, excluded, maxDrop, sprintReady, dropsOnly);
        var linksOnly = LinksOnly(world);
        List<RejectedTransfer>? rejected = null;
        var reach = PieceReach.Get(world);
        var rounds = 1;
        var nodeLimitHit = false;
        var walking = false;
        var path = reach.CanReach(start, goal, filter.Allows, cancel)
            ? search.Find(world, from, start, to, goal, filter.Allows, cancel: cancel)
            : GroundPath.NotFound(default);
        HashSet<(int, int)>? noFit = null;
        var permissive = false;
        for (var round = 0; ; round++)
        {
            if (path.Stats.NodeLimitHit)
            {
                nodeLimitHit = true;
                if (!walking)
                {
                    path = search.Find(world, from, start, to, goal, linksOnly, cancel: cancel);
                    rounds++;
                }
                break;
            }
            if (!path.Found)
            {
                if (dropsOnly || permissive || rejected is null)
                    break;
                foreach (var transfer in rejected)
                    if (transfer.Reason == "no fit")
                    {
                        (noFit ??= []).Add((transfer.Tile, transfer.Index));
                        filter.Failed.Remove((transfer.Tile, transfer.Index));
                    }
                if (noFit is null)
                    break;
                permissive = true;
                rounds++;
                path = reach.CanReach(start, goal, filter.Allows, cancel)
                    ? search.Find(world, from, start, to, goal, filter.Allows, cancel: cancel)
                    : GroundPath.NotFound(default);
                if (!path.Found)
                    continue;
            }
            if (path.Transfers is not { } used)
                break;
            var before = filter.Failed.Count;
            foreach (var t in used)
                if (t.Kind != TransferKind.Link && (!passed.TryGetValue((t.Tile, t.Index), out var prior) || prior.Takeoff != null) &&
                    (noFit is null || !noFit.Contains((t.Tile, t.Index))) &&
                    filter.Allows(t.Tile, t.Index))
                {
                    var transfers = world.Tiles[t.Tile].Transfers;
                    var takeoff = transfers.Takeoff[t.Index];
                    var landing = transfers.Landing[t.Index];
                    var region = new Aabb(Vector3.Min(takeoff, landing) - ReplayMargin, Vector3.Max(takeoff, landing) + ReplayMargin);
                    var queries = collision(region);
                    if (queries is not null && TransferGenerator.PressedInWater(queries, t.Kind, takeoff))
                    {
                        filter.Failed.Add((t.Tile, t.Index));
                        (rejected ??= []).Add(new(t.Tile, t.Index, t.Kind, takeoff, landing, "pressed in water"));
                        continue;
                    }
                    var stationary = fromRest?.Contains((t.Tile, t.Index)) == true;
                    var plan = queries is not null
                        ? new TransferGenerator(queries, body, physics).Fit(t.Kind, transfers.Rest[t.Index], takeoff, landing,
                            t.Direction, rates, fromRestOnly: stationary)
                        : null;
                    if (queries != null && t.Kind == TransferKind.Jump && landing.Y > takeoff.Y &&
                        (plan == null || plan.Value.LandingError > body.Radius) &&
                        queries.GroundSphereSupport(takeoff + new Vector3(t.Direction.X, 0, t.Direction.Y) *
                            (physics.RunSpeed * physics.WindUp), body.StepHeight, out var height) &&
                        height < takeoff.Y && height + physics.Apex < landing.Y)
                    {
                        var poly = sprintReady && !stationary && t.Takeoff > 0
                            ? (locator ??= new PointLocator(world)).Locate(takeoff, body.StepHeight) : PolyRef.None;
                        var target = SupportedLanding(queries, body, landing);
                        if (poly != PolyRef.None && locator != null && target is { } aim &&
                            locator.Locate(path.Points[t.Takeoff - 1], body.StepHeight) == poly &&
                            new TransferGenerator(queries, body, physics with { RunSpeed = JumpPhysics.SprintSpeed })
                                .JumpTo(world, locator, [poly], aim, body.Radius, [.. rates ?? [], 30, 60, 90, 120], 300,
                                    runningOnly: true, cancel, requireFooting: true) is { } alternative)
                            passed[(t.Tile, t.Index)] = (alternative.Plan with { Sprint = true }, alternative.Takeoff, aim);
                        else
                        {
                            filter.Failed.Add((t.Tile, t.Index));
                            (rejected ??= []).Add(new(t.Tile, t.Index, t.Kind, takeoff, landing, "above launch apex"));
                        }
                    }
                    else if (plan is { } fitted)
                        passed[(t.Tile, t.Index)] = (fitted, null, landing);
                    else
                    {
                        if (queries is null || !permissive)
                            filter.Failed.Add((t.Tile, t.Index));
                        else
                            (noFit ??= []).Add((t.Tile, t.Index));
                        (rejected ??= []).Add(new(t.Tile, t.Index, t.Kind, takeoff, landing,
                            queries is null ? "no collision" : "no fit"));
                    }
                }
            if (permissive)
            {
                if (filter.Failed.Count > before)
                    path = GroundPath.NotFound(path.Stats);
                break;
            }
            if (filter.Failed.Count == before)
                break;
            walking = round + 1 >= MaxValidations;
            path = !walking
                ? reach.CanReach(start, goal, filter.Allows, cancel)
                    ? search.Find(world, from, start, to, goal, filter.Allows, cancel: cancel)
                    : GroundPath.NotFound(default)
                : search.Find(world, from, start, to, goal, linksOnly, cancel: cancel);
            rounds++;
        }
        var plans = new JumpPlan[path.Transfers?.Length ?? 0];
        List<RejectedTransfer>? unvalidated = null;
        for (var i = 0; i < plans.Length; i++)
        {
            var transfer = path.Transfers![i];
            System.Diagnostics.Debug.Assert(sprintReady || transfer.Kind != TransferKind.SprintJump);
            if (transfer.Kind == TransferKind.Link)
                plans[i] = new JumpPlan(TransferKind.Link, 0, 0, transfer.Direction);
            else if (noFit is not null && noFit.Contains((transfer.Tile, transfer.Index)))
            {
                var stored = world.Tiles[transfer.Tile].Transfers;
                plans[i] = new JumpPlan(transfer.Kind == TransferKind.SprintJump ? TransferKind.Jump : transfer.Kind,
                    stored.Rest[transfer.Index], 0, transfer.Direction, transfer.Kind == TransferKind.SprintJump);
                (unvalidated ??= []).Add(new(transfer.Tile, transfer.Index, transfer.Kind,
                    stored.Takeoff[transfer.Index], stored.Landing[transfer.Index], "no fit"));
            }
            else
            {
                var fitted = passed[(transfer.Tile, transfer.Index)];
                plans[i] = fitted.Plan;
                if (fitted.Takeoff is { } earlier)
                {
                    path.Points[transfer.Takeoff] = earlier;
                    path.Points[transfer.Takeoff + 1] = fitted.Landing;
                }
            }
            if (physics.RunSpeed >= JumpPhysics.SprintSpeed && plans[i].Kind == TransferKind.Jump)
                plans[i] = plans[i] with { Sprint = true };
        }
        if (ordinary?.Path.Found == true && (!path.Found || ordinary.UnvalidatedTransfers.Length <= (unvalidated?.Count ?? 0)))
            return ordinary;
        return new(path, plans, rounds)
        {
            NodeLimitHit = nodeLimitHit || path.Stats.NodeLimitHit,
            RejectedTransfers = rejected?.ToArray() ?? [], UnvalidatedTransfers = unvalidated?.ToArray() ?? []
        };
    }

    internal static void AdjustLandingCorners(Vector3[] points, PathTransfer[] transfers, JumpPlan[] plans,
        Func<Aabb, BodyQueries?> collision, BodyParams body)
    {
        for (var i = 0; i < plans.Length; ++i)
        {
            if (!plans[i].StandingDistance.HasValue) continue;
            var corner = transfers[i].Takeoff + 2;
            var endOfWalk = i + 1 < plans.Length ? transfers[i + 1].Takeoff : points.Length - 1;
            if (corner >= endOfWalk) continue;
            var a = points[corner - 1];
            var b = points[corner];
            var c = points[corner + 1];
            if (Vector3.Distance(a, b) > 2 * body.Radius || Vector3.Distance(b, c) > TransferGenerator.RunUp * 4)
                continue;
            if (collision(new Aabb(a, a).Encapsulate(b).Encapsulate(c).Expand(2)) is { } queries)
                points[corner] = LandingCorner(queries, body, a, b, c);
        }
    }

    internal static Vector3 LandingCorner(BodyQueries queries, BodyParams body, Vector3 landing, Vector3 corner, Vector3 next)
    {
        var exit = (next - corner) with { Y = 0 };
        if (exit.LengthSquared() < body.Radius * body.Radius || corner.Y <= next.Y ||
            queries.NearestSupport(corner, Replay.NearMiss, out _)) return corner;
        var direction = Vector3.Normalize(exit);
        var incoming = (corner - landing) with { Y = 0 };
        var along = Vector3.Dot(incoming, direction);
        var back = Math.Min(body.Radius / 2, along * 0.5f);
        if (back <= Replay.NearMiss) return corner;
        var across = incoming - direction * along;
        var turn = corner - direction * back + across * 0.5f;
        if (!queries.GroundSphereSupport(turn + Vector3.UnitY * body.StepHeight, 2 * body.StepHeight, out turn.Y))
            return corner;
        return Supported(queries, landing, turn) && Supported(queries, turn, next) ? turn : corner;
    }

    private static bool Supported(BodyQueries queries, Vector3 start, Vector3 end)
    {
        if (!queries.SweepClear(start, end)) return false;
        var steps = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(start, end) / 0.1f));
        for (int j = 0; j <= steps; j++)
            if (!queries.StandingFace(Vector3.Lerp(start, end, j / (float)steps), 0.15f, out _)) return false;
        return true;
    }

    internal static Vector3[] RemoveBlockedApproachCorners(Vector3[] points, PathTransfer[] transfers,
        Func<Aabb, BodyQueries?> collision, BodyParams body)
    {
        for (var i = 0; i < transfers.Length; i++)
        {
            var at = transfers[i].Takeoff;
            if (transfers[i].Kind is TransferKind.Link or TransferKind.Drop || at < 2 ||
                i > 0 && transfers[i - 1].Takeoff + 1 >= at - 1) continue;
            var from = points[at - 2];
            var corner = points[at - 1];
            var takeoff = points[at];
            if (Vector3.Distance(corner, takeoff) > body.Radius || Vector3.Distance(from, takeoff) > body.Radius ||
                Vector3.Dot(corner - from, takeoff - corner) >= 0) continue;
            var queries = collision(new Aabb(from, from).Encapsulate(corner).Encapsulate(takeoff).Expand(2));
            if (queries == null || queries.Clear(corner) || !Supported(queries, from, takeoff)) continue;
            points = [.. points.AsSpan(0, at - 1), .. points.AsSpan(at)];
            for (var j = i; j < transfers.Length; j++)
                transfers[j] = transfers[j] with { Takeoff = transfers[j].Takeoff - 1 };
        }
        return points;
    }

    internal static ValidatedRoute RemoveJumpBacktracks(NavWorld world, PointLocator locator, PolyanyaSearch search,
        ValidatedRoute route, CancellationToken cancel)
    {
        var points = route.Path.Points;
        var legs = route.Path.Transfers!;
        var plans = route.Plans;
        for (var i = legs.Length - 2; i > 0; --i)
        {
            var first = legs[i - 1].Takeoff + 1;
            var last = legs[i + 1].Takeoff;
            if (legs[i].Kind is TransferKind.Link or TransferKind.Drop || first >= legs[i].Takeoff ||
                last <= legs[i].Takeoff + 1 || Vector3.Distance(points[first], points[last]) > TransferGenerator.RunUp)
                continue;
            var start = locator.Locate(points[first], GroundTiles.Body.StepHeight);
            var goal = locator.Locate(points[last], GroundTiles.Body.StepHeight);
            if (start == PolyRef.None || goal == PolyRef.None ||
                search.Find(world, points[first], start, points[last], goal, static (_, _) => false, cancel: cancel)
                    is not { Found: true, Points.Length: 2 }) continue;
            points = [.. points.AsSpan(0, first + 1), .. points.AsSpan(last)];
            legs = [.. legs.AsSpan(0, i), .. legs.AsSpan(i + 1)];
            plans = [.. plans.AsSpan(0, i), .. plans.AsSpan(i + 1)];
            for (var j = i; j < legs.Length; ++j)
                legs[j] = legs[j] with { Takeoff = legs[j].Takeoff - (last - first - 1) };
        }
        return points == route.Path.Points ? route :
            route with { Path = route.Path with { Points = points, Transfers = legs }, Plans = plans };
    }

    private static Vector3? SupportedLanding(BodyQueries queries, BodyParams body, Vector3 landing)
    {
        if (queries.NearestSupport(landing, body.StepHeight, out var y)) return landing with { Y = y };
        if (!queries.GroundSphereSupport(landing, body.StepHeight, out _, out var contact)) return null;
        var inward = (contact - landing) with { Y = 0 };
        if (inward.LengthSquared() < 1e-6f) return null;
        var target = contact + Vector3.Normalize(inward) * Replay.NearMiss;
        return queries.NearestSupport(target, body.StepHeight, out y) ? target with { Y = y } : null;
    }

    private sealed class TransferFilter(NavWorld world, IReadOnlySet<(int, int)>? excluded, float maxDrop, bool sprintReady,
        bool dropsOnly = false)
    {
        public readonly HashSet<(int, int)> Failed = [];
        public bool Allows(int tile, int index)
        {
            var transfers = world.Tiles[tile].Transfers;
            return (transfers.Kind[index] == TransferKind.Link ||
                    (!dropsOnly || transfers.Kind[index] == TransferKind.Drop) &&
                    (sprintReady || transfers.Kind[index] != TransferKind.SprintJump) &&
                    transfers.Takeoff[index].Y - transfers.Landing[index].Y <= maxDrop) &&
                (excluded is null || !excluded.Contains((tile, index))) && !Failed.Contains((tile, index));
        }
    }
}
