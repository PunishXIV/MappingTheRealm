using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Ground.Search;

public readonly record struct SearchStats(int Pushed, int Popped, int Pruned, double Milliseconds, bool NodeLimitHit = false, bool DedupeActivated = false,
    int LandingRootsClaimed = 0, int LandingRootsRejected = 0, int LandingRootsDominated = 0,
    int StartIntervals = 0, int VertexIntervals = 0, int LandingIntervals = 0, int TransferNodes = 0, int MaxNodeArraySize = 0);

public readonly record struct PathTransfer(int Takeoff, TransferKind Kind, Vector2 Direction, int Tile, int Index);

public readonly record struct GroundPath(bool Found, double Length, Vector3[] Points, SearchStats Stats, PathTransfer[]? Transfers = null,
    double Cost = 0)
{
    public static GroundPath NotFound(SearchStats stats) => new(false, 0, [], stats);
}

public sealed partial class PolyanyaSearch
{
    private const double Eps = 1e-6;
    public const int PruneIntervalDedupeThreshold = 2048;
    public const int RouteIntervalDedupeThreshold = 250_000;
    private const long StartKey = long.MinValue;
    private const long SeamCornerFlag = 1L << 62;
    private const long TransferFlag = 1L << 61;

    private struct Node
    {
        public double G;
        public double RootX, RootZ, RootY;
        public long RootKey;
        public double LX, LZ, RX, RZ;
        public long Next;
        public int EntryEdge, Parent, Transfer;
        public bool Final, IsTransfer, HasTurn;

        public void SetTurn(double x, double z, double y)
        {
            Debug.Assert(Final || IsTransfer);
            (LX, LZ, RX) = (x, z, y);
            HasTurn = true;
        }

        public readonly Vector3 TurnPoint()
        {
            Debug.Assert(HasTurn && (Final || IsTransfer));
            return new((float)LX, (float)RX, (float)LZ);
        }
    }

    private Node[] nodes = new Node[1024];
    internal int NodeCapacity => nodes.Length;
    private int nodeCount;
    private readonly record struct Entry(double F, int Index);
    private Entry[] heap = new Entry[256];
    private int heapCount;
    private readonly Dictionary<long, double> bestRootG = [];
    private double[]?[] vertexG = [];
    private int[]?[] vertexStamp = [];
    private int generation;
    private NavWorld? sizedFor;
    private readonly HashSet<(long root, long poly)> fullyVisible = [];
    private readonly Dictionary<(long Root, long Poly, int Edge, double LX, double LZ, double RX, double RZ), double> bestIntervalG = [];
    private bool dedupeActive;
    private int pushed, popped, pruned;
    private readonly int maxNodes;
    private readonly int intervalDedupeThreshold;
    private bool nodeLimitHit;
    private readonly bool landingDominance;
    private readonly double heuristicWeight;
    private readonly Dictionary<long, int> rootHeads = [];
    private readonly Dictionary<long, int> firstEntry = [];
    private (double X, double Z, double G, int Next)[] roots = new (double, double, double, int)[128];
    private int rootCount;
    private int landingClaimed, landingRejected, landingDominated, startIntervals, vertexIntervals, landingIntervals, transferNodes;

    internal enum ResultDetail { Route, Length, Exists }
    internal ResultDetail Detail { get; init; }
    private List<Vector3>? lengthPoints;

    internal bool UseNarrowWalks { get; init; } = true;

    public PolyanyaSearch(int maxNodes = int.MaxValue, bool landingDominance = false, double heuristicWeight = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxNodes);
        if (heuristicWeight is not (1 or 1.1 or 1.25 or 1.5))
            throw new ArgumentOutOfRangeException(nameof(heuristicWeight));
        this.maxNodes = maxNodes;
        this.landingDominance = landingDominance;
        this.heuristicWeight = heuristicWeight;
        intervalDedupeThreshold = maxNodes == int.MaxValue ? RouteIntervalDedupeThreshold : PruneIntervalDedupeThreshold;
    }

    private NavWorld world = null!;
    private NavTile[] tiles = [];
    private SeamPieces[] seams = [];
    private bool[][] corners = [];
    private int[][] reverse = [];
    private int[][] exits = [];
    private int[][] landingTiles = [];
    private double goalX, goalZ;
    private long goalPoly;
    private Dictionary<long, int>? goalSet;
    private readonly Dictionary<long, int> goalIndex = [];
    private Vector3[] goalPoints = [];
    private double goalRadius;
    private Func<int, int, bool>? allowed;
    private double[] targetX = new double[1], targetZ = new double[1], targetOffset = new double[1];
    private int targetCount;
    private double[] rideCost = [];
    private bool[] rideDone = [];

    public GroundPath Find(NavWorld world, Vector3 start, long startPoly, Vector3 goal, long goalPoly, CancellationToken cancel = default) =>
        Find(world, start, startPoly, goal, goalPoly, null, cancel: cancel);

    public GroundPath FindAny(NavWorld world, Vector3 start, long startPoly, IReadOnlyList<(long Poly, Vector3 Point)> goals,
        Vector3 center, float radius, Func<int, int, bool>? transferAllowed, CancellationToken cancel = default)
    {
        goalIndex.Clear();
        if (goalPoints.Length < goals.Count)
            goalPoints = new Vector3[goals.Count];
        for (var i = 0; i < goals.Count; i++)
        {
            goalIndex.TryAdd(goals[i].Poly, i);
            goalPoints[i] = goals[i].Point;
        }
        (goalSet, goalRadius) = (goalIndex, radius);
        try
        {
            return Find(world, start, startPoly, center, PolyRef.None, transferAllowed, cancel: cancel);
        }
        finally
        {
            (goalSet, goalRadius) = (null, 0);
        }
    }

    private bool IsGoal(long poly, out int goal)
    {
        goal = 0;
        return goalSet == null ? poly == goalPoly : goalSet.TryGetValue(poly, out goal);
    }

    private (double X, double Z) GoalAt(int goal) => goalSet == null ? (goalX, goalZ) : (goalPoints[goal].X, goalPoints[goal].Z);

    public GroundPath Find(NavWorld world, Vector3 start, long startPoly, Vector3 goal, long goalPoly, Func<int, int, bool>? transferAllowed,
        double maxCost = double.PositiveInfinity, CancellationToken cancel = default)
    {
        nodeLimitHit = false;
        allowed = transferAllowed;
        var timer = Stopwatch.GetTimestamp();
        this.world = world;
        (tiles, seams, corners, reverse, exits, landingTiles) =
            (world.TileArray, world.SeamArray, world.CornerArray, world.ReverseArray, world.ExitCount, world.LandingArray);
        this.goalPoly = goalPoly;
        (goalX, goalZ) = (goal.X, goal.Z);
        SetTargets();
        nodeCount = heapCount = pushed = popped = pruned = 0;
        landingClaimed = landingRejected = landingDominated = startIntervals = vertexIntervals = landingIntervals = transferNodes = 0;
        if (landingDominance) { rootHeads.Clear(); firstEntry.Clear(); rootCount = 0; }
        dedupeActive = false;
        bestRootG.Clear();
        if (!ReferenceEquals(sizedFor, world))
        {
            vertexG = new double[tiles.Length][];
            vertexStamp = new int[tiles.Length][];
            sizedFor = world;
            generation = 0;
        }
        generation++;
        fullyVisible.Clear();

        if (goalSet == null && startPoly == goalPoly)
        {
            var straight = Dist(start.X, start.Z, goal.X, goal.Z);
            return straight <= maxCost ? new(true, straight, Detail == ResultDetail.Route ? [start, goal] : [], Stats(timer), Cost: straight) : GroundPath.NotFound(Stats(timer));
        }

        bestRootG[StartKey] = 0;
        if (landingDominance) AddRoot(startPoly, start.X, start.Z, 0);
        if (goalSet != null && goalSet.TryGetValue(startPoly, out var startGoal))
        {
            var (gx, gz) = GoalAt(startGoal);
            var final = new Node
            {
                RootX = start.X, RootZ = start.Z, RootY = start.Y, RootKey = StartKey, Next = startPoly, Parent = -1,
                Final = true, Transfer = startGoal,
            };
            Push(ref final, Dist(start.X, start.Z, gx, gz));
        }
        PushInitial(start, startPoly, StartKey, 0, -1);
        PushTransfersFrom(start, startPoly, StartKey, 0, -1);
        if (nodeLimitHit) return GroundPath.NotFound(Stats(timer));

        while (heapCount > 0)
        {
            if ((popped & 1023) == 0)
                cancel.ThrowIfCancellationRequested();
            var (score, index) = PopMin();
            popped++;
            ref var node = ref nodes[index];
            if (score > maxCost)
                break;
            if (node.Final)
                return Detail == ResultDetail.Exists
                    ? new(true, 0, [], Stats(timer), Cost: score)
                    : Reconstruct(index, start, goalSet == null ? goal : goalPoints[node.Transfer], score, timer);
            if (node.IsTransfer)
            {
                Land(index);
                if (nodeLimitHit) return GroundPath.NotFound(Stats(timer));
                continue;
            }
            if (node.G > BestG(node.RootKey) + Eps)
            {
                pruned++;
                continue;
            }
            Expand(index);
            if (nodeLimitHit) return GroundPath.NotFound(Stats(timer));
        }
        return GroundPath.NotFound(Stats(timer));
    }

    private SearchStats Stats(long timer) => new(pushed, popped, pruned, Stopwatch.GetElapsedTime(timer).TotalMilliseconds, nodeLimitHit, dedupeActive,
        landingClaimed, landingRejected, landingDominated, startIntervals, vertexIntervals, landingIntervals, transferNodes, nodes.Length);


    private void PushInitial(Vector3 start, long startPoly, long rootKey, double g, int parent)
    {
        var tile = tiles[PolyRef.Tile(startPoly)];
        var poly = PolyRef.Poly(startPoly);
        var n = tile.EdgeCount(poly);
        for (var e = 0; e < n; e++)
        {
            var (ax, az) = Vertex(tile, poly, e);
            var (bx, bz) = Vertex(tile, poly, e + 1);
            foreach (var opening in Openings(PolyRef.Tile(startPoly), poly, e))
            {
                var (rx, rz) = Lerp(ax, az, bx, bz, opening.T0);
                var (lx, lz) = Lerp(ax, az, bx, bz, opening.T1);
                if (Dist(lx, lz, rx, rz) <= Eps)
                    continue;
                var node = new Node
                {
                    RootX = start.X, RootZ = start.Z, RootY = start.Y, RootKey = rootKey,
                    LX = lx, LZ = lz, RX = rx, RZ = rz,
                    Next = opening.Neighbour, EntryEdge = opening.NeighbourEdge,
                    G = g, Parent = parent,
                };
                Push(ref node, node.G + heuristicWeight * Estimate(node));
            }
        }
    }


    private void Push(ref Node node, double score)
    {
        if (nodeCount >= intervalDedupeThreshold)
        {
            if (!dedupeActive)
            {
                bestIntervalG.Clear();
                for (var priorIndex = 0; priorIndex < nodeCount; priorIndex++)
                {
                    ref var prior = ref nodes[priorIndex];
                    if (prior.Final || prior.IsTransfer) continue;
                    var priorKey = (prior.RootKey, prior.Next, prior.EntryEdge, prior.LX, prior.LZ, prior.RX, prior.RZ);
                    ref var best = ref CollectionsMarshal.GetValueRefOrAddDefault(bestIntervalG, priorKey, out var seen);
                    if (!seen || prior.G < best)
                        best = prior.G;
                }
                dedupeActive = true;
            }
            if (!node.Final && !node.IsTransfer)
            {
                var key = (node.RootKey, node.Next, node.EntryEdge, node.LX, node.LZ, node.RX, node.RZ);
                ref var best = ref CollectionsMarshal.GetValueRefOrAddDefault(bestIntervalG, key, out var seen);
                if (seen && node.G >= best - Eps)
                {
                    pruned++;
                    return;
                }
                best = node.G;
            }
        }
        if (nodeCount >= maxNodes) { nodeLimitHit = true; return; }
        if (nodeCount == nodes.Length)
            Array.Resize(ref nodes, nodes.Length * 2);
        var index = nodeCount++;
        nodes[index] = node;
        Enqueue(new(score, index));
        pushed++;
        if (node.IsTransfer) transferNodes++;
        else if (!node.Final)
        {
            if (node.RootKey == StartKey) startIntervals++;
            else if ((node.RootKey & TransferFlag) != 0) landingIntervals++;
            else vertexIntervals++;
        }
    }

    private void Enqueue(Entry item)
    {
        if (heapCount == heap.Length)
            Array.Resize(ref heap, heap.Length * 2);
        var queue = heap;
        int slot = heapCount++;
        while (slot > 0)
        {
            int parent = (slot - 1) >> 1;
            var candidate = queue[parent];
            if (!Less(item, candidate))
                break;
            queue[slot] = candidate;
            slot = parent;
        }
        queue[slot] = item;
    }

    private Entry PopMin()
    {
        var queue = heap;
        var top = queue[0];
        int count = --heapCount;
        var last = queue[count];
        int slot = 0;
        while (slot < count / 2)
        {
            int child = 2 * slot + 1;
            if (child + 1 < count && Less(queue[child + 1], queue[child]))
                child++;
            var candidate = queue[child];
            if (!Less(candidate, last))
                break;
            queue[slot] = candidate;
            slot = child;
        }
        queue[slot] = last;
        return top;
    }

    private bool Less(Entry a, Entry b) =>
        a.F < b.F || (a.F == b.F && nodes[a.Index].G > nodes[b.Index].G);


    private static (double x, double z) Vertex(NavTile tile, int poly, int local)
    {
        var start = tile.PolyStart[poly];
        var n = tile.PolyStart[poly + 1] - start;
        if (local >= n)
            local -= n;
        if (local >= n)
            local -= n;
        var v = tile.PolyVerts[start + local];
        return (tile.X[v], tile.Z[v]);
    }

    private static double Orient(double ax, double az, double bx, double bz, double cx, double cz)
        => (bx - ax) * (cz - az) - (bz - az) * (cx - ax);

    private static double Dist(double ax, double az, double bx, double bz)
    {
        var (dx, dz) = (bx - ax, bz - az);
        return Math.Sqrt(dx * dx + dz * dz);
    }

    private static (double x, double z) Lerp(double ax, double az, double bx, double bz, double t)
        => (ax + (bx - ax) * t, az + (bz - az) * t);

    private static double Param(double ax, double az, double bx, double bz, double px, double pz)
    {
        var (dx, dz) = (bx - ax, bz - az);
        var len2 = dx * dx + dz * dz;
        return len2 <= 0 ? 0 : Math.Clamp(((px - ax) * dx + (pz - az) * dz) / len2, 0, 1);
    }

    private static int Mod(int a, int n) => ((a % n) + n) % n;
}
