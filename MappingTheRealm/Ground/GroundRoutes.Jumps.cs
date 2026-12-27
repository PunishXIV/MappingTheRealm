using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Search;
using MappingTheRealm.Transfers;

namespace MappingTheRealm.Navigation.Terrain;

public static partial class GroundRoutes
{
    private readonly record struct JumpPiece(int Id, List<long> Polygons, Vector3 Min, Vector3 Max, float Distance);

    private readonly record struct JumpKey(int Piece, Vector3 Target, BodyParams Body, JumpPhysics Physics,
        float Fastest, float DropLimit, bool Chain, bool RunningOnly);
    private sealed record JumpEntry(object Version, float[] Rates, (Vector3 Takeoff, long Poly, JumpPlan Plan)? Result);
    private static readonly ConditionalWeakTable<NavWorld, Dictionary<JumpKey, JumpEntry>> PointJumps = new();

    public static RouteResult FindJump(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 target,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, Func<Aabb, BodyQueries?> collision, BodyParams body,
        JumpPhysics physics, float[] rates, bool sprintReady, CancellationToken cancel, float maxDrop = 9f,
        Func<object?>? collisionVersion = null) =>
        FindPointJump(world, locator, search, from, target, blocked, collision, body, physics, rates, sprintReady,
            maxDrop, collisionVersion, null, null, null, cancel, automatic: false);

    private static RouteResult FindPointJump(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 target,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, Func<Aabb, BodyQueries?> collision, BodyParams body,
        JumpPhysics physics, float[] rates, bool sprintReady, float maxDrop, Func<object?>? collisionVersion,
        bool[]? allowedSources, IReadOnlySet<(int, int)>? excluded, IReadOnlySet<(int, int)>? fromRest, CancellationToken cancel,
        bool automatic = true)
    {
        var watch = Stopwatch.StartNew();
        var start = locator.Locate(from, 2f);
        if (start == PolyRef.None && !locator.Nearest(from, new(2, 2), 3, out start, out from))
            return new(false, "start off mesh", [], 0, default, [], [], 0);

        var reach = PieceReach.Get(world);
        var startPiece = reach.PieceOf(start);
        var sprint = sprintReady && physics.RunSpeed < 7.8f;
        var fastest = sprint ? physics with { RunSpeed = 7.8f } : physics;
        var pieces = new List<JumpPiece>();
        var slots = new Dictionary<int, int>();
        bool[]? reachable = null;
        var targetXZ = new Vector2(target.X, target.Z);
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var tile = world.Tiles[t];
            if (tile.PolyCount == 0)
                continue;
            cancel.ThrowIfCancellationRequested();
            var nearest = Vector2.Clamp(targetXZ, new(tile.BoundsMin.X, tile.BoundsMin.Z),
                new(tile.BoundsMax.X, tile.BoundsMax.Z));
            if (Vector2.Distance(nearest, targetXZ) >
                TransferGenerator.JumpReachLimit(fastest, body, target.Y - tile.BoundsMax.Y))
                continue;

            for (var p = 0; p < tile.PolyCount; p++)
            {
                cancel.ThrowIfCancellationRequested();
                var (minX, maxX, minZ, maxZ) = locator.PolygonBounds(t, p);
                var distance = Vector2.Distance(Vector2.Clamp(targetXZ, new(minX, minZ), new(maxX, maxZ)), targetXZ);
                var top = tile.PolyMaxY[p];
                if (distance > TransferGenerator.JumpReach(fastest, body, target.Y - top) &&
                    (top == tile.PolyMinY[p] || distance > TransferGenerator.JumpReach(fastest, body, target.Y - tile.PolyMinY[p])))
                    continue;
                var poly = PolyRef.Make(t, p);
                var id = reach.PieceOf(poly);
                if (automatic && tile.PolyMinY[p] - target.Y > maxDrop) continue;
                if (allowedSources != null)
                {
                    if (!allowedSources[id])
                        continue;
                }
                else if (id != startPiece)
                {
                    reachable ??= reach.Reached([start], AllTransfers, cancel);
                    if (!reachable[id])
                        continue;
                }
                if (!slots.TryGetValue(id, out var slot))
                {
                    pieces.Add(new(id, [poly], new(minX, tile.PolyMinY[p], minZ),
                        new(maxX, tile.PolyMaxY[p], maxZ), distance));
                    slots.Add(id, pieces.Count - 1);
                }
                else
                {
                    var piece = pieces[slot];
                    piece.Polygons.Add(poly);
                    pieces[slot] = piece with
                    {
                        Min = Vector3.Min(piece.Min, new(minX, tile.PolyMinY[p], minZ)),
                        Max = Vector3.Max(piece.Max, new(maxX, tile.PolyMaxY[p], maxZ)),
                        Distance = MathF.Min(piece.Distance, distance)
                    };
                }
            }
        }
        pieces.Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
        for (var i = 1; i < pieces.Count; i++)
            if (pieces[i].Id == startPiece)
            {
                var own = pieces[i];
                pieces.RemoveAt(i);
                pieces.Insert(0, own);
                break;
            }
        var count = Math.Min(16, pieces.Count);
        var cached = new (object? Version, BodyQueries? Queries)[count];
        var jumps = collisionVersion == null ? null : PointJumps.GetOrCreateValue(world);
        var noRoute = false;
        var nodeLimitHit = false;
        for (var pass = 0; pass < (sprint ? 4 : 2); pass++)
        {
            var useSprint = pass >= 2;
            var speed = useSprint ? JumpPhysics.SprintSpeed : physics.RunSpeed;
            for (var i = 0; i < count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var piece = pieces[i];
                var deep = allowedSources != null && piece.Max.Y - target.Y > TransferGenerator.JumpDownLimit;
                var padding = deep ? ApproachLength + body.Radius : 4f;
                var region = new Aabb(Vector3.Min(piece.Min, target) - new Vector3(padding, 3, padding),
                    Vector3.Max(piece.Max, target) + new Vector3(padding, 4, padding));
                var version = collisionVersion?.Invoke();
                var jumpPhysics = physics with { RunSpeed = speed };
                var key = new JumpKey(piece.Id, target, body, jumpPhysics, fastest.RunSpeed,
                    automatic ? maxDrop : float.PositiveInfinity, allowedSources != null, pass % 2 == 0);
                JumpEntry? entry = null;
                if (jumps != null && version != null)
                    lock (jumps)
                        if (jumps.TryGetValue(key, out var saved) && ReferenceEquals(saved.Version, version))
                            entry = saved;
                var reuse = entry != null && rates.AsSpan().SequenceEqual(entry.Rates);
                var result = entry?.Result;
                if (reuse && result == null) continue;
                var queries = version != null && ReferenceEquals(version, cached[i].Version)
                    ? cached[i].Queries : null;
                if ((!reuse || deep) && queries == null)
                {
                    queries = collision(region);
                    if (queries == null) continue;
                    if (version != null) cached[i] = (version, queries);
                }
                if (!reuse)
                {
                    var generator = new TransferGenerator(queries!, body, jumpPhysics);
                    (Vector3 Takeoff, long Poly, JumpPlan Plan)? Try(List<long> polygons) =>
                        generator.JumpTo(world, locator, polygons, target, deep ? 0.2f : 0.5f, rates,
                            key.Chain ? 48 : 3000, key.RunningOnly, cancel, deep);

                    result = result is { } prior && piece.Polygons.Count > 1 ? Try([prior.Poly]) : null;
                    result ??= Try(piece.Polygons);
                    if (jumps != null && version != null)
                        lock (jumps)
                        {
                            if (jumps.Count >= 256) jumps.Clear();
                            jumps[key] = new(version, [.. rates], result);
                        }
                }
                if (result is not { } found) continue;
                if (automatic && found.Takeoff.Y - target.Y > maxDrop)
                    continue;
                var route = FindRoute(world, locator, search, from, found.Takeoff, blocked, true, collision,
                    body, physics, rates, cancel, excluded, maxDrop, fromRest, sprintReady);
                if (!route.Found || CrossesChange(route.Points[^1], target, blocked) ||
                    deep && !SupportedApproach(queries!, region, locator, route, found.Takeoff, target))
                {
                    noRoute = true;
                    nodeLimitHit |= route.NodeLimitHit;
                    continue;
                }
                var plan = found.Plan with { Sprint = useSprint ||
                    speed >= JumpPhysics.SprintSpeed && found.Plan.Kind == TransferKind.Jump };
                var transfer = new PathTransfer(route.Points.Length - 1, plan.Kind, plan.Direction, -1, -1);
                var reason = string.Create(CultureInfo.InvariantCulture,
                    $"found: {plan.Kind} from {plan.Rest:0.###} m, lands within {plan.LandingError:F2} m, " +
                    $"{found.Takeoff.Y - target.Y:F1} m down{(plan.Sprint ? ", with Sprint" : "")}, {count} pieces, {watch.ElapsedMilliseconds} ms");
                return new(true, reason, [.. route.Points, target],
                    route.Length + Vector2.Distance(new(found.Takeoff.X, found.Takeoff.Z), targetXZ), route.Stats,
                    [.. route.Transfers, transfer], [.. route.Plans, plan], route.Rounds)
                    { NodeLimitHit = nodeLimitHit || route.NodeLimitHit };
            }
        }
        return new(false, noRoute ? "no route to the takeoff" :
            $"no jump lands there ({count} pieces, {watch.ElapsedMilliseconds} ms{(sprint ? ", Sprint too" : "")})",
            [], 0, default, [], [], 0) { NodeLimitHit = nodeLimitHit };
    }

    private const float ApproachLength = 12f;

    private static bool SupportedApproach(BodyQueries queries, Aabb region, PointLocator locator, in RouteResult route,
        Vector3 takeoff, Vector3 landing)
    {
        var heights = new List<float>();
        bool Supported(Vector3 point)
        {
            queries.Supports(point.X, point.Z, point.Y - 0.2f, point.Y + 0.2f, heights);
            return heights.Count > 0;
        }
        var direction = Vector3.Normalize((landing - takeoff) with { Y = 0 });
        if (!Supported(takeoff) || !Supported(takeoff + direction * 0.15f) ||
            !Supported(landing) || !Supported(landing - direction * 0.35f))
            return false;
        var remaining = ApproachLength;
        var points = route.Points;
        var first = route.Transfers.Length == 0 ? 0 : route.Transfers[^1].Takeoff + 1;
        var end = takeoff;
        for (int i = points.Length - 2; i >= first && remaining > 0; i--)
        {
            var delta = points[i] - end;
            delta.Y = 0;
            var distance = delta.Length();
            if (distance < 0.001f) continue;
            for (float d = 0.1f; d < MathF.Min(distance, remaining); d += 0.1f)
            {
                var sample = end + delta * (d / distance);
                if (ApproachLength - remaining + d > 2f)
                {
                    sample.Y = float.Lerp(end.Y, points[i].Y, d / distance);
                    var poly = locator.Locate(sample, 0.6f);
                    if (poly == PolyRef.None) continue;
                    sample.Y = locator.HeightAt(poly, sample.X, sample.Z);
                    if (!region.Contains(sample)) break;
                }
                if (!Supported(sample)) return false;
            }
            remaining -= distance;
            end = points[i];
        }
        return true;
    }

    internal struct JumpSource(PieceReach reach, bool[] sources, Vector3 target, bool deepOnly,
        float maxDrop, JumpPhysics physics, JumpPhysics fastest, BodyParams body, bool ascending = false) : PointLocator.IPointVisitor
    {
        internal bool Found;
        public readonly bool Accept(long poly) => sources[reach.PieceOf(poly)];

        public bool Visit(long poly, Vector3 near, float distanceSquared)
        {
            var rise = target.Y - near.Y;
            if (rise < -maxDrop || rise > physics.Apex || deepOnly && rise >= -TransferGenerator.JumpDownLimit ||
                ascending && rise <= body.StepHeight)
                return false;
            return Found = Vector2.Distance(new(target.X, target.Z), new(near.X, near.Z)) <= TransferGenerator.JumpReach(fastest, body, rise);
        }
    }

    public static RouteResult? FindJumpChain(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 to,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, Func<Aabb, BodyQueries?> collision, BodyParams body,
        JumpPhysics physics, float[] rates, IReadOnlySet<(int, int)>? excluded,
        float maxDrop, IReadOnlySet<(int, int)>? fromRest, bool sprintReady, CancellationToken cancel, Func<object?>? collisionVersion = null,
        bool climb = false)
    {
        if (!LocateStart(locator, ref from, out var start))
            return null;
        var goal = locator.Locate(to, 2f);
        if (goal == PolyRef.None)
            return null;
        var reach = PieceReach.Get(world);
        var filter = new TransferFilter(world, excluded, maxDrop, sprintReady);
        var visited = reach.Reached([start], filter.Allows, cancel);
        var goalPiece = reach.PieceOf(goal);
        if (visited[goalPiece])
            return null;

        var fastest = sprintReady ? physics with { RunSpeed = JumpPhysics.SprintSpeed } : physics;
        maxDrop = Math.Min(maxDrop, Math.Max(30, from.Y - to.Y + 12));
        var range = TransferGenerator.JumpReachLimit(fastest, body, -maxDrop);
        var isolated = Array.IndexOf(visited, true) == Array.LastIndexOf(visited, true);
        var nearby = new List<(long Poly, Vector3 Point)>();
        locator.Within(to, 24, 12, nearby);
        var targets = new List<(int Piece, Vector3 Point)>();
        foreach (var (poly, _) in nearby)
        {
            cancel.ThrowIfCancellationRequested();
            int piece = reach.PieceOf(poly);
            if (visited[piece]) continue;
            var tile = world.Tiles[PolyRef.Tile(poly)];
            int p = PolyRef.Poly(poly), count = tile.EdgeCount(p);
            Vector3 Vertex(int e)
            {
                var v = tile.VertexOf(p, e);
                return new(tile.X[v], tile.Y[v], tile.Z[v]);
            }
            var center = Vector3.Zero;
            for (var e = 0; e < count; e++) center += Vertex(e);
            center /= count;
            center.Y = locator.HeightAt(poly, center.X, center.Z);
            targets.Add((piece, center));
            for (var e = 0; e < count; e++)
            {
                var vertex = Vertex(e);
                var next = Vertex((e + 1) % count);
                if (Vector3.DistanceSquared(vertex, next) >= 4)
                {
                    var middle = (vertex + next) * 0.5f;
                    var inward = (center - middle) with { Y = 0 };
                    if (inward.Length() > 0.7f)
                    {
                        middle += Vector3.Normalize(inward) * 0.7f;
                        middle.Y = locator.HeightAt(poly, middle.X, middle.Z);
                        targets.Add((piece, middle));
                    }
                }
                var point = Vector3.Lerp(Vertex(e), center, 0.12f);
                if (Vector3.DistanceSquared(point, center) < 0.25f) continue;
                point.Y = locator.HeightAt(poly, point.X, point.Z);
                targets.Add((piece, point));
            }
        }
        var radius = MathF.Sqrt(range * range + maxDrop * maxDrop);
        var queue = new PriorityQueue<(int Piece, Vector3 Point, bool[] Sources, RouteResult? Prefix), float>();
        void Expand(bool[] sources, RouteResult? prefix)
        {
            foreach (var (piece, point) in targets)
            {
                if (visited[piece]) continue;
                var distance = Vector3.Distance(to, point);
                queue.Enqueue((piece, point, sources, prefix),
                    piece == goalPiece ? distance * 0.01f : distance + 2 * MathF.Max(0, to.Y - point.Y));
            }
        }
        bool CanJumpFrom(bool[] sources, Vector3 point, bool first)
        {
            var probe = new JumpSource(reach, sources, point, first && !climb, maxDrop, physics, fastest, body, first && climb);
            locator.VisitWithin(point, radius, MathF.Max(maxDrop, physics.Apex), ref probe);
            return probe.Found;
        }
        targets.Insert(0, (goalPiece, to with { Y = locator.HeightAt(goal, to.X, to.Z) }));
        Expand((bool[])visited.Clone(), null);
        int attempts = 0, expansions = 0;
        while (queue.TryDequeue(out var item, out _))
        {
            cancel.ThrowIfCancellationRequested();
            if (visited[item.Piece] || !CanJumpFrom(item.Sources, item.Point, item.Prefix == null && !isolated))
                continue;
            if (++attempts > 24) break;
            var leg = FindPointJump(world, locator, search, item.Prefix?.Points[^1] ?? from, item.Point, blocked,
                collision, body, physics, rates, sprintReady, maxDrop, collisionVersion, item.Sources, excluded, fromRest, cancel);
            if (!leg.Found) continue;
            var path = item.Prefix is { } prefix ? Join(prefix, leg) : leg;
            var tail = FindRoute(world, locator, search, item.Point, to, blocked, true, collision, body,
                physics, rates, cancel, excluded, maxDrop, fromRest, sprintReady);
            if (tail.Found) return Join(path, tail);
            if (++expansions > 8) break;
            visited[item.Piece] = true;
            var next = new bool[visited.Length];
            next[item.Piece] = true;
            Expand(next, path);
        }
        return null;

    }

    private static RouteResult Join(RouteResult first, RouteResult second)
    {
        var offset = first.Points.Length - 1;
        var transfers = new PathTransfer[first.Transfers.Length + second.Transfers.Length];
        first.Transfers.CopyTo(transfers, 0);
        for (int i = 0; i < second.Transfers.Length; i++)
            transfers[first.Transfers.Length + i] = second.Transfers[i] with { Takeoff = second.Transfers[i].Takeoff + offset };
        return new(true, "found via point jumps", [.. first.Points, .. second.Points.AsSpan(1)],
            first.Length + second.Length, second.Stats, transfers, [.. first.Plans, .. second.Plans], first.Rounds + second.Rounds)
            { NodeLimitHit = first.NodeLimitHit || second.NodeLimitHit,
                RejectedTransfers = [.. first.RejectedTransfers, .. second.RejectedTransfers],
                UnvalidatedTransfers = [.. first.UnvalidatedTransfers, .. second.UnvalidatedTransfers] };
    }

    internal static RouteResult? FindWalkOffs(NavWorld world, PointLocator locator, Func<Aabb, BodyQueries?> collision,
        Vector3 from, Vector3 goal, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, float maxDrop, CancellationToken cancel)
    {
        var physics = new JumpPhysics();
        var delta = from - goal;
        maxDrop = Math.Min(maxDrop, delta.Y + 12);
        if (delta.Y <= 0 || delta.Y > 2 * maxDrop + 2)
            return null;
        var target = locator.Locate(goal, 2);
        if (target == PolyRef.None || !LocateStart(locator, ref from, out var start)) return null;
        var reach = PieceReach.Get(world);
        var destination = reach.PieceOf(target);
        var source = reach.PieceOf(start);
        if (source == destination) return null;
        BodyQueries body;
        Replay replay;
        var trace = new List<ReplayFrame>();
        int[] rates = [30, 60, 90, 120];
        var attempts = 0;
        var visited = new HashSet<int>();
        if (delta.X * delta.X + delta.Z * delta.Z <= 24 * 24)
        {
            if (collision(new Aabb(from, from).Encapsulate(goal).Expand(12)) is not { } local) return null;
            body = local;
            replay = new(body, GroundTiles.Body, physics);
            if (Search(from, source, 2) is { } nearby) return nearby;
        }

        if (delta.Y <= TransferGenerator.JumpDownLimit || delta.Y > maxDrop + 12) return null;
        rates = [30, 36, 60, 90, 120, 144];
        var floors = new List<(long Poly, Vector3 Point)>();
        var candidates = new List<(Vector3 Point, Vector2 Direction)>();
        for (int t = 0; t < world.Tiles.Count; ++t)
        {
            cancel.ThrowIfCancellationRequested();
            var tile = world.Tiles[t];
            for (int id = 0; id < tile.PolyCount; ++id)
            {
                if ((id & 255) == 0) cancel.ThrowIfCancellationRequested();
                if (reach.PieceOf(PolyRef.Make(t, id)) != source) continue;
                for (int e = tile.PolyStart[id]; e < tile.PolyStart[id + 1]; ++e)
                {
                    if (tile.EdgeKinds[e] != EdgeKind.Ledge) continue;
                    var a = tile.PolyVerts[e];
                    var b = tile.PolyVerts[e + 1 == tile.PolyStart[id + 1] ? tile.PolyStart[id] : e + 1];
                    var edge = new Vector3(tile.X[b] - tile.X[a], 0, tile.Z[b] - tile.Z[a]);
                    var length = edge.Length();
                    if (length < GroundTiles.Body.Radius) continue;
                    var outward = new Vector3(edge.Z, 0, -edge.X) / length;
                    int steps = (int)MathF.Ceiling(length / GroundTiles.Body.Radius);
                    for (int j = 0; j < steps; ++j)
                    {
                        var lip = Vector3.Lerp(new(tile.X[a], tile.Y[a], tile.Z[a]),
                            new(tile.X[b], tile.Y[b], tile.Z[b]), (j + .5f) / steps);
                        floors.Clear();
                        locator.Floors(lip + outward * 2, 2, floors);
                        foreach (var (floor, point) in floors)
                        {
                            if (reach.PieceOf(floor) != destination || lip.Y - point.Y > maxDrop + GroundTiles.Body.StepHeight) continue;
                            var p = lip - outward;
                            var poly = locator.Locate(p, 1);
                            if (poly == PolyRef.None || reach.PieceOf(poly) != source) break;
                            p.Y = locator.HeightAt(poly, p.X, p.Z);
                            candidates.Add((p, new(outward.X, outward.Z)));
                            break;
                        }
                    }
                }
            }
        }
        var ranked = candidates.OrderBy(c => Vector3.Distance(from, c.Point) + Vector3.Distance(c.Point, goal)).Take(600);
        foreach (var group in ranked.GroupBy(c => Vector3.Round(c.Point / 8)).Take(12))
        {
            cancel.ThrowIfCancellationRequested();
            var center = group.Key * 8;
            if (collision(new Aabb(center - Vector3.UnitY * maxDrop, center).Expand(16)) is not { } area) continue;
            body = area;
            replay = new(body, GroundTiles.Body, physics) { FaceLanding = true, WalkOffLip = true };
            foreach (var (p, dir) in group)
                if (body.Clear(p) && body.StandingFace(p, 0.25f, out _) && TryDrop(from, p, dir, 1) is { } path)
                    return path;
        }
        return null;

        RouteResult? Search(Vector3 origin, int piece, int remaining)
        {
            if (!visited.Add(piece)) return null;
            var near = new List<(long Poly, Vector3 Point)>();
            locator.Within(origin, 12, 6, near);
            var starts = new HashSet<Vector3>();
            foreach (var (poly, _) in near)
            {
                if (reach.PieceOf(poly) != piece) continue;
                var tile = world.Tiles[PolyRef.Tile(poly)];
                var id = PolyRef.Poly(poly);
                var count = tile.EdgeCount(id);
                Vector3 Vertex(int i)
                {
                    var v = tile.VertexOf(id, i % count);
                    return new(tile.X[v], tile.Y[v], tile.Z[v]);
                }
                for (int i = 0; i < count; ++i)
                {
                    var a = Vertex(i);
                    var b = Vertex(i + 1);
                    var steps = (int)MathF.Ceiling(Vector3.Distance(a, b) / GroundTiles.Body.Radius);
                    for (int j = 0; j < steps; j++)
                    {
                        var p = Vector3.Lerp(a, b, (float)j / steps);
                        if (p.Y > goal.Y && Vector3.DistanceSquared(p, origin) < 144) starts.Add(p);
                    }
                }
            }

            foreach (var p in starts.OrderBy(p => Vector3.DistanceSquared(p, goal) + Vector3.DistanceSquared(p, origin)))
            {
                cancel.ThrowIfCancellationRequested();
                if (!body.Clear(p) || !body.StandingFace(p, 0.25f, out _)) continue;
                var heading = MathF.Round(MathF.Atan2(goal.Z - p.Z, goal.X - p.X) * 12 / MathF.PI);
                for (int i = 0; i < 24; ++i)
                {
                    var offset = (i % 2 == 0 ? 1 : -1) * ((i + 1) / 2);
                    var angle = (heading + offset) * MathF.PI / 12;
                    var dir = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                    var ahead = p + new Vector3(dir.X, 0, dir.Y) * 1.5f;
                    if (locator.Locate(ahead, 0.6f) != PolyRef.None) continue;
                    if (++attempts > 600) return null;
                    var runStart = p - new Vector3(dir.X, 0, dir.Y);
                    var runPoly = locator.Locate(runStart, GroundTiles.Body.StepHeight);
                    if (runPoly != PolyRef.None && reach.PieceOf(runPoly) == piece)
                    {
                        runStart.Y = locator.HeightAt(runPoly, runStart.X, runStart.Z);
                        if (AtSpeed(origin, runStart, dir, remaining, physics.RunSpeed) is { } run) return run;
                    }
                    if (AtSpeed(origin, p, dir, remaining, TransferGenerator.WalkSpeed) is { } path) return path;
                }
            }
            return null;
        }

        RouteResult? TryDrop(Vector3 origin, Vector3 p, Vector2 dir, int remaining) =>
            AtSpeed(origin, p, dir, remaining, physics.RunSpeed) ??
            AtSpeed(origin, p, dir, remaining, TransferGenerator.WalkSpeed);

        RouteResult? AtSpeed(Vector3 origin, Vector3 p, Vector2 dir, int remaining, float speed)
        {
            var fall = replay.Simulate(p, dir, 0, speed, 0, false, 1f / 60, maxDrop);
            if (fall.Outcome != ReplayOutcome.Landed || !replay.WalkOffLip && fall.Landing.Y < goal.Y - 1 ||
                p.Y - fall.Landing.Y < GroundTiles.Body.StepHeight ||
                !locator.Nearest(fall.Landing, new(0.15f), 0.25f, out var poly, out var end) ||
                Vector3.DistanceSquared(fall.Landing, end) > 0.15f * 0.15f) return null;
            int next = reach.PieceOf(poly);
            if (next != destination && (remaining == 1 || visited.Contains(next) || end.Y - goal.Y > maxDrop + 1)) return null;
            if (CrossesChange(p, end, blocked) || !Stable(p, dir, end, next, speed, out var depth)) return null;
            var walk = FindRoute(world, locator, NewSearch(), origin, p, blocked, false, null, null, null, null, cancel);
            if (!walk.Found || walk.Transfers.Length > 0 || Vector3.DistanceSquared(walk.Points[^1], p) > 0.01f) return null;
            var tail = next == destination
                ? FindRoute(world, locator, NewSearch(), end, goal, blocked, false, null, null, null, null, cancel)
                : Search(end, next, remaining - 1);
            if (tail is not { Found: true } rest || rest.Transfers.Length != rest.Plans.Length) return null;
            var drop = new RouteResult(true, "walk-off", [p, end], Vector3.Distance(p, end), default,
                [new(0, TransferKind.Drop, dir, -1, -1)],
                [new(TransferKind.Drop, 0, 0, dir, WalkOffDrop: depth) { RunOff = speed == physics.RunSpeed }], 1);
            return Join(Join(walk, drop), rest) with { Reason = "found via simulated walk-offs" };
        }

        bool Stable(Vector3 p, Vector2 dir, Vector3 end, int piece, float speed, out float depth)
        {
            depth = p.Y - end.Y;
            if (depth <= 0.5f) return false;
            var lateral = new Vector3(-dir.Y, 0, dir.X) * 0.06f;
            var along = new Vector3(dir.X, 0, dir.Y) * 0.06f;
            var running = speed == physics.RunSpeed;
            ReadOnlySpan<Vector3> offsets = replay.WalkOffLip || running ? [Vector3.Zero, lateral, -lateral, along, -along] : [Vector3.Zero, lateral, -lateral];
            foreach (var offset in offsets)
            foreach (var rate in rates)
            for (int moving = 0; moving <= (running ? 1 : 0); moving++)
            {
                cancel.ThrowIfCancellationRequested();
                var origin = p + offset;
                if (!body.Clear(origin) || !body.StandingFace(origin, 0.25f, out _)) return false;
                trace.Clear();
                var result = replay.Simulate(origin, dir, moving * speed, speed, 0, false, 1f / rate, maxDrop, trace);
                if (result.Outcome != ReplayOutcome.Landed || (running || replay.WalkOffLip) && result.HeldInAir ||
                    Vector3.DistanceSquared(result.Landing, end) > 0.4f * 0.4f ||
                    !locator.Nearest(result.Landing, new(0.15f), 0.25f, out var hit, out _) || reach.PieceOf(hit) != piece)
                    return false;
                foreach (var frame in trace)
                    if (!frame.Airborne) depth = Math.Max(depth, frame.Feet.Y - result.Landing.Y);
                if (depth > maxDrop) return false;
            }
            return true;
        }
    }

    public static RouteResult FindRescue(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 to,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, Func<Aabb, BodyQueries?> collision,
        BodyParams body, JumpPhysics physics, float[] rates, CancellationToken cancel, float maxDrop = 9f,
        IReadOnlySet<(int Tile, int Index)>? fromRest = null, bool sprintReady = false,
        IReadOnlySet<(int Tile, int Index)>? excluded = null)
    {
        var depth = Math.Min(maxDrop, Math.Max(30, from.Y - to.Y + 4));
        var reach = Math.Max(14, physics.RunSpeed * physics.FallTime(physics.JumpSpeed, -depth) + 2);
        var region = new Aabb(from - new Vector3(reach, depth + 1, reach), from + new Vector3(reach, 4, reach));
        if (collision(region) is not { } queries)
            return new(false, "rescue: collision not loaded", [], 0, default, [], [], 0);
        var options = new List<RescueOption>();
        new TransferGenerator(queries, body, physics).Rescue(from, rates, Math.Min(depth, from.Y - queries.Soup.Bounds.Min.Y + 0.5f),
            options, cancel);
        var checks = 0;
        var nodeLimitHit = false;
        foreach (var option in options)
        {
            cancel.ThrowIfCancellationRequested();
            if (locator.Locate(option.Landing, 0.5f) == PolyRef.None)
                continue;
            if (checks == 8)
                break;
            checks++;
            var route = FindRoute(world, locator, search, option.Landing, to, blocked, true, collision,
                body, physics, rates, cancel, excluded, maxDrop, fromRest, sprintReady);
            if (!route.Found || CrossesChange(option.Takeoff, route.Points[0], blocked))
            {
                nodeLimitHit |= route.NodeLimitHit;
                continue;
            }
            var transfers = new PathTransfer[route.Transfers.Length + 1];
            transfers[0] = new(0, option.Kind, option.Direction, -1, -1);
            for (var i = 0; i < route.Transfers.Length; i++)
                transfers[i + 1] = route.Transfers[i] with { Takeoff = route.Transfers[i].Takeoff + 1 };
            var reason = string.Create(CultureInfo.InvariantCulture,
                $"rescue: {option.Kind} {option.Drop:F1} m down towards ({option.Direction.X:F2}, {option.Direction.Y:F2}), then {route.Reason}");
            return new(true, reason, [option.Takeoff, .. route.Points],
                route.Length + Vector2.Distance(new(option.Takeoff.X, option.Takeoff.Z),
                    new(option.Landing.X, option.Landing.Z)), route.Stats, transfers,
                [new JumpPlan(option.Kind, option.Rest, 0, option.Direction), .. route.Plans], route.Rounds)
                { NodeLimitHit = nodeLimitHit || route.NodeLimitHit, RejectedTransfers = route.RejectedTransfers,
                    UnvalidatedTransfers = route.UnvalidatedTransfers };
        }
        return new(false, "rescue: no landing with a route", [], 0, default, [], [], 0) { NodeLimitHit = nodeLimitHit };
    }
}
