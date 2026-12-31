using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Scene;

namespace MappingTheRealm.Navigation.Terrain;

public static partial class GroundRoutes
{
    [ThreadStatic] private static List<(long Poly, Vector3 Point)>? spareFloors;

    public static (bool Known, Vector3? Point) Floor(NavWorld world, PointLocator locator, Func<Aabb, BodyQueries?> collision, Vector3 p,
        float halfExtentXZ, bool allowUnlandable, IReadOnlyList<Vector3>? reachableFrom, bool jumps,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked)
    {
        if (Overlaps(blocked, new(p.X - halfExtentXZ, p.Z - halfExtentXZ), new(p.X + halfExtentXZ, p.Z + halfExtentXZ)))
            return (false, null);
        var floors = spareFloors ?? [];
        spareFloors = null;
        try
        {
            locator.Floors(p, halfExtentXZ, floors, Reachable(world, locator, reachableFrom, jumps));
            if (floors.Count == 0)
                return (false, null);
            floors.Sort(static (a, b) => b.Point.Y.CompareTo(a.Point.Y));
            if (allowUnlandable)
            {
                foreach (var (_, point) in floors)
                    if (Under(point, p))
                        return (true, point);
                return (true, floors[0].Point);
            }
            if (FaceCollision(collision, floors[^1].Point, floors[0].Point, halfExtentXZ, p) is not { } body)
                return (false, null);
            foreach (var (_, point) in floors)
                if (Under(point, p) && Landable(body, point))
                    return (true, point);
            foreach (var (_, point) in floors)
                if (!Under(point, p) && Landable(body, point))
                    return (true, point);
            return (true, null);
        }
        finally
        {
            if (floors.Capacity <= 512)
            {
                floors.Clear();
                spareFloors = floors;
            }
        }
    }

    public static (bool Known, Vector3? Point) Landing(PointLocator locator, Func<Aabb, BodyQueries?> collision, Vector3 goal,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked)
    {
        if (Overlaps(blocked, new(goal.X - 0.5f, goal.Z - 0.5f), new(goal.X + 0.5f, goal.Z + 0.5f)))
            return (false, null);
        var polygon = locator.Locate(goal, 0.5f);
        Vector3 point;
        if (polygon != PolyRef.None)
            point = goal with { Y = locator.HeightAt(polygon, goal.X, goal.Z) };
        else if (!locator.Nearest(goal, new(0.5f, 0.5f), 1, out _, out point))
            return (false, null);
        if (FaceCollision(collision, point, point, 0, point) is not { } body)
            return (false, null);
        return (true, Landable(body, point) ? point : null);
    }

    public static Vector3? NearestPoint(NavWorld world, PointLocator locator, Vector3 p, float halfExtentXZ, float halfExtentY,
        IReadOnlyList<Vector3>? reachableFrom, bool jumps, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked) =>
        !Overlaps(blocked, new(p.X, p.Z), new(p.X, p.Z))
        && locator.NearestCore(p, new(halfExtentXZ), halfExtentY, Reachable(world, locator, reachableFrom, jumps), unique: true, out _, out var point)
            ? point : null;

    private static bool Under(Vector3 floor, Vector3 p) => floor.X == p.X && floor.Z == p.Z;

    private sealed record ReachSet(IReadOnlyList<Vector3> Seeds, bool Jumps, Func<long, bool>? Accepts);
    private static readonly ConditionalWeakTable<NavWorld, ReachSet> ReachSets = new();

    internal static Func<long, bool>? Reachable(NavWorld world, PointLocator locator, IReadOnlyList<Vector3>? seeds, bool jumps)
    {
        if (seeds is not { Count: > 0 })
            return null;
        if (ReachSets.TryGetValue(world, out var known) && ReferenceEquals(known.Seeds, seeds) && known.Jumps == jumps)
            return known.Accepts;
        var starts = new List<long>();
        foreach (var seed in seeds)
            if (locator.Locate(seed, 2f) is var poly && poly != PolyRef.None || locator.Nearest(seed, new(5, 5), 5, out poly, out _))
                starts.Add(poly);
        Func<long, bool>? accepts = null;
        if (starts.Count > 0)
        {
            var reach = PieceReach.Get(world);
            var pieces = jumps ? reach.Reached(starts, AllTransfers) : reach.WalkingFrom(starts);
            accepts = poly => pieces[reach.PieceOf(poly)];
        }
        ReachSets.AddOrUpdate(world, new(seeds, jumps, accepts));
        return accepts;
    }

    public static Vector3? DiveRoof(PointLocator locator, Func<Aabb, BodyQueries?> collision, DiveRanges dive, Vector3 underwater,
        Vector3 toward)
    {
        const float Step = 8, Reach = 64, Depth = 3, Slant = 1.43f;
        var flat = new Vector2(toward.X - underwater.X, toward.Z - underwater.Z);
        var length = flat.Length();
        var offset = MathF.Min(DiveDepth(dive, underwater) * Slant, length);
        var center = new Vector2(underwater.X, underwater.Z) + (length > 0 ? flat / length * offset : Vector2.Zero);
        var floors = new List<(long Poly, Vector3 Point)>();
        var found = new List<(float Ring, float Distance, Vector3 Point)>();
        var box = Aabb.Empty;
        for (var r = 0f; r <= Reach; r += Step)
        {
            var n = r == 0 ? 1 : (int)MathF.Ceiling(2 * MathF.PI * r / Step);
            for (var i = 0; i < n; i++)
            {
                var a = 2 * MathF.PI * i / n;
                floors.Clear();
                locator.Floors(new(center.X + r * MathF.Cos(a), 1e6f, center.Y + r * MathF.Sin(a)), Step / 2, floors);
                foreach (var (_, point) in floors)
                    if (point.Y > underwater.Y && !dive.Divable(point) && dive.Divable(point - new Vector3(0, Depth, 0)))
                    {
                        found.Add((r, Vector2.DistanceSquared(new(point.X, point.Z), center), point));
                        box = box.Encapsulate(point);
                    }
            }
        }
        if (found.Count == 0 || collision(new Aabb(box.Min - new Vector3(1), box.Max + new Vector3(1, 2, 1))) is not { } body)
            return null;
        found.Sort(static (a, b) => a.Ring != b.Ring ? a.Ring.CompareTo(b.Ring) : a.Distance.CompareTo(b.Distance));
        foreach (var (_, _, point) in found)
            if (body.StandingTriangle(point, 0.3f, out var triangle) && MaterialRules.DiveRoof(body.Soup.Material[triangle]))
                return point;
        return null;
    }

    internal static (Vector3[] Entries, Vector3[] Exits) CrossingShores(NavWorld world, PointLocator locator, DiveRanges dive,
        Vector3 start, Vector3 goal, bool jumps, CancellationToken token, bool disconnectedOnly = false)
    {
        var from = locator.Locate(start);
        var to = locator.Locate(goal);
        if (from == PolyRef.None || to == PolyRef.None || !HasWaterTravel(start, goal)) return ([], []);
        var reach = PieceReach.Get(world);
        var reached = jumps ? reach.Reached([from], static (_, _) => true, token) : reach.WalkingFrom([from], token);
        if (disconnectedOnly && reached[reach.PieceOf(to)]) return ([], []);
        var entries = new List<Vector3>();
        var exits = new List<Vector3>();
        var floors = new List<(long Poly, Vector3 Point)>();
        var direction = (goal - start) with { Y = 0 };
        var side = Vector3.Normalize(new Vector3(-direction.Z, 0, direction.X));
        var steps = (int)MathF.Ceiling(direction.Length() / 8);
        foreach (var offset in new[] { 0, 8, -8, 16, -16, 32, -32, 64, -64 })
        {
            for (int i = 0; i <= steps; i++)
            {
                token.ThrowIfCancellationRequested();
                var sample = start + direction * ((float)i / steps) + side * offset;
                floors.Clear();
                locator.Floors(sample with { Y = 1e6f }, 4, floors);
                foreach (var (poly, point) in floors)
                {
                    if (dive.Divable(point) || !dive.Divable(point - 3 * Vector3.UnitY)) continue;
                    if (reached[reach.PieceOf(poly)]) entries.Add(point);
                    if (reach.CanWalk(poly, to, token)) exits.Add(point);
                }
            }
        }
        return (Nearest(entries, start), Nearest(exits, goal));

        static Vector3[] Nearest(List<Vector3> points, Vector3 origin)
        {
            points.Sort((a, b) => Vector3.DistanceSquared(a, origin).CompareTo(Vector3.DistanceSquared(b, origin)));
            var result = new List<Vector3>();
            foreach (var point in points)
            {
                if (result.Exists(other => Vector3.DistanceSquared(point, other) < 9)) continue;
                result.Add(point);
                if (result.Count == 32) break;
            }
            return result.ToArray();
        }
    }

    internal static bool HasWaterTravel(Vector3 from, Vector3 to) =>
        Vector2.DistanceSquared(new(from.X, from.Z), new(to.X, to.Z)) > 6f * 6f;

    internal static bool StaysInWater(DiveRanges dive, Vector3 start, IReadOnlyList<Movement.Waypoint> path)
    {
        if (path.Count == 0 || !dive.Divable(start)) return false;
        foreach (var waypoint in path)
        {
            var end = waypoint.Position;
            if (!dive.Divable(end)) return false;
            int steps = (int)MathF.Ceiling(Vector3.Distance(start, end) / GroundTiles.Body.Radius);
            for (int i = 1; i < steps; i++)
                if (!dive.Divable(Vector3.Lerp(start, end, (float)i / steps))) return false;
            start = end;
        }
        return true;
    }

    public static int DiveHelperPoints(IReadOnlyList<Vector3> leg, Vector3 below, bool down) =>
        DiveHelperPoints(leg, below, down, static point => point);

    internal static int DiveHelperPoints<T>(IReadOnlyList<T> leg, Vector3 below, bool down, Func<T, Vector3> position)
    {
        const float reach = 4;
        int limit = down ? leg.Count - 1 : leg.Count;
        int count = 0;
        while (count < limit)
        {
            int index = down ? count : leg.Count - 1 - count;
            if (!(Vector3.Distance(position(leg[index]), below) <= reach)) break;
            count++;
        }
        return count;
    }

    private static float DiveDepth(DiveRanges dive, Vector3 underwater)
    {
        if (!dive.Divable(underwater))
            return 0;
        float low = 0, high = 2;
        while (high < 2000 && dive.Divable(underwater + new Vector3(0, high, 0)))
            (low, high) = (high, high + 2);
        while (high - low > 0.125f)
        {
            var mid = (low + high) / 2;
            if (dive.Divable(underwater + new Vector3(0, mid, 0))) low = mid;
            else high = mid;
        }
        return low;
    }

    internal readonly record struct VistaLanding(Vector3 Floor, GroundCrossing? Crossing = null);

    internal sealed record GroundCrossing(Vector3 Entry, Vector3 Exit, Vector3 Goal)
    {
        internal NavWorld? Source { get; init; }
        internal Vector3? SlideLanding { get; init; }
        internal float DropDepth => SlideLanding is { } end ? Exit.Y - Math.Min(Goal.Y, end.Y) : 0;
        internal bool CanStartWalk(Vector3 from, Vector3 start) =>
            SlideLanding == null || from.Y - start.Y <= GroundTiles.Body.StepHeight;

        private bool RidgeSupported(BodyQueries body)
        {
            if (Exit.Y <= Goal.Y || !body.SweepClear(Entry, Exit) || !body.Clear(Goal) || !body.StandingFace(Goal, 0.15f, out _))
                return false;
            for (int i = 0; i <= 24; ++i)
            {
                var point = Vector3.Lerp(Entry, Exit, i / 24f);
                if (!body.StandingFace(point, 0.15f, out _) || !body.Clear(point)) return false;
            }
            return SlideClear(body, Exit, Goal, out var end) && end == SlideLanding;
        }

        internal bool Supported(BodyQueries body)
        {
            if (SlideLanding.HasValue) return RidgeSupported(body);
            if (Vector3.DistanceSquared(Entry, Exit) > 0.75f * 0.75f ||
                MathF.Abs(Entry.Y - Exit.Y) > GroundTiles.Body.StepHeight ||
                !body.StandingTriangle(Entry, 0.15f, out var a) || !body.StandingTriangle(Exit, 0.15f, out var b) ||
                !body.SweepClear(Entry, Exit)) return false;
            var soup = body.Soup;
            bool Shared(Vector3 v) => v == soup.A[b] || v == soup.B[b] || v == soup.C[b];
            if (!Shared(soup.A[a]) && !Shared(soup.B[a]) && !Shared(soup.C[a])) return false;
            for (int i = 0; i <= 16; ++i)
            {
                var p = Vector3.Lerp(Entry, Exit, i / 16f);
                if (!body.Clear(p) || !body.StandingFace(p, 0.15f, out _)) return false;
            }
            return true;
        }

        internal RouteResult? Walk(NavWorld world, PointLocator locator, Func<Aabb, BodyQueries?> collision, Vector3 from,
            IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, CancellationToken cancel)
        {
            if (CrossesChange(Entry, Exit, blocked) || SlideLanding is { } end && CrossesChange(Exit, end, blocked) ||
                collision(new Aabb(Entry, Entry).Encapsulate(Exit).Encapsulate(Goal).Expand(3)) is not { } body || !Supported(body)) return null;
            var first = FindWalk(world, locator, NewSearch(), from, Entry, blocked, cancel);
            if (!first.Found || first.Transfers.Length != 0) return null;
            if (SlideLanding.HasValue)
            {
                if (Vector3.DistanceSquared(first.Points[^1], Entry) > 0.01f) return null;
                var direction = Vector2.Normalize(new Vector2(Goal.X - Exit.X, Goal.Z - Exit.Z));
                var climb = new List<Vector3>(first.Points.Length);
                var length = first.Length;
                foreach (var point in first.Points)
                {
                    if (climb.Count >= 2 && climb[^2].Y < climb[^1].Y && climb[^1].Y < point.Y &&
                        SupportedFinish(collision, climb[^2], point, blocked))
                    {
                        length += Vector3.Distance(climb[^2], point) - Vector3.Distance(climb[^2], climb[^1]) -
                            Vector3.Distance(climb[^1], point);
                        climb.RemoveAt(climb.Count - 1);
                    }
                    climb.Add(point);
                }
                return new(true, "supported ridge descent", [.. climb, Exit, Goal],
                    length + Vector3.Distance(Entry, Exit) + Vector3.Distance(Exit, Goal), first.Stats,
                    [new(climb.Count, TransferKind.Drop, direction, -1, -1)],
                    [new(TransferKind.Drop, 0, 0, direction, WalkOffDrop: DropDepth) { Slide = true }], 1);
            }
            var last = FindWalk(world, locator, NewSearch(), Exit, Goal, blocked, cancel);
            if (!last.Found || last.Transfers.Length != 0) return null;
            return new(true, "walk across supported terrain seam", [.. first.Points, .. last.Points],
                first.Length + Vector3.Distance(Entry, Exit) + last.Length, last.Stats, [], [], 1);
        }
    }

    private static VistaLanding[] VistaWalks(NavWorld world, PointLocator locator, BodyQueries body, PieceReach reach,
        List<(long Poly, Vector3 Point)> nearby, Vector3[] targets, Dictionary<int, List<Vector3>> floors, Func<Vector3, bool> room, CancellationToken cancel)
    {
        var neighbours = new List<(long Poly, Vector3 Point)>();
        var goals = new Dictionary<int, Vector3>();
        foreach (var target in targets)
            if (locator.Locate(target, 2) is var poly && poly != PolyRef.None)
                goals.TryAdd(reach.PieceOf(poly), target);
        foreach (var (poly, _) in nearby)
        {
            cancel.ThrowIfCancellationRequested();
            if (!goals.TryGetValue(reach.PieceOf(poly), out var goal)) continue;
            var tile = world.Tiles[PolyRef.Tile(poly)];
            for (int i = 0; i < tile.EdgeCount(PolyRef.Poly(poly)); ++i)
            {
                var v = tile.VertexOf(PolyRef.Poly(poly), i);
                var exit = new Vector3(tile.X[v], tile.Y[v], tile.Z[v]);
                neighbours.Clear();
                locator.Within(exit, 0.75f, GroundTiles.Body.StepHeight, neighbours);
                foreach (var (source, _) in neighbours)
                {
                    if (!floors.TryGetValue(reach.PieceOf(source), out var options)) continue;
                    var other = world.Tiles[PolyRef.Tile(source)];
                    for (int j = 0; j < other.EdgeCount(PolyRef.Poly(source)); ++j)
                    {
                        var w = other.VertexOf(PolyRef.Poly(source), j);
                        var entry = new Vector3(other.X[w], other.Y[w], other.Z[w]);
                        var crossing = new GroundCrossing(entry, exit, goal) { Source = world };
                        if (!crossing.Supported(body)) continue;
                        var bank = new List<(long Poly, Vector3 Point)>();
                        locator.Within(entry, 20, 20, bank);
                        foreach (var (refId, p) in bank)
                        {
                            if (reach.PieceOf(refId) != reach.PieceOf(source) || !body.Clear(p) || !room(p) ||
                                options.Any(floor => Vector3.DistanceSquared(floor, p) < 9)) continue;
                            options.Add(p);
                            if (options.Count >= 12) break;
                        }
                        return options.Select(p => (Point: p, Path: FindWalk(world, locator, NewSearch(), p, entry, [], cancel)))
                            .Where(o => o.Path.Found).OrderBy(o => o.Path.Length).Take(5)
                            .Select(o => new VistaLanding(o.Point, crossing)).ToArray();
                    }
                }
            }
        }
        return [];
    }

    internal static bool LevelLanding(BodyQueries body, Vector3 point)
    {
        const float tolerance = 0.25f;
        if (!body.NearestSupport(point, tolerance, out var low)) return false;
        var high = low;
        for (int i = 0; i < 8; ++i)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / 8);
            var sample = point + new Vector3(cos, 0, sin) * GroundTiles.Body.Radius;
            if (!body.NearestSupport(sample, tolerance, out var height)) return false;
            low = Math.Min(low, height);
            high = Math.Max(high, height);
            if (high - low > tolerance) return false;
        }
        return true;
    }

    internal static VistaLanding[]? VistaLandings(NavWorld world, PointLocator locator, Func<Aabb, BodyQueries?> collision,
        Vector3[] targets, bool jumps, float maxDrop, CancellationToken cancel, Vector4 area = default,
        bool includeJumpCandidates = false)
    {
        if (targets.Length == 0) return null;
        var goal = targets[0];
        var bounds = targets.Aggregate(new Aabb(goal, goal), (box, p) => box.Encapsulate(p));
        if (collision(bounds.Expand(1)) is not { } local) return null;
        bool restricted = false;
        foreach (var point in targets)
        {
            if (!local.StandingFace(point, 0.25f, out var flags)) continue;
            restricted = true;
            if ((flags & TriangleFlags.Unlandable) != 0) continue;
            if (local.HasLandingRoom(point)) return null;
            break;
        }
        if (!restricted) return null;

        const float radius = 64;
        if (collision(new Aabb(goal, goal).Expand(radius + 2)) is not { } body) return [];
        var reach = PieceReach.Get(world);
        var destinations = targets.Select(p => locator.Locate(p, 2))
            .Where(poly => poly != PolyRef.None).DistinctBy(reach.PieceOf).ToArray();
        var connected = new Dictionary<int, bool>();
        bool Allowed(int tile, int index)
        {
            var links = world.Tiles[tile].Transfers;
            return links.Kind[index] == TransferKind.Link ||
                jumps && links.Takeoff[index].Y - links.Landing[index].Y <= maxDrop;
        }
        bool Supported(Vector3 p) => body.StandingFace(p, 0.25f, out var flags) &&
            (flags & TriangleFlags.Unlandable) == 0;
        bool Room(Vector3 p) => body.HasLandingRoom(p);
        var nearby = new List<(long Poly, Vector3 Point)>();
        locator.Within(goal, radius, radius, nearby);
        var result = new List<Vector3>();
        var disconnected = new Dictionary<int, List<Vector3>>();
        foreach (var (poly, nearest) in nearby.OrderBy(p => Vector3.DistanceSquared(p.Point, goal)))
        {
            cancel.ThrowIfCancellationRequested();
            var point = nearest;
            if (!Room(point))
            {
                var tile = world.Tiles[PolyRef.Tile(poly)];
                var id = PolyRef.Poly(poly);
                var center = Vector3.Zero;
                for (int i = 0; i < tile.EdgeCount(id); ++i)
                {
                    var v = tile.VertexOf(id, i);
                    center += new Vector3(tile.X[v], tile.Y[v], tile.Z[v]);
                }
                center /= tile.EdgeCount(id);
                point = Vector3.Lerp(point, center, Math.Min(1, 2 * GroundTiles.Body.Radius / Vector3.Distance(point, center)));
                if (!Room(point)) continue;
            }
            if (result.Any(p => Vector3.DistanceSquared(p, point) < 9)) continue;
            int piece = reach.PieceOf(poly);
            if (!connected.TryGetValue(piece, out var valid))
                connected[piece] = valid = destinations.Any(dest => reach.CanReach(poly, dest, Allowed, cancel));
            if (!valid)
            {
                if (!disconnected.TryGetValue(piece, out var options)) disconnected[piece] = options = [];
                if (options.Count < 5 && options.All(p => Vector3.DistanceSquared(p, point) >= 9)) options.Add(point);
                continue;
            }
            result.Add(point);
            if (result.Count == 5) break;
        }
        if (result.Count > 1)
            return result.OrderByDescending(p => LevelLanding(body, p)).Select(p => new VistaLanding(p)).ToArray();
        if (result.Count == 0 && area.W > 0)
        {
            var center = new Vector3(area.X, area.Y, area.Z);
            const int maxSteps = 50;
            var spacing = Math.Clamp(area.W / maxSteps, 0.05f, 0.1f);
            var extent = Math.Min(maxSteps, (int)MathF.Ceiling(area.W / spacing));
            var hits = new List<(Vector3 Point, Vector3 Floor)>();
            for (var x = -extent; x <= extent; ++x)
            {
                cancel.ThrowIfCancellationRequested();
                for (var z = -extent; z <= extent; ++z)
                {
                    var probe = center + new Vector3(x * spacing, 0, z * spacing);
                    if (!body.HighestSupport(probe, area.W, out var y)) continue;
                    probe.Y = y;
                    if (!Supported(probe) || !locator.Nearest(probe, new(0.1f), 0.15f, out _, out var p) ||
                        Vector3.DistanceSquared(p, center) > area.W * area.W || !Supported(p) || !body.Clear(p)) continue;
                    if (locator.Nearest(p, new(0.5f), 1, out _, out var floor) &&
                        Vector3.DistanceSquared(floor, center) <= area.W * area.W && Solid(floor))
                        hits.Add((p, floor));
                }
            }
            bool Solid(Vector3 p) => body.NearestSupport(p, 0.25f, out _) && Supported(p);
            int Margin(Vector3 p)
            {
                for (int i = 1; i <= 5; ++i)
                {
                    var dx = Vector3.UnitX * (i * 0.05f);
                    var dz = Vector3.UnitZ * (i * 0.05f);
                    if (!Solid(p + dx) || !Solid(p - dx) || !Solid(p + dz) || !Solid(p - dz)) return i;
                }
                return 6;
            }
            foreach (var (hit, _) in hits.OrderByDescending(h => Margin(h.Floor)).ThenBy(h => Vector3.DistanceSquared(h.Point, center)))
            {
                if (result.All(p => Vector3.DistanceSquared(p, hit) > 0.25f * 0.25f)) result.Add(hit);
                if (result.Count == 5) break;
            }
        }
        if (result.Count > 0 || disconnected.Count == 0)
            return result.Select(p => new VistaLanding(p)).ToArray();
        var walks = VistaWalks(world, locator, body, reach, nearby, targets, disconnected, Room, cancel);
        if (walks.Length > 0 || !jumps) return walks;

        foreach (var target in targets)
        foreach (var (piece, crossing) in RidgeDescents(world, locator, body, reach, target, disconnected.ContainsKey, maxDrop, cancel))
        {
            var landings = disconnected[piece].Where(p => crossing.Walk(world, locator, collision, p, [], cancel) != null)
                .Select(p => new VistaLanding(p, crossing)).ToArray();
            if (landings.Length != 0) return landings;
        }
        foreach (var floor in disconnected.Values.SelectMany(options => options)
            .Where(p => p.Y > goal.Y && body.Clear(p)).OrderBy(p => Vector3.DistanceSquared(p, goal)).Take(5))
        {
            if (FindWalkOffs(world, locator, collision, floor, goal, [], maxDrop, cancel) != null) return [new(floor)];
        }
        if (!includeJumpCandidates) return [];
        return disconnected.Values.Select(options => options.MinBy(p => Vector3.DistanceSquared(p, goal)))
            .OrderBy(p => Vector3.DistanceSquared(p, goal)).Take(5).Select(p => new VistaLanding(p)).ToArray();
    }

    private static bool Landable(BodyQueries body, Vector3 point) =>
        !body.StandingFace(point, 0.25f, out var flags) || (flags & TriangleFlags.Unlandable) == 0;

    private static BodyQueries? FaceCollision(Func<Aabb, BodyQueries?> collision, Vector3 low, Vector3 high, float halfExtentXZ, Vector3 center)
    {
        var reach = halfExtentXZ + 1;
        return collision(new Aabb(new(center.X - reach, low.Y - 1, center.Z - reach), new(center.X + reach, high.Y + 2, center.Z + reach)));
    }

    private static bool Overlaps(IReadOnlyList<(Vector2 Min, Vector2 Max)> areas, Vector2 min, Vector2 max)
    {
        for (var i = 0; i < areas.Count; i++)
            if (areas[i].Min.X <= max.X && areas[i].Max.X >= min.X && areas[i].Min.Y <= max.Y && areas[i].Max.Y >= min.Y)
                return true;
        return false;
    }
}
