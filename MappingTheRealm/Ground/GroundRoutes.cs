using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Search;
using MappingTheRealm.Transfers;

namespace MappingTheRealm.Navigation.Terrain;

public readonly record struct RejectedTransfer(int Tile, int Index, TransferKind Kind, Vector3 Takeoff, Vector3 Landing, string Reason);
public sealed record ValidatedRoute(GroundPath Path, JumpPlan[] Plans, int Rounds)
{
    public bool NodeLimitHit { get; init; }
    public RejectedTransfer[] RejectedTransfers { get; init; } = [];
    public RejectedTransfer[] UnvalidatedTransfers { get; init; } = [];
}
public readonly record struct WalkRoute(bool Found, string Reason, Vector3[] Points, float Length, SearchStats Stats,
    PathTransfer[] Transfers);
public readonly record struct RouteResult(bool Found, string Reason, Vector3[] Points, float Length, SearchStats Stats,
    PathTransfer[] Transfers, JumpPlan[] Plans, int Rounds)
{
    public bool NodeLimitHit { get; init; }
    public RejectedTransfer[] RejectedTransfers { get; init; } = [];
    public RejectedTransfer[] UnvalidatedTransfers { get; init; } = [];
}
public sealed class GroundPreviewReport
{
    public RouteResult Route { get; set; }
}
public sealed record GroundTransfer(TransferKind Kind, JumpPlan Plan, Vector3 Landing, int Tile, int Index);

public static partial class GroundRoutes
{
    public const int RouteNodeLimit = 3_000_000;
    public static PolyanyaSearch NewSearch(int maxNodes = RouteNodeLimit) => new PolyanyaSearch(maxNodes, landingDominance: true);

    private static readonly Func<int, int, bool> AllTransfers = static (_, _) => true;

    public static Func<int, int, bool> LinksOnly(NavWorld world) =>
        (tile, index) => world.Tiles[tile].Transfers.Kind[index] == TransferKind.Link;

    internal static bool VectorDiffers(Vector3 a, Vector3 b, float tolerance) =>
        MathF.Abs(a.X - b.X) > tolerance || MathF.Abs(a.Y - b.Y) > tolerance || MathF.Abs(a.Z - b.Z) > tolerance;

    public static bool PoseDiffers(Vector3 position0, Quaternion rotation0, Vector3 scale0,
        Vector3 position1, Quaternion rotation1, Vector3 scale1)
    {
        if (VectorDiffers(position0, position1, 1e-3f) || VectorDiffers(scale0, scale1, 1e-4f))
            return true;
        var direct = MathF.Abs(rotation0.X - rotation1.X) > 1e-4f || MathF.Abs(rotation0.Y - rotation1.Y) > 1e-4f ||
            MathF.Abs(rotation0.Z - rotation1.Z) > 1e-4f || MathF.Abs(rotation0.W - rotation1.W) > 1e-4f;
        var negated = MathF.Abs(rotation0.X + rotation1.X) > 1e-4f || MathF.Abs(rotation0.Y + rotation1.Y) > 1e-4f ||
            MathF.Abs(rotation0.Z + rotation1.Z) > 1e-4f || MathF.Abs(rotation0.W + rotation1.W) > 1e-4f;
        return direct && negated;
    }

    public static bool WithinFilePose(Vector3 position, Quaternion rotation, Vector3 scale,
        Vector3 filePosition, Quaternion fileRotation, Vector3 fileScale)
    {
        var live = Matrix4x4.CreateScale(scale) * Matrix4x4.CreateFromQuaternion(rotation);
        live.Translation = position;
        var file = Matrix4x4.CreateScale(fileScale) * Matrix4x4.CreateFromQuaternion(fileRotation);
        file.Translation = filePosition;
        return TileReuse.WithinPose(live, file, 0.5f, 0.05f);
    }

    public static WalkRoute FindWalk(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 to,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, CancellationToken cancel)
    {
        var route = FindRoute(world, locator, search, from, to, blocked, false, null, null, null, null, cancel);
        return new(route.Found, route.Reason, route.Points, route.Length, route.Stats, route.Transfers);
    }

    public static WalkRoute FindWalkNear(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 to,
        float range, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, CancellationToken cancel)
    {
        if (!LocateStart(locator, ref from, out var start))
            return new(false, "start off mesh", [], 0, default, []);
        var goals = new List<(long Poly, Vector3 Point)>();
        var candidates = new WalkingGoals(PieceReach.Get(world), start, goals, cancel);
        locator.VisitWithin(to, range, range, ref candidates);
        if (goals.Count == 0)
            return FindWalk(world, locator, search, from, to, blocked, cancel);
        var path = search.FindAny(world, from, start, goals, to, range, LinksOnly(world), cancel);
        if (!path.Found)
            return new(false, path.Stats.NodeLimitHit ? "node limit" : "no path", [], 0, path.Stats, []);
        var (points, length, crosses) = Finish(ref path, locator, path.Points[^1], to, blocked);
        return new(!crosses, crosses ? "crosses collider change" : $"found within {range:F1} m", points, length, path.Stats,
            path.Transfers ?? []);
    }

    public static WalkRoute FindWalkToInteraction(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from,
        Vector3 center, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, CancellationToken cancel, float halfHeight = 4f)
    {
        if (!LocateStart(locator, ref from, out var start))
            return new(false, "start off mesh", [], 0, default, []);
        return InteractionPoint(world, locator, start, center, out var point, halfHeight)
            ? FindWalk(world, locator, search, from, point, blocked, cancel)
            : new(false, "no reachable mesh within 5 m", [], 0, default, []);
    }

    public static WalkRoute FindWalkAvoiding(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 to,
        Vector3 center, float radius, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, CancellationToken cancel)
    {
        var plain = FindWalk(world, locator, search, from, to, blocked, cancel);
        if (!plain.Found)
            return plain;
        var c = new Vector2(center.X, center.Z);
        var fromDistance = Vector2.Distance(new(from.X, from.Z), c);
        var toDistance = Vector2.Distance(new(to.X, to.Z), c);
        var limit = MathF.Min(radius, fromDistance);
        if (toDistance < limit)
            return new(false, "goal inside the avoided circle", [], 0, plain.Stats, []);
        if (Clearance(plain.Points, c) >= limit - 1e-3f)
            return plain with { Reason = "found clear of the avoided circle" };
        var cutRadius = MathF.Min(limit, MathF.Min(fromDistance, toDistance) * MathF.Cos(MathF.PI / AvoidCut.Sides) - 0.05f);
        if (cutRadius < 0.25f)
            return plain with { Reason = "found (start at the avoided centre)" };
        var watch = Stopwatch.StartNew();
        var cut = AvoidCut.Create(world, locator, c, cutRadius, GroundTiles.Settings.SeamHeightTolerance);
        if (cut is null)
            return new(false, "avoid cut failed", [], 0, plain.Stats, []);
        var cutMs = watch.Elapsed.TotalMilliseconds;
        var cutWorld = cut.World;
        if (!LocateStart(cut.Locator, ref from, out var start))
            return new(false, "start off the cut mesh", [], 0, plain.Stats, []);
        if (!LocateGoal(cutWorld, cut.Locator, start, to, out var goal, out var end))
            return new(false, "goal off the cut mesh", [], 0, plain.Stats, []);
        var path = search.Find(cutWorld, from, start, end, goal, (tile, index) =>
            cutWorld.Tiles[tile].Transfers.Kind[index] == TransferKind.Link &&
            !cut.IsCut(PolyRef.Make(cutWorld.LandingTile[tile][index], cutWorld.Tiles[tile].Transfers.LandingPoly[index])), cancel: cancel);
        if (!path.Found)
            return new(false, path.Stats.NodeLimitHit ? "node limit round the avoided circle" : "no path round the avoided circle", [], 0,
                path.Stats, []);
        var (points, length, crosses) = Finish(ref path, cut.Locator, end, to, blocked);
        var clearance = Clearance(points, c);
        if (crosses || clearance < cutRadius - 0.05f)
            return new(false, crosses ? "crosses collider change" : $"route passes {clearance:F2} m from the avoided centre", [], 0,
                path.Stats, []);
        return new(true, string.Create(CultureInfo.InvariantCulture,
            $"found round the avoided circle ({cutRadius:F1} m, {cut.CutCount} polygons cut in {cutMs:F1} ms)"), points, length,
            path.Stats, path.Transfers ?? []);
    }

    public static WalkRoute FindWalkOutside(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 to,
        Func<WalkRoute, (Vector2[] Ring, float MinY, float MaxY, string Name)?> crossed, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked,
        CancellationToken cancel)
    {
        var route = FindWalk(world, locator, search, from, to, blocked, cancel);
        var cuts = new List<AvoidCut>();
        while (route.Found && crossed(route) is { } area)
        {
            if (cuts.Count == MaxAreaCuts)
                return new(false, $"still enters {area.Name} after {MaxAreaCuts} cuts", [], 0, route.Stats, []);
            var cut = AvoidCut.Create(world, locator, area.Ring, area.MinY, area.MaxY, GroundTiles.Settings.SeamHeightTolerance, out var failure);
            if (cut is null)
                return new(false, $"enters {area.Name}; cutting it failed: {failure}", [], 0, route.Stats, []);
            cuts.Add(cut);
            (world, locator) = (cut.World, cut.Locator);
            var cutWorld = world;
            var start = from;
            if (!LocateStart(locator, ref start, out var startPoly))
                return new(false, $"start off the mesh without {area.Name}", [], 0, route.Stats, []);
            if (!LocateGoal(cutWorld, locator, startPoly, to, out var goal, out var end))
                return new(false, $"goal off the mesh without {area.Name}", [], 0, route.Stats, []);
            Func<int, int, bool> links = (tile, index) =>
                cutWorld.Tiles[tile].Transfers.Kind[index] == TransferKind.Link && !LandsInCut(cuts,
                    PolyRef.Make(cutWorld.LandingTile[tile][index], cutWorld.Tiles[tile].Transfers.LandingPoly[index]));
            if (!PieceReach.Get(cutWorld).CanReach(startPoly, goal, links, cancel))
                return new(false, $"no path round {area.Name}", [], 0, route.Stats, []);
            var path = search.Find(cutWorld, start, startPoly, end, goal, links, cancel: cancel);
            if (!path.Found)
                return new(false, $"{(path.Stats.NodeLimitHit ? "node limit" : "no path")} round {area.Name}", [], 0, path.Stats, []);
            var (points, length, crosses) = Finish(ref path, locator, end, to, blocked);
            route = new(!crosses, crosses ? "crosses collider change" : $"found round {area.Name}", points, length, path.Stats,
                path.Transfers ?? []);
        }
        return route;
    }

    public const int MaxAreaCuts = 4;

    private static bool LandsInCut(List<AvoidCut> cuts, long poly)
    {
        foreach (var cut in cuts)
            if (cut.IsCut(poly))
                return true;
        return false;
    }

    private static float Clearance(Vector3[] points, Vector2 center)
    {
        var least = float.MaxValue;
        for (var i = 0; i < points.Length; i++)
        {
            var a = new Vector2(points[i].X, points[i].Z);
            var b = i + 1 < points.Length ? new Vector2(points[i + 1].X, points[i + 1].Z) : a;
            var d = b - a;
            var u = d.LengthSquared() > 0 ? Math.Clamp(Vector2.Dot(center - a, d) / d.LengthSquared(), 0, 1) : 0;
            least = MathF.Min(least, Vector2.Distance(center, a + d * u));
        }
        return least;
    }

    public static bool CanWalk(NavWorld world, PointLocator locator, Vector3 from, Vector3 to, bool snapEnd) =>
        Walkable(world, locator, from, to, snapEnd) == true;

    public static bool? Walkable(NavWorld world, PointLocator locator, Vector3 from, Vector3 to, bool snapEnd)
    {
        if (!LocateStart(locator, ref from, out var start))
            return null;
        if (snapEnd)
            return InteractionPoint(world, locator, start, to, out _);
        if (!LocateGoal(world, locator, start, to, out var goal, out _))
            return null;
        return PieceReach.Get(world).CanWalk(start, goal);
    }

    internal readonly record struct Gate(ulong Id, Vector3 Center, Vector3 Scale, Quaternion Rotation);

    internal static Vector3[] GateSides(IEnumerable<Gate> gates)
    {
        var points = new List<Vector3>();
        foreach (var gate in gates)
        {
            var half = Vector3.Abs(gate.Scale);
            if (half.X <= half.Z) AddSides(gate, half, Vector3.UnitX * (half.X + 1), Vector3.UnitZ, half.Z);
            if (half.Z <= half.X) AddSides(gate, half, Vector3.UnitZ * (half.Z + 1), Vector3.UnitX, half.X);
        }
        return [.. points];

        void AddSides(in Gate gate, Vector3 half, Vector3 through, Vector3 along, float halfWidth)
        {
            for (var y = -half.Y; y <= half.Y; y += 3)
                for (var shift = 0f; shift <= halfWidth; shift = shift > 0 ? -shift : 2 - shift)
                {
                    var middle = along * shift + Vector3.UnitY * y;
                    points.Add(gate.Center + Vector3.Transform(middle - through, gate.Rotation));
                    points.Add(gate.Center + Vector3.Transform(middle + through, gate.Rotation));
                }
        }
    }

    private const float AbsentFloorReach = 15;

    internal static IEnumerable<(ulong Id, Vector3 Point)> GateApproaches(NavWorld world, PointLocator locator, Vector3 from, Vector3 to,
        IEnumerable<Gate> gates, CancellationToken cancel)
    {
        var start = locator.Locate(from, 2);
        var goal = locator.Locate(to, 2);
        if (start == PolyRef.None && !locator.Nearest(from, new(5, 5), 5, out start, out _) ||
            goal == PolyRef.None && !locator.Nearest(to, new(5, 5), 5, out goal, out _) &&
            !locator.Nearest(to, new(AbsentFloorReach), 3, out goal, out _)) yield break;
        var reach = PieceReach.Get(world);
        if (reach.CanWalk(start, goal, cancel)) yield break;
        var passages = new List<(ulong Id, long Near, Vector3 Point, long Far)>();
        var seen = new HashSet<(int Near, int Far)>();
        var (ahead, behind) = (new List<(long Poly, Vector3 Point)>(), new List<(long Poly, Vector3 Point)>());
        foreach (var gate in gates)
        {
            var (width, depth) = (MathF.Abs(gate.Scale.X), MathF.Abs(gate.Scale.Z));
            var square = MathF.Abs(width - depth) < 0.01f;
            seen.Clear();
            if (square || width < depth) AddPassages(gate, Vector3.UnitX, width, depth);
            if (square || depth < width) AddPassages(gate, Vector3.UnitZ, depth, width);
            if (!square) continue;
            var corner = Vector3.Normalize(new(1, 0, 1));
            AddPassages(gate, corner, width / corner.X, 0);
            AddPassages(gate, corner with { Z = -corner.Z }, width / corner.X, 0);
        }

        var leadsOn = new List<long> { goal };
        while (leadsOn.Count != 0)
        {
            var next = passages.FindAll(p => leadsOn.Exists(poly => reach.CanWalk(p.Far, poly, cancel)));
            passages.RemoveAll(next.Contains);
            leadsOn.Clear();
            var open = next.FindAll(p => reach.CanWalk(start, p.Near, cancel));
            foreach (var p in next)
                if (!open.Contains(p) && !leadsOn.Exists(poly => reach.PieceOf(poly) == reach.PieceOf(p.Near))) leadsOn.Add(p.Near);
            open.Sort((a, b) => Vector3.DistanceSquared(from, a.Point).CompareTo(Vector3.DistanceSquared(from, b.Point)));
            var reached = open.FindAll(p => Vector3.DistanceSquared(from, p.Point) <= 4);
            foreach (var p in open)
                if (!reached.Exists(at => at.Id == p.Id)) yield return (p.Id, p.Point);
            if (reached.Count != 0) yield break;
        }

        void AddPassages(in Gate gate, Vector3 through, float thickness, float halfWidth)
        {
            var height = MathF.Abs(gate.Scale.Y);
            var normal = Vector3.Transform(through, gate.Rotation);
            if (thickness >= height || Math.Abs(normal.Y) > .1f) return;
            var offset = normal * (thickness + 2);
            var along = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, normal));
            var local = Vector3.Transform(to - gate.Center, Quaternion.Conjugate(gate.Rotation));
            var inside = MathF.Abs(local.X) <= MathF.Abs(gate.Scale.X) && MathF.Abs(local.Y) <= height && MathF.Abs(local.Z) <= MathF.Abs(gate.Scale.Z);
            for (var shift = 0f; shift <= halfWidth; shift = shift > 0 ? -shift : 2 - shift)
            {
                var middle = gate.Center + along * shift;
                Floors(middle + offset, ahead);
                Floors(middle - offset, behind);
                foreach (var near in ahead) Add(gate.Id, near, behind);
                foreach (var near in behind) Add(gate.Id, near, ahead);
            }

            void Floors(Vector3 middle, List<(long Poly, Vector3 Point)> into)
            {
                into.Clear();
                locator.Floors(middle + Vector3.UnitY * height, .75f, into);
                into.RemoveAll(floor => floor.Point.Y < middle.Y - height - 3 ||
                    new Vector2(floor.Point.X - middle.X, floor.Point.Z - middle.Z).LengthSquared() > .75f * .75f);
            }

            void Add(ulong id, (long Poly, Vector3 Point) near, List<(long Poly, Vector3 Point)> across)
            {
                (long Poly, Vector3 Point)? far = inside ? (goal, to) : null;
                if (!inside)
                    foreach (var floor in across)
                        if (MathF.Abs(Vector3.Dot(floor.Point - near.Point, along)) <= .75f &&
                            (far is not { } best || MathF.Abs(floor.Point.Y - near.Point.Y) < MathF.Abs(best.Point.Y - near.Point.Y))) far = floor;
                if (far is not { } other || MathF.Abs(other.Point.Y - near.Point.Y) > 2 * (thickness + 2)) return;
                var (a, b) = (reach.PieceOf(near.Poly), reach.PieceOf(other.Poly));
                if (a != b && seen.Add((a, b))) passages.Add((id, near.Poly, near.Point, other.Poly));
            }
        }
    }

    internal static Vector3? WalkableInteractionPoint(NavWorld world, PointLocator locator, Vector3 from, Vector3 center, float halfHeight) =>
        LocateStart(locator, ref from, out var start) && InteractionPoint(world, locator, start, center, out var point, halfHeight)
            ? point : null;

    internal const float InteractionRadius = 5;
    private static bool InteractionPoint(NavWorld world, PointLocator locator, long start, Vector3 center, out Vector3 point, float halfHeight = 4f)
    {
        var nearest = new InteractionGoal(PieceReach.Get(world), start, center.Y, halfHeight);
        locator.VisitWithin(center, InteractionRadius, halfHeight, ref nearest);
        point = nearest.Point;
        return nearest.Found;
    }

    private struct InteractionGoal(PieceReach reach, long start, float centerY, float halfHeight) : PointLocator.IPointVisitor
    {
        private readonly int? onlyPiece = reach.IsolatedWalkOrigin(start);
        private float best = float.PositiveInfinity;
        internal readonly bool Found => best < float.PositiveInfinity;
        internal Vector3 Point { get; private set; }

        public readonly bool Accept(long poly) => onlyPiece == null || reach.PieceOf(poly) == onlyPiece.Value;

        public bool Visit(long poly, Vector3 point, float distanceSquared)
        {
            if (distanceSquared >= best || MathF.Abs(point.Y - centerY) > halfHeight ||
                (onlyPiece == null && !reach.CanWalk(start, poly))) return false;
            best = distanceSquared;
            Point = point;
            return best == 0;
        }
    }

    private readonly struct WalkingGoals(PieceReach reach, long start,
        List<(long Poly, Vector3 Point)> goals, CancellationToken cancel) : PointLocator.IPointVisitor
    {
        public bool Accept(long poly) => true;

        public bool Visit(long poly, Vector3 point, float distanceSquared)
        {
            if (reach.CanWalk(start, poly, cancel))
                goals.Add((poly, point));
            return false;
        }
    }

    private static bool LocateStart(PointLocator locator, ref Vector3 from, out long start)
    {
        start = locator.Locate(from, 2f);
        return start != PolyRef.None || locator.Nearest(from, new(2, 2), 3, out start, out from);
    }

    private static bool LocateGoal(NavWorld world, PointLocator locator, long start, Vector3 to, out long goal, out Vector3 end)
    {
        goal = locator.Locate(to, 2f);
        end = to;
        if (goal == PolyRef.None && !locator.Nearest(to, new(5, 5), 5, out goal, out end))
            return false;
        var reach = PieceReach.Get(world);
        if (start == PolyRef.None || reach.CanWalk(start, goal))
            return true;
        var surface = end;
        if (surface == to && !locator.Nearest(to, new(0.01f), 2, out _, out surface) || surface.Y <= to.Y + GroundTiles.Body.StepHeight)
            return true;
        if (locator.Nearest(to, new(2 * GroundTiles.Body.Radius), 5, poly => reach.CanWalk(start, poly), out var beside, out var floor) && floor.Y <= to.Y)
            (goal, end) = (beside, floor);
        return true;
    }

    private static bool OnMesh(PointLocator locator, Vector3 to, float height) =>
        locator.Locate(to, height) != PolyRef.None ||
        locator.Locate(to, 2f) == PolyRef.None && locator.Nearest(to, new(5, 5), 5, out _, out var end) &&
        Math.Abs(end.Y - to.Y) <= height && Vector2.DistanceSquared(new(end.X, end.Z), new(to.X, to.Z)) <= 0.05f * 0.05f;

    private static (Vector3[] Points, float Length, bool Crosses) Finish(ref GroundPath path, PointLocator locator, Vector3 end,
        Vector3 to, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, JumpPlan[]? plans = null,
        Func<Aabb, BodyQueries?>? collision = null, BodyParams? body = null)
    {
        var points = RouteClearance.Apply(path.Points, path.Transfers, locator, 0.2f);
        var transfers = path.Transfers;
        RouteClearance.BendOntoRamps(path.Points, ref points, ref transfers, locator);
        if (plans is { Length: > 0 } && body != null && collision != null)
        {
            AdjustLandingCorners(points, transfers!, plans, collision, body);
            points = RemoveBlockedApproachCorners(points, transfers!, collision, body);
        }
        path = path with { Transfers = transfers };
        if (Vector3.DistanceSquared(end, to) > 0.01f * 0.01f)
        {
            Array.Resize(ref points, points.Length + 1);
            points[^1] = to;
        }
        var length = 0f;
        var crosses = false;
        int tileCount = points.Length > 1 ? blocked.Count : 0;
        for (var i = 1; i < points.Length; i++)
        {
            var a = new Vector2(points[i - 1].X, points[i - 1].Z);
            var b = new Vector2(points[i].X, points[i].Z);
            length += Vector2.Distance(a, b);
            if (tileCount != 0 && !crosses)
                crosses = CrossesAny(a, b - a, blocked, tileCount);
        }
        return (points, length, crosses);
    }

    public static bool CrossesChange(Vector3 from, Vector3 to, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked)
    {
        int count = blocked.Count;
        if (count == 0) return false;
        var start = new Vector2(from.X, from.Z);
        return CrossesAny(start, new Vector2(to.X, to.Z) - start, blocked, count);
    }

    private static bool CrossesAny(Vector2 start, Vector2 delta, IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, int count)
    {
        if (blocked.GetType() == typeof(List<(Vector2, Vector2)>))
            return CrossesTiles(start, delta, CollectionsMarshal.AsSpan((List<(Vector2, Vector2)>)blocked));
        if (blocked is (Vector2, Vector2)[] array)
            return CrossesTiles(start, delta, array);

        for (int i = 0; i < count; ++i)
        {
            var tile = blocked[i];
            if (ClipSegment(start, delta, tile.Min, tile.Max))
                return true;
        }
        return false;
    }

    private static bool CrossesTiles(Vector2 start, Vector2 delta, ReadOnlySpan<(Vector2 Min, Vector2 Max)> tiles)
    {
        var reach = Vector2.Abs(delta);
        foreach (var (min, max) in tiles)
        {
            if (min.X <= max.X && (min.X - start.X > reach.X || start.X - max.X > reach.X))
                continue;
            if (min.Y <= max.Y && (min.Y - start.Y > reach.Y || start.Y - max.Y > reach.Y))
                continue;
            if (ClipSegment(start, delta, min, max))
                return true;
        }
        return false;
    }

    public static RouteResult FindRoute(NavWorld world, PointLocator locator, PolyanyaSearch search, Vector3 from, Vector3 to,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, bool transfers, Func<Aabb, BodyQueries?>? collision,
        BodyParams? body, JumpPhysics? physics, float[]? rates, CancellationToken cancel,
        IReadOnlySet<(int, int)>? excluded = null, float maxDrop = 9f,
        IReadOnlySet<(int Tile, int Index)>? fromRest = null, bool sprintReady = false, bool dropsOnly = false)
    {
        if (!LocateStart(locator, ref from, out var start))
            return new(false, "start off mesh", [], 0, default, [], [], 0);
        if (!LocateGoal(world, locator, transfers ? PolyRef.None : start, to, out var goal, out var end))
            return new(false, "goal off mesh", [], 0, default, [], [], 0);
        if (!transfers && !PieceReach.Get(world).CanWalk(start, goal, cancel))
            return new(false, "no path", [], 0, default, [], [], 0);

        var validated = transfers
            ? FindValidated(world, search, collision ?? throw new ArgumentNullException(nameof(collision)),
                body ?? throw new ArgumentNullException(nameof(body)), physics ?? throw new ArgumentNullException(nameof(physics)),
                from, start, end, goal, rates, excluded, maxDrop, cancel, fromRest, sprintReady, locator, dropsOnly)
            : null;
        var path = validated?.Path ?? search.Find(world, from, start, end, goal, LinksOnly(world), cancel: cancel);
        if (validated != null && path.Found && from.Y - end.Y > TransferGenerator.JumpDownLimit &&
            path.Transfers is { } candidates && Array.Exists(candidates, t => t.Kind is not (TransferKind.Drop or TransferKind.Link)))
        {
            var descent = FindValidated(world, search, collision!, body!, physics!, from, start, end, goal,
                rates, excluded, maxDrop, cancel, fromRest, locator: locator, dropsOnly: true);
            if (descent.Path.Found && descent.UnvalidatedTransfers.Length == 0 &&
                descent.Path.Transfers is { } steps && Array.Exists(steps, t => t.Kind == TransferKind.Drop))
            {
                var dropPath = descent.Path;
                var dropRoute = Finish(ref dropPath, locator, end, to, blocked, descent.Plans, collision, body);
                if (!dropRoute.Crosses)
                    return new(true, "found via validated drops", dropRoute.Points, dropRoute.Length,
                        dropPath.Stats, dropPath.Transfers ?? [], descent.Plans, descent.Rounds)
                        { RejectedTransfers = descent.RejectedTransfers };
            }
        }
        var nodeLimitHit = validated?.NodeLimitHit == true || path.Stats.NodeLimitHit;
        if (!path.Found)
            return new(false, path.Stats.NodeLimitHit ? "node limit" : "no path", [], 0, path.Stats, [], [], validated?.Rounds ?? 0)
                { NodeLimitHit = nodeLimitHit, RejectedTransfers = validated?.RejectedTransfers ?? [],
                    UnvalidatedTransfers = validated?.UnvalidatedTransfers ?? [] };
        if (validated is { UnvalidatedTransfers.Length: 0 } && path.Transfers is { Length: >= 3 })
        {
            validated = RemoveJumpBacktracks(world, locator, search, validated, cancel);
            path = validated.Path;
        }
        var (points, length, crosses) = Finish(ref path, locator, end, to, blocked, validated?.Plans, collision, body);
        return new(!crosses, crosses ? "crosses collider change" :
            nodeLimitHit ? "found (walking: jump search over node limit)" : "found", points, length, path.Stats,
            path.Transfers ?? [], validated?.Plans ?? [], validated?.Rounds ?? 0)
            { NodeLimitHit = nodeLimitHit, RejectedTransfers = validated?.RejectedTransfers ?? [],
                UnvalidatedTransfers = validated?.UnvalidatedTransfers ?? [] };
    }

    internal static RouteResult FindDestination(NavWorld world, PointLocator locator, Vector3 from, Vector3 to,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, bool jumps, Func<Aabb, BodyQueries?> collision,
        BodyParams body, JumpPhysics physics, float[] rates,
        IReadOnlySet<(int, int)>? excluded, float maxDrop, IReadOnlySet<(int, int)>? fromRest, bool sprintReady, CancellationToken cancel,
        Func<object?>? collisionVersion = null, PolyanyaSearch? search = null)
    {
        search ??= NewSearch();
        var route = FindRoute(world, locator, search, from, to, blocked, jumps, collision, body, physics,
            rates, cancel, excluded, maxDrop, fromRest, sprintReady);
        var diameter = 2 * body.Radius;
        if (route.Reason == "no path" && locator.Locate(to, body.StepHeight) == PolyRef.None &&
            collision(new Aabb(to, to + Vector3.UnitY * body.CenterHeight).Expand(diameter + body.Radius)) is { } localBody &&
            !localBody.Clear(to) && locator.Locate(from) is var origin && origin != PolyRef.None &&
            InteractionPoint(world, locator, origin, to, out var approach) &&
            Vector3.DistanceSquared(approach, to) <= diameter * diameter && Math.Abs(approach.Y - to.Y) <= body.StepHeight &&
            localBody.Clear(approach))
        {
            var walk = FindRoute(world, locator, search, from, approach, blocked, false, null, null, null, null, cancel);
            if (walk.Found) return walk with { Reason = "found near blocked goal" };
        }
        if (jumps && !route.Found && route.Reason is "start off mesh" or "no path" &&
            LedgeStep(collision, from, to, blocked, maxDrop, cancel) is { } step) return step;
        if (!jumps || (route.Found ? OnMesh(locator, to, body.StepHeight)
            : route.Reason is not ("no path" or "goal off mesh"))) return route;
        if (route.Reason == "no path" && FindWalkOffs(world, locator, collision, from, to, blocked, maxDrop, cancel)
            is { } descent) return descent;
        var jump = FindPointJump(world, locator, search, from, to, blocked, collision, body, physics,
            rates, sprintReady, maxDrop, collisionVersion, null, excluded, fromRest, cancel);
        if (jump.Found) return jump;
        if (route.Reason == "no path" && locator.Locate(from, 2) is var start && start != PolyRef.None &&
            collision(new Aabb(to, to + Vector3.UnitY * Math.Min(maxDrop, 12)).Expand(7)) is { } local)
        {
            var reach = PieceReach.Get(world);
            var piece = reach.PieceOf(start);
            foreach (var (_, crossing) in RidgeDescents(world, locator, local, reach, to, p => p == piece, maxDrop, cancel))
                if (crossing.Walk(world, locator, collision, from, blocked, cancel) is { } descentRoute) return descentRoute;
        }
        return route;
    }

    public static bool SegmentCrossesRect(Vector2 from, Vector2 to, Vector2 min, Vector2 max)
        => ClipSegment(from, to - from, min, max);

    private static bool ClipSegment(Vector2 from, Vector2 delta, Vector2 min, Vector2 max)
    {
        var start = 0f;
        var end = 1f;
        bool clip(float p, float d, float low, float high)
        {
            if (MathF.Abs(d) < 1e-6f)
                return p >= low && p <= high;
            var a = (low - p) / d;
            var b = (high - p) / d;
            if (a > b)
                (a, b) = (b, a);
            start = MathF.Max(start, a);
            end = MathF.Min(end, b);
            return start <= end;
        }
        return clip(from.X, delta.X, min.X, max.X) && clip(from.Y, delta.Y, min.Y, max.Y);
    }
}
