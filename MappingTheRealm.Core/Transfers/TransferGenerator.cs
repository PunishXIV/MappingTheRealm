using System.Numerics;
using System.Diagnostics;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Search;

namespace MappingTheRealm.Transfers;

public readonly record struct RescueOption(TransferKind Kind, float Rest, Vector2 Direction, Vector3 Takeoff,
    Vector3 Landing, float Drop);

public sealed class GapFillState
{
    internal readonly List<(int, Vector3, Vector3, long, Vector2, TransferKind, float, float)> Items;
    internal readonly HashSet<(int, int)> Linked;
    internal readonly Dictionary<(int, int), TransferGenerator.GapPair> NormalPairs;
    internal readonly HashSet<(int, int)> Attempted;
    internal readonly int NormalCalls;
    internal readonly int GapFillAdded;
    internal readonly bool NormalBudgetHit;
    public bool HasExtendedWork { get; }

    internal GapFillState(List<(int, Vector3, Vector3, long, Vector2, TransferKind, float, float)> items,
        HashSet<(int, int)> linked, Dictionary<(int, int), TransferGenerator.GapPair> normalPairs,
        HashSet<(int, int)> attempted, int normalCalls, int gapFillAdded, bool normalBudgetHit, bool hasExtendedWork)
    {
        Items = items;
        Linked = linked;
        NormalPairs = normalPairs;
        Attempted = attempted;
        NormalCalls = normalCalls;
        GapFillAdded = gapFillAdded;
        NormalBudgetHit = normalBudgetHit;
        HasExtendedWork = hasExtendedWork;
    }
}

public sealed partial class TransferGenerator(BodyQueries body, BodyParams bodyParams, JumpPhysics physics,
    NavWorld? cachedWorld, PointLocator? cachedLocator)
{
    public TransferGenerator(BodyQueries body, BodyParams bodyParams, JumpPhysics physics)
        : this(body, bodyParams, physics, null, null) { }
    public const int PruneNodeLimit = 16_800;
    private static long pruneNodeLimitHits;
    public static long PruneNodeLimitHits => Interlocked.Read(ref pruneNodeLimitHits);
    public const float Spacing = 1f;
    public const float WalkSpeed = 2.4f;
    public const float RunUp = 1f;
    private const float WindUpReach = 0.45f;
    public const float JumpDownLimit = 3f;
    private const float MinDrop = 0.6f;
    private const float MaxReach = 5.5f;
    private float DropDepthToCollisionFloor(float height) => MathF.Max(0, height - body.Soup.Bounds.Min.Y);
    private const float AimInset = 0.75f;
    private const int MaxTargets = 4;
    private const float HeightSlack = 0.1f;
    private const int MaxSpeeds = 2;
    private const float BandWidth = MathF.PI / 6;
    private const float MinSaving = 1f;
    private const float DropPenalty = 1f;
    private const float JumpPenalty = 2f;
    private const float SprintJumpPenalty = JumpPenalty + 1.5f;
    private const float WalkJumpPenalty = 2.5f;
    private const float StandingJumpPenalty = 3f;
    private const float StandBack = 0.3f;
    private const float Dt = 1 / 30f;
    private const float LandingTolerance = 1f;
    internal const float SampledLandingTolerance = 0.5f;
    private const float DepthReserve = 0.5f;
    private static readonly float[] ValidationRates = [30, 36, 60, 90];
    private static readonly float[] GenerationRates = [30, 60];
    private static readonly float[] EvenFrames = [1];
    private static readonly float[] UnevenFrames = [0.97f, 1.03f];

    private static readonly float[] Fan = [0, MathF.PI / 6, -MathF.PI / 6];
    private const float PressPastTakeoff = 0.05f;
    private static readonly float[] FitTurns = [0, MathF.PI / 90, -MathF.PI / 90, MathF.PI / 45, -MathF.PI / 45];
    private static readonly float[] Insets = [0.05f, 0.15f, 0.25f, 0.35f, 0.45f, 0.55f, 0.65f, 0.75f];
    private static readonly float[] HeldInsets = HeldOrder();

    private static float[] HeldOrder()
    {
        var order = new float[Insets.Length];
        var next = 0;
        for (var i = Insets.Length - 1; i >= 0; i--)
            if (Insets[i] <= WindUpReach + 1e-3f)
                order[next++] = Insets[i];
        for (var i = 0; i < Insets.Length; i++)
            if (Insets[i] > WindUpReach + 1e-3f)
                order[next++] = Insets[i];
        return order;
    }
    private const float SmallPiece = 2f;
    private const float SmallSpacing = 0.25f;
    private const float AimedSpacing = 0.3f;
    private const int MaxAimed = 2;
    private const float PeakSource = 4f;
    private const float CornerInset = 0.1f;
    private const float PeakSpacing = 0.25f;
    private static readonly float[] PeakInsets = [0.05f, 0.25f, 0.45f];
    private static readonly float[] OverhangDistances = [1f, 1.75f, 2.5f, 3.25f];
    private const int PeakSpeeds = 4;
    private const int PeakBudget = 80;
    private const int GapFillBudget = 50;
    private const int ExtendedGapFillBudget = 3000;
    private const int SprintGapFillBudget = 3000;
    private static readonly (TransferKind Kind, float FromRest)[] JumpVariants =
        [(TransferKind.Jump, 0), (TransferKind.WalkJump, 0), (TransferKind.StandingJump, 0), (TransferKind.StandingJump, 0.015f),
         (TransferKind.StandingJump, 0.05f), (TransferKind.StandingJump, 0.1f), (TransferKind.StandingJump, 0.15f),
         (TransferKind.StandingJump, 0.25f), (TransferKind.StandingJump, 0.4f)];
    private static readonly (TransferKind Kind, float FromRest)[] StraightVariants = JumpVariants[..3];
    private static readonly float[] Straight = [0];
    private static readonly float[] ShortBacks = [0, StandBack];
    private static readonly float[] LongBacks = [0, StandBack, 2 * StandBack, 1];
    private static readonly IComparer<(float K, Vector3 Point, int Toward)> PointOrder =
        Comparer<(float K, Vector3 Point, int Toward)>.Create(static (x, y) => x.K.CompareTo(y.K));
    private readonly TransferTrace trace = new(body);
    private readonly List<float> scratch = [];
    private readonly Dictionary<(Vector3, Vector3, Vector2, TransferKind, float), bool> held = [];
    private readonly Dictionary<(Vector3, Vector3, Vector2, TransferKind, float), bool> extendedHeld = [];
    private readonly HashSet<(Vector3, Vector3, Vector2, TransferKind, float)> extendedGapFill = [];
    private readonly List<(Vector3, Vector3, Vector2, TransferKind, float)> stallChecks = [];
    private readonly Replay validationReplay = new(body, bodyParams, physics);
    private readonly JumpPhysics sprintPhysics = physics with { RunSpeed = JumpPhysics.SprintSpeed };
    private readonly Replay extendedReplay = new(body, bodyParams, physics) { FaceLanding = true, SlopeCatch = true };
    private bool extended;
    private Replay ActiveReplay => extended ? extendedReplay : validationReplay;
    private readonly List<(float K, Vector3 Point, int Toward)> points = [];
    private readonly List<(float Distance, int Band, Vector2 Direction, int Piece, float Rise, int Index)> targetCandidates = [];
    private readonly List<(Vector2 Direction, int Piece, float Distance, float Rise)> selectedTargets = [];
    private readonly HashSet<int> targetPieces = [];
    private readonly HashSet<(int Band, bool Up)> targetBands = [];
    private readonly (TransferKind Kind, float FromRest)[] speedVariants = new (TransferKind, float)[JumpVariants.Length];
    private readonly TransferFilter transferFilter = new();
    private readonly CostOrder costOrder = new();
    public bool GapFillBudgetHit { get; private set; }
    public int GapFillAdded { get; private set; }
    public int GapFillAlreadyConnected { get; private set; }

    public void Rescue(Vector3 standing, float[] rates, float maxDrop, List<RescueOption> results, CancellationToken cancel = default)
    {
        RescueCore(standing, rates, maxDrop, results, cancel);
        if (results.Count != 0)
            return;
        extended = true;
        try { RescueCore(standing, rates, maxDrop, results, cancel); }
        finally { extended = false; }
    }

    private void RescueCore(Vector3 standing, float[] rates, float maxDrop, List<RescueOption> results, CancellationToken cancel)
    {
        results.Clear();
        if (rates.Length == 0 || !body.Clear(standing))
            return;
        var replay = ActiveReplay;
        var landings = new List<Vector3>();
        for (var directionIndex = 0; directionIndex < 24; directionIndex++)
        {
            cancel.ThrowIfCancellationRequested();
            var angle = directionIndex * MathF.PI / 12;
            var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            for (var variant = 0; variant < 3; variant++)
            {
                var kind = variant == 0 ? TransferKind.Drop : TransferKind.StandingJump;
                if (PressedInWater(body, kind, standing))
                    continue;
                var rest = variant == 2 ? 0.5f : 0f;
                var takeoff = standing + new Vector3(direction.X * rest, 0, direction.Y * rest);
                var frames = variant == 0 ? EvenFrames : UnevenFrames;
                Vector3? landing = null;
                var valid = true;
                landings.Clear();
                foreach (var fps in rates)
                foreach (var frame in frames)
                {
                    cancel.ThrowIfCancellationRequested();
                    var pathFrames = trace.Reset();
                    var result = variant == 0
                        ? replay.Simulate(standing, direction, 0, physics.RunSpeed, 0, jump: false, frame / fps,
                            maxDrop, trace: pathFrames)
                        : replay.Simulate(standing, direction, 0, physics.RunSpeed, rest, jump: true, frame / fps,
                            maxDrop, trace: pathFrames, pressSpeed: PressSpeed(rest));
                    var point = result.Landing;
                    if (result.Outcome != ReplayOutcome.Landed || trace.LeavesSolid(point) || result.UnsafeNearMiss)
                    {
                        valid = false;
                        break;
                    }
                    for (var i = 0; i < landings.Count; i++)
                        if (Vector3.Distance(landings[i], point) > 0.5f)
                        {
                            valid = false;
                            break;
                        }
                    if (!valid)
                        break;
                    landings.Add(point);
                    landing ??= point;
                }
                if (!valid || landing is not { } landed)
                    continue;
                var drop = standing.Y - landed.Y;
                if (drop > maxDrop || (drop < 0.5f &&
                    Vector2.Distance(new(standing.X, standing.Z), new(landed.X, landed.Z)) < 0.5f))
                    continue;
                results.Add(new(kind, rest, direction, takeoff, landed, drop));
            }
        }
        results.Sort(static (a, b) =>
        {
            var byDrop = a.Drop.CompareTo(b.Drop);
            if (byDrop != 0) return byDrop;
            var first = a.Kind == TransferKind.Drop ? 0 : a.Rest == 0 ? 1 : 2;
            var second = b.Kind == TransferKind.Drop ? 0 : b.Rest == 0 ? 1 : 2;
            return first.CompareTo(second);
        });
    }

    internal readonly record struct GapCandidate(int SourcePoly, long TargetPoly, Vector3 Target, float Distance, float Rise,
        int EdgeIndex, Vector3 EdgePoint);
    internal sealed class GapPair(int source, int target)
    {
        public int Source = source;
        public int Target = target;
        public float ReachMargin;
        public bool SmallPlatforms;
        public readonly List<GapCandidate> Candidates = [];
    }
    private static readonly IComparer<GapPair> GapMarginOrder = Comparer<GapPair>.Create(static (a, b) =>
    {
        var margin = b.ReachMargin.CompareTo(a.ReachMargin);
        return margin != 0 ? margin : a.Candidates[0].Distance.CompareTo(b.Candidates[0].Distance);
    });

    private sealed class TransferFilter
    {
        public bool[] Kept = [];
        public bool Allows(int tile, int index) => tile == 0 && Kept[index];
    }

    private sealed class CostOrder : IComparer<int>
    {
        public TileTransfers Transfers = null!;
        public int Compare(int a, int b)
        {
            var order = Transfers.Cost[a].CompareTo(Transfers.Cost[b]);
            return order != 0 ? order : a.CompareTo(b);
        }
    }

    private bool Holds((int, Vector3 Takeoff, Vector3 Landing, long, Vector2 Direction, TransferKind Kind, float, float FromRest) c)
    {
        if (BuildProfile.Current is { } profile) { profile.Holds[(int)profile.Phase]++; profile.SourcePoly = c.Item1; }
        var key = (c.Takeoff, c.Landing, c.Direction, c.Kind, c.FromRest);
        var previous = extended;
        extended |= extendedGapFill.Contains(key);
        try
        {
            var cache = extended ? extendedHeld : held;
            if (!cache.TryGetValue(key, out var holds))
            {
                if (!extended && validationReplay.StopStalled) stallChecks.Add(key);
                var validationProfile = BuildProfile.Current;
                if (validationProfile is not null) validationProfile.InHolds = true;
                try { cache[key] = holds = Error(c.Kind, c.FromRest, c.Takeoff, c.Landing, c.Direction, GenerationRates, uneven: true) is not null; }
                finally { if (validationProfile is not null) validationProfile.InHolds = false; }
            }
            return holds;
        }
        finally { extended = previous; }
    }

    private float JumpUpLimit => physics.Apex;

    private readonly record struct Edge(int Poly, EdgeKind Kind, Vector3 A, Vector3 B, Vector2 Outward);

    private readonly record struct Bounds(float MinX, float MaxX, float MinZ, float MaxZ, float MinY, float MaxY, Vector2 Centre);

    public TileTransfers Generate(NavTile tile, CancellationToken cancel = default) => Generate(tile, [], 0, cancel);

    public TileTransfers Generate(NavTile tile, IReadOnlyList<NavTile> neighbours, double seamHeightTolerance, CancellationToken cancel = default)
        => Generate(tile, neighbours, seamHeightTolerance, null, cancel);

    public TileTransfers Generate(NavTile tile, IReadOnlyList<NavTile> neighbours, double seamHeightTolerance,
        bool[]? takeoffMask, CancellationToken cancel)
        => GenerateCore(tile, neighbours, seamHeightTolerance, takeoffMask, true, cancel).Transfers;

    public (TileTransfers Normal, GapFillState State) GenerateNormal(NavTile tile, IReadOnlyList<NavTile> neighbours,
        double seamHeightTolerance, CancellationToken cancel = default) => GenerateNormal(tile, neighbours, seamHeightTolerance, null, cancel);

    public (TileTransfers Normal, GapFillState State) GenerateNormal(NavTile tile, IReadOnlyList<NavTile> neighbours,
        double seamHeightTolerance, bool[]? takeoffMask, CancellationToken cancel = default)
        => GenerateCore(tile, neighbours, seamHeightTolerance, takeoffMask, false, cancel);

    private (TileTransfers Transfers, GapFillState State) GenerateCore(NavTile tile, IReadOnlyList<NavTile> neighbours,
        double seamHeightTolerance, bool[]? takeoffMask, bool complete, CancellationToken cancel)
    {
        if (takeoffMask is not null && takeoffMask.Length != tile.PolyCount)
            throw new ArgumentException("Takeoff mask length must match the tile's polygon count", nameof(takeoffMask));
        var profile = BuildProfile.Current;
        var lap = profile is null ? 0 : Stopwatch.GetTimestamp();
        if (profile is not null) profile.Phase = BuildProfile.Stage.NormalSetup;
        NavTile[] tiles = [tile, .. neighbours];
        var world = cachedWorld ?? (neighbours.Count == 0 ? NavWorld.Unlinked(tile) : NavWorld.WithSeams(tiles, TileLinker.Link(tiles, seamHeightTolerance)));
        var replay = validationReplay;
        var locator = cachedLocator ?? new PointLocator(world);
        var items = new List<(int, Vector3, Vector3, long, Vector2, TransferKind, float, float)>();
        held.Clear();
        stallChecks.Clear();
        extendedHeld.Clear();
        extendedGapFill.Clear();
        GapFillBudgetHit = false;
        GapFillAdded = 0;
        GapFillAlreadyConnected = 0;
        var edges = new List<Edge>();
        var sourceEdges = takeoffMask is null ? edges : new List<Edge>();
        var bounds = new Bounds[tiles.Length][];
        var targets = new List<long>();
        var extendedTargets = new List<long>();
        var extendedReach = SprintReach(-JumpDownLimit);
        for (var t = 0; t < tiles.Length; t++)
        {
            var mesh = tiles[t];
            bounds[t] = new Bounds[mesh.PolyCount];
            for (var p = 0; p < mesh.PolyCount; p++)
            {
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                var centre = Vector2.Zero;
                var n = mesh.EdgeCount(p);
                for (var e = 0; e < n; e++)
                {
                    var kind = mesh.EdgeKinds[mesh.PolyStart[p] + e];
                    int va = mesh.VertexOf(p, e), vb = mesh.VertexOf(p, e + 1);
                    var (a, b) = (new Vector3(mesh.X[va], mesh.Y[va], mesh.Z[va]), new Vector3(mesh.X[vb], mesh.Y[vb], mesh.Z[vb]));
                    (minX, maxX, minZ, maxZ) = (MathF.Min(minX, a.X), MathF.Max(maxX, a.X), MathF.Min(minZ, a.Z), MathF.Max(maxZ, a.Z));
                    centre += new Vector2(a.X, a.Z) / n;
                    var along = new Vector2(b.X - a.X, b.Z - a.Z);
                    if (t == 0 && kind is EdgeKind.Ledge or EdgeKind.StepUp or EdgeKind.Wall && along.Length() >= 1e-3f)
                    {
                        var edge = new Edge(p, kind, a, b, new Vector2(along.Y, -along.X) / along.Length());
                        edges.Add(edge);
                        if (takeoffMask is not null && takeoffMask[p]) sourceEdges.Add(edge);
                    }
                }
                var box = bounds[t][p] = new(minX, maxX, minZ, maxZ, mesh.PolyMinY[p], mesh.PolyMaxY[p], centre);
                if (t == 0 || (box.MaxX > tile.BoundsMin.X - MaxReach && box.MinX < tile.BoundsMax.X + MaxReach
                    && box.MaxZ > tile.BoundsMin.Z - MaxReach && box.MinZ < tile.BoundsMax.Z + MaxReach))
                    targets.Add(PolyRef.Make(t, p));
                if (t == 0 || (box.MaxX > tile.BoundsMin.X - extendedReach && box.MinX < tile.BoundsMax.X + extendedReach
                    && box.MaxZ > tile.BoundsMin.Z - extendedReach && box.MinZ < tile.BoundsMax.Z + extendedReach))
                    extendedTargets.Add(PolyRef.Make(t, p));
            }
        }
        var component = world.PolygonComponents.Pieces;
        int Piece(long polyRef) => component[PolyRef.Tile(polyRef)][PolyRef.Poly(polyRef)];
        var pieceSize = new Dictionary<int, (float MinX, float MaxX, float MinZ, float MaxZ)>();
        for (var t = 0; t < tiles.Length; t++)
            for (var p = 0; p < tiles[t].PolyCount; p++)
            {
                var box = bounds[t][p];
                pieceSize[component[t][p]] = pieceSize.TryGetValue(component[t][p], out var s)
                    ? (MathF.Min(s.MinX, box.MinX), MathF.Max(s.MaxX, box.MaxX), MathF.Min(s.MinZ, box.MinZ), MathF.Max(s.MaxZ, box.MaxZ))
                    : (box.MinX, box.MaxX, box.MinZ, box.MaxZ);
            }
        var smallPieces = new Dictionary<int, (Vector2 Centre, float MinY, float MaxY)>();
        foreach (var (piece, size) in pieceSize)
            if (MathF.Max(size.MaxX - size.MinX, size.MaxZ - size.MinZ) < SmallPiece)
                smallPieces[piece] = (new((size.MinX + size.MaxX) / 2, (size.MinZ + size.MaxZ) / 2), float.MaxValue, float.MinValue);
        for (var t = 0; t < tiles.Length; t++)
            for (var p = 0; p < tiles[t].PolyCount; p++)
                if (smallPieces.TryGetValue(component[t][p], out var sp))
                    smallPieces[component[t][p]] = sp with { MinY = MathF.Min(sp.MinY, bounds[t][p].MinY), MaxY = MathF.Max(sp.MaxY, bounds[t][p].MaxY) };
        profile?.Lap(ref lap, BuildProfile.Stage.Edge);
        foreach (var (p, kind, a, b, outward) in sourceEdges)
        {
            if (profile is not null) { profile.SourcePoly = p; profile.BoundaryEdges++; }
            cancel.ThrowIfCancellationRequested();
            var size = pieceSize[component[0][p]];
            var small = MathF.Max(size.MaxX - size.MinX, size.MaxZ - size.MinZ) < SmallPiece;
            var along = Vector2.Normalize(new Vector2(b.X - a.X, b.Z - a.Z));
            var narrow = MathF.Abs(along.X) * (size.MaxX - size.MinX) + MathF.Abs(along.Y) * (size.MaxZ - size.MinZ) < SmallPiece;
            EdgePoints(a, b, small, narrow, points);
            var regular = points.Count;
            foreach (var (piece, (centre, minY, maxY)) in smallPieces)
            {
                if (piece == component[0][p] || minY > a.Y + JumpUpLimit + HeightSlack || maxY <= a.Y + bodyParams.StepHeight)
                    continue;
                var (a2, ab) = (new Vector2(a.X, a.Z), new Vector2(b.X - a.X, b.Z - a.Z));
                var u = Math.Clamp(Vector2.Dot(centre - a2, ab) / MathF.Max(ab.LengthSquared(), 1e-6f), 0, 1);
                var on = a2 + ab * u;
                if (Vector2.Dot(centre - on, outward) <= 0 || Vector2.Distance(on, centre) > MaxReach
                    || TooNear(points, on))
                    continue;
                points.Add((Vector2.Distance(on, centre), Vector3.Lerp(a, b, u), piece));
            }
            points.Sort(regular, points.Count - regular, PointOrder);
            if (points.Count > regular + MaxAimed)
                points.RemoveRange(regular + MaxAimed, points.Count - regular - MaxAimed);
            if (profile is not null) profile.EdgePoints += points.Count;
            for (var i = regular; i < points.Count; i++)
                points[i] = points[i] with { K = 1 };
            foreach (var (k, edgePoint, toward) in points)
            {
                if (Inside(edgePoint, outward) is not { } takeoff)
                    continue;
                var facing = Facing(edges, new(edgePoint.X, edgePoint.Z), outward);
                if (kind == EdgeKind.Ledge && toward < 0)
                    foreach (var angle in ((int)k & 1) == 0 ? Fan : Straight)
                    {
                        var direction = Rotate(facing, angle);
                        if (Vector2.Dot(direction, outward) >= 0.3f && Drop(replay, locator, p, takeoff, direction) is { } drop)
                            items.Add(drop);
                    }
                var reached = -1;
                if (toward < 0 && GroundInReach(takeoff, facing))
                    foreach (var (jumpKind, rest) in StraightVariants)
                    {
                        foreach (var back in Backs(jumpKind, kind, false))
                            if (Jump(replay, locator, p, takeoff, facing, kind, jumpKind, rest, back) is { } straight)
                            {
                                items.Add(straight);
                                reached = Piece(straight.Item4);
                            }
                        if (reached >= 0)
                            break;
                    }
                foreach (var (direction, piece, distance, rise) in Targets(world, targets, bounds, component, p, takeoff, outward, toward))
                    if (piece != reached)
                    {
                        if (kind == EdgeKind.Ledge && rise <= -MinDrop && Vector2.Dot(direction, outward) >= 0.3f
                            && Drop(replay, locator, p, takeoff, direction, aimed: true) is { } dropped)
                            items.Add(dropped);
                        var (replayed, last) = (0, -1f);
                        foreach (var (jumpKind, rest) in SpeedsFor(distance, rise))
                        {
                            var speed = LaunchSpeed(jumpKind, rest);
                            if (speed != last && replayed == MaxSpeeds)
                                break;
                            var (hit, ran) = (false, false);
                            foreach (var back in Backs(jumpKind, kind, toward >= 0))
                            {
                                trace.Reset();
                                if (Jump(replay, locator, p, takeoff, direction, kind, jumpKind, rest, back, toward >= 0) is { } aimed && Piece(aimed.Item4) != component[0][p])
                                {
                                    items.Add(aimed);
                                    hit |= Piece(aimed.Item4) == piece && Holds(aimed);
                                }
                                ran |= trace.HasFrames;
                            }
                            if (hit)
                                break;
                            if (ran && speed != last)
                                (replayed, last) = (replayed + 1, speed);
                        }
                    }
            }
        }
        profile?.Lap(ref lap, BuildProfile.Stage.Peak);
        PeakSearch(replay, locator, world, sourceEdges, targets, component, pieceSize, items, cancel);
        profile?.Lap(ref lap, BuildProfile.Stage.Overhang);
        OverhangSearch(replay, locator, edges, component, items, takeoffMask, cancel);
        profile?.Lap(ref lap, BuildProfile.Stage.NormalPrune);
        var normal = Prune(world, locator, items, cancel);
        var linked = new HashSet<(int, int)>();
        for (var p = 0; p < tile.PolyCount; p++)
            for (var i = normal.PolyStart[p]; i < normal.PolyStart[p + 1]; i++)
                for (var t = 0; t < tiles.Length; t++)
                    if (tiles[t].Id == normal.LandingTile[i])
                    {
                        linked.Add((component[0][p], component[t][normal.LandingPoly[i]]));
                        break;
                    }
        var normalPairs = new Dictionary<(int, int), GapPair>();
        var attempted = new HashSet<(int, int)>();
        profile?.Lap(ref lap, BuildProfile.Stage.NormalGap);
        (int Calls, int Pairs, int Beyond, int Connected) normalGap;
        validationReplay.StopStalled = true;
        try
        {
            normalGap = GapFillPass(world, locator, sourceEdges, targets, bounds, component, items, linked, normalPairs,
                attempted, MaxReach, false, GapFillBudget, cancel);
        }
        finally { validationReplay.StopStalled = false; }
        foreach (var pair in normalPairs.Values)
        {
            var source = pieceSize[pair.Source];
            pair.SmallPlatforms = smallPieces.ContainsKey(pair.Target)
                && MathF.Max(source.MaxX - source.MinX, source.MaxZ - source.MinZ) <= MaxReach;
        }
        var (normalCalls, normalPairsCount, _, _) = normalGap;
        if (profile is not null) profile.Pairs[(int)BuildProfile.Stage.NormalGap] += normalPairsCount;
        profile?.Lap(ref lap, BuildProfile.Stage.NormalFinalPrune);
        var result = complete || GapFillAdded == 0 ? normal : Prune(world, locator, items, cancel);
        if (profile is not null)
        {
            profile.Kept[(int)BuildProfile.Stage.NormalGap] += GapFillAdded;
            profile.Lap(ref lap, complete ? BuildProfile.Stage.ExtendedSetup : BuildProfile.Stage.Count);
        }
        var state = new GapFillState(items, linked, normalPairs, attempted, normalCalls, GapFillAdded, GapFillBudgetHit,
            sourceEdges.Count > 0 && extendedTargets.Count > 1);
        if (complete)
            result = CompleteExtended(world, locator, sourceEdges, extendedTargets, bounds, extendedReach,
                state, takeoffMask is not null, lap, cancel, normal);
        return (result, state);
    }

    private TileTransfers Prune(NavWorld world, PointLocator locator, List<(int, Vector3, Vector3, long, Vector2, TransferKind, float, float)> candidates,
        CancellationToken cancel)
    {
        var tile = world.Tiles[0];
        var grouped = new (int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly,
            Vector2 Direction, TransferKind Kind, float Cost, float FromRest)[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            grouped[i] = (c.Item1, c.Item2, c.Item3, world.Tiles[PolyRef.Tile(c.Item4)].Id,
                PolyRef.Poly(c.Item4), c.Item5, c.Item6, c.Item7, c.Item8);
        }
        var all = TileTransfers.Group(tile.PolyCount, grouped);
        NavTile[] tiles = [.. world.Tiles];
        tiles[0] = tile.WithTransfers(all);
        var withAll = NavWorld.WithSeams(tiles, [.. world.Seams], world);
        var takeoffPoly = new int[all.Count];
        for (var p = 0; p < tile.PolyCount; p++)
            for (var i = all.PolyStart[p]; i < all.PolyStart[p + 1]; i++)
                takeoffPoly[i] = p;
        var kept = new bool[all.Count];
        transferFilter.Kept = kept;
        Func<int, int, bool> allowed = transferFilter.Allows;
        costOrder.Transfers = all;
        var order = new int[all.Count];
        for (var i = 0; i < order.Length; i++)
            order[i] = i;
        Array.Sort(order, costOrder);
        var search = new PolyanyaSearch(PruneNodeLimit) { UseNarrowWalks = false, Detail = PolyanyaSearch.ResultDetail.Exists };
        var items = new List<(int, Vector3, Vector3, int, int, Vector2, TransferKind, float, float)>();
        foreach (var i in order)
        {
            var start = locator.Locate(all.Takeoff[i], 0.3f) is var located && located != PolyRef.None ? located : PolyRef.Make(0, takeoffPoly[i]);
            var landing = PolyRef.Make(withAll.LandingTile[0][i], all.LandingPoly[i]);
            var walk = search.Find(withAll, all.Takeoff[i], start, all.Landing[i], landing, allowed, all.Cost[i] + MinSaving, cancel);
            if (BuildProfile.Current is { } pruneProfile)
            {
                pruneProfile.SourcePoly = takeoffPoly[i];
                pruneProfile.Searches[(int)pruneProfile.Phase]++;
                pruneProfile.Nodes[(int)pruneProfile.Phase] += walk.Stats.Popped;
                pruneProfile.SearchMs[(int)pruneProfile.Phase] += walk.Stats.Milliseconds;
            }
            if (walk.Stats.NodeLimitHit) Interlocked.Increment(ref pruneNodeLimitHits);
            if (walk.Found || !Holds((takeoffPoly[i], all.Takeoff[i], all.Landing[i], landing, all.Direction[i], all.Kind[i], all.Cost[i], all.Rest[i])))
                continue;
            kept[i] = true;
            items.Add((takeoffPoly[i], all.Takeoff[i], all.Landing[i], all.LandingTile[i], all.LandingPoly[i], all.Direction[i], all.Kind[i],
                all.Cost[i], all.Rest[i]));
        }
        var result = TileTransfers.Group(tile.PolyCount, items);
        if (BuildProfile.Current is { } pruneProfile2) pruneProfile2.Kept[(int)pruneProfile2.Phase] += result.Count;
        transferFilter.Kept = [];
        costOrder.Transfers = null!;
        return result;
    }

    private List<(Vector2 Direction, int Piece, float Distance, float Rise)> Targets(NavWorld world, List<long> polygons, Bounds[][] bounds,
        int[][] component, int poly, Vector3 at, Vector2 outward, int only = -1)
    {
        targetCandidates.Clear();
        selectedTargets.Clear();
        targetPieces.Clear();
        targetBands.Clear();
        var here = new Vector2(at.X, at.Z);
        foreach (var target in polygons)
        {
            var (t, q) = (PolyRef.Tile(target), PolyRef.Poly(target));
            var box = bounds[t][q];
            if ((only >= 0 && component[t][q] != only) || component[t][q] == component[0][poly] || box.MaxY < at.Y - JumpDownLimit || box.MinY > at.Y + JumpUpLimit + HeightSlack
                || here.X < box.MinX - MaxReach || here.X > box.MaxX + MaxReach || here.Y < box.MinZ - MaxReach || here.Y > box.MaxZ + MaxReach)
                continue;
            var (point, height, inside) = Nearest(world.Tiles[t], q, here);
            if (inside && box.MinY <= at.Y + bodyParams.StepHeight)
                continue;
            var aim = point + (box.Centre - point) * MathF.Min(1, AimInset / MathF.Max(Vector2.Distance(box.Centre, point), 1e-3f));
            var distance = Vector2.Distance(here, aim);
            var rise = MathF.Min(height - at.Y, JumpUpLimit);
            if ((distance < 0.3f && rise <= bodyParams.StepHeight) || distance < 0.05f || Vector2.Distance(here, point) > Reach(rise))
                continue;
            var direction = (aim - here) / distance;
            if (Vector2.Dot(direction, outward) < 0.2f)
                continue;
            targetCandidates.Add((distance, (int)MathF.Floor(MathF.Atan2(direction.Y, direction.X) / BandWidth), direction, component[t][q], rise,
                targetCandidates.Count));
        }
        targetCandidates.Sort(static (a, b) =>
        {
            var order = a.Distance.CompareTo(b.Distance);
            return order != 0 ? order : a.Index.CompareTo(b.Index);
        });
        foreach (var c in targetCandidates)
            if (targetPieces.Add(c.Piece) && targetBands.Add((c.Band, c.Rise > 0)))
            {
                selectedTargets.Add((c.Direction, c.Piece, c.Distance, c.Rise));
                if (selectedTargets.Count == MaxTargets)
                    break;
            }
        return selectedTargets;
    }

    private ReadOnlySpan<(TransferKind Kind, float FromRest)> SpeedsFor(float distance, float rise)
    {
        var air = physics.FallTime(physics.JumpSpeed, rise);
        if (air < 0)
            return [];
        var needed = distance / (air + WindUpReach / physics.RunSpeed);
        Span<float> keys = stackalloc float[JumpVariants.Length];
        for (var i = 0; i < JumpVariants.Length; i++)
        {
            var variant = JumpVariants[i];
            var key = MathF.Abs(LaunchSpeed(variant.Kind, variant.FromRest) - needed);
            var j = i;
            while (j > 0 && key.CompareTo(keys[j - 1]) < 0)
            {
                speedVariants[j] = speedVariants[j - 1];
                keys[j] = keys[j - 1];
                j--;
            }
            speedVariants[j] = variant;
            keys[j] = key;
        }
        return speedVariants;
    }

}
