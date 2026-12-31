using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace MappingTheRealm.Navigation.NavVolume;

public partial class VoxelPathfind
{
    private readonly record struct VolumeLink(Vector3 Start, Vector3 End, ulong StartVoxel, ulong EndVoxel);

    private readonly Action<TraceLevel, string> report;
    private readonly VoxelMap _volume;
    private readonly FlightFrontier _frontier = new();
    private FlightVisibility? _visibility;
    private ulong _goalVoxel;
    private Vector3 _goalPos;
    private bool _useRaycast;
    private bool _alternative;
    internal int MaxSteps { get; init; } = 1000000;
    internal bool StepLimitHit { get; private set; }
    private const float ImprovementThreshold = 0.00001f;
    private FlightAvoidance _avoid;
    private AvoidanceArea[] _hardAreas = [];

    private bool Avoided(Vector3 a, Vector3 b)
    {
        if (_avoid.Blocks(a, b)) return true;
        foreach (var area in _hardAreas)
            if (area.Intersects(new(a.X, a.Z), new(b.X, b.Z))) return true;
        return false;
    }
    private readonly Dictionary<ulong, List<VolumeLink>>? _linksByLeaf, _linksByRegion;
    private readonly FlightExits _exits;
    private const float PortalCost = 10;
    private readonly OneWaySheet[] _sheets;
    private readonly FlightBoundsBatch[] _sheetBounds;
    private readonly FlightGraph _graph;
    private readonly FlightRouteBuilder _routes;
    private ulong _goalLeaf;
    private Dictionary<ulong, List<(ulong Leaf, Vector3 Position)>>? _regionGoals;
    private float _minimumY = float.NegativeInfinity;
    private bool _allowVolumeLinks = true;
    private const float NearGeometryPenalty = 4.0f;

    public VoxelMap Volume => _volume;
    public Span<Node> NodeSpan => _frontier.Nodes;

    internal VoxelPathfind(VoxelMap volume, IReadOnlyList<(Vector3 Start, Vector3 End)>? links, IReadOnlyList<ExitBox>? exits,
        IReadOnlyList<OneWaySheet>? sheets, Random random, Action<TraceLevel, string> report)
    {
        this.report = report;
        _rng = random;
        _volume = volume;
        _graph = new(volume);
        _routes = new(volume, SegmentClear);
        _sheets = sheets?.ToArray() ?? [];
        const int width = FlightBoundsBatch.Width;
        _sheetBounds = new FlightBoundsBatch[(_sheets.Length + width - 1) / width];
        for (int i = 0; i < _sheets.Length; ++i)
        {
            ref readonly var bounds = ref _sheets[i].Bounds;
            _sheetBounds[i / width].Set(i % width, bounds.Min, bounds.Max);
        }

        _exits = new(volume, exits, report);

        if (links is not { Count: > 0 })
            return;

        static void Attach(Dictionary<ulong, List<VolumeLink>> index, ulong cell, VolumeLink link)
        {
            if (!index.TryGetValue(cell, out var group))
                index.Add(cell, group = []);
            group.Add(link);
        }

        foreach (var link in links)
        {
            var startVoxel = VoxelSearch.FindNearestEmptyVoxel(volume, link.Start, new(5));
            var endVoxel = VoxelSearch.FindNearestEmptyVoxel(volume, link.End, new(5));
            if (startVoxel == VoxelMap.InvalidVoxel || endVoxel == VoxelMap.InvalidVoxel)
            {
                report(TraceLevel.Error, $"Unable to attach volume link {link.Start} -> {link.End} to empty voxels");
                continue;
            }
            if (startVoxel == endVoxel)
            {
                report(TraceLevel.Error, $"Volume link {link.Start} -> {link.End} resolves to the same voxel {startVoxel:X}");
                continue;
            }

            var edge = new VolumeLink(link.Start, link.End, startVoxel, endVoxel);
            Attach(_linksByLeaf ??= [], startVoxel, edge);
            Attach(_linksByRegion ??= [], _graph.Representative(startVoxel), edge);
        }
    }

    public List<PathPoint> FindPath(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool useRaycast, bool returnIntermediatePoints, CancellationToken cancel, Vector3? avoidCenter = null, float avoidRadius = 0,
        AvoidanceArea[]? hardAreas = null)
    {
        _hardAreas = hardAreas ?? [];
        var path = FindRoute(fromVoxel, toVoxel, fromPos, toPos, useRaycast, returnIntermediatePoints, cancel, avoidCenter, avoidRadius);
        if (!returnIntermediatePoints)
        {
            _goalPos = toPos;
            var radius = NavigationPreferences.Current.Movement.CornerRadius;
            _routes.RoundTurns(path, radius, token: cancel);
            if (useRaycast && avoidCenter == null && path.Count > 2 && !path.Exists(p => p.area != WaypointKind.None))
            {
                float distance = Length(path);
                float direct = Vector3.Distance(fromPos, toPos);
                if (distance - direct > MathF.Max(3, direct * .025f))
                {
                    List<PathPoint> other;
                    _alternative = true;
                    try { other = Search(fromVoxel, toVoxel, fromPos, toPos, false, cancel); }
                    finally { _alternative = false; _goalPos = toPos; }
                    if (other.Count > 0 && !other.Exists(p => p.area != WaypointKind.None))
                    {
                        _routes.RoundTurns(other, radius, token: cancel);
                        if (Length(other) + .5f < distance && HasClearFlightLegs(other, toVoxel, toPos, cancel, out _))
                            path = other;
                    }
                }
            }

            if (useRaycast && avoidCenter == null && _routes.StraightenFlight(path, lateral: true))
                _routes.RoundTurns(path, radius, token: cancel);

            float Length(List<PathPoint> points)
            {
                float length = Vector3.Distance(fromPos, points[0].p) + Vector3.Distance(points[^1].p, toPos);
                for (int i = 1; i < points.Count; ++i)
                    length += Vector3.Distance(points[i - 1].p, points[i].p);
                return length;
            }
        }
        return path;
    }

    internal void EaseDescent(List<PathPoint> path, Vector3 approach, Vector3 floor) =>
        _routes.EaseDescent(path, approach, floor, NavigationPreferences.Current.Movement.CornerRadius);

    private List<PathPoint> FindRoute(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool useRaycast, bool returnIntermediatePoints, CancellationToken cancel, Vector3? avoidCenter, float avoidRadius)
    {
        _regionGoals = null;
        _minimumY = float.NegativeInfinity;
        _allowVolumeLinks = true;
        _useRaycast = useRaycast;
        _goalPos = toPos;
        _avoid = avoidCenter is { } center && avoidRadius > 0 ? new(fromPos, center, avoidRadius) : default;

        if (Avoided(toPos, toPos))
        {
            cancel.ThrowIfCancellationRequested();
            _frontier.Reset();
            return [];
        }

        if (useRaycast && !returnIntermediatePoints && !_avoid.Active && fromVoxel != toVoxel &&
            _linksByLeaf == null && !_exits.HasPortals &&
            _volume.FindLeafVoxel(fromPos) == (fromVoxel, true) && _volume.FindLeafVoxel(toPos) == (toVoxel, true) &&
            _graph.Representative(fromVoxel) != _graph.Representative(toVoxel))
        {
            cancel.ThrowIfCancellationRequested();
            var start = new PathPoint(fromVoxel, fromPos);
            var end = new PathPoint(toVoxel, toPos);
            if (SegmentClear(start, end))
            {
                _frontier.Reset();
                return [start, end];
            }
        }

        if (Avoided(fromPos, toPos) &&
            TryFindPathAroundAvoid(fromVoxel, toVoxel, fromPos, toPos, returnIntermediatePoints, cancel) is { Count: > 0 } around)
            return around;

        return Search(fromVoxel, toVoxel, fromPos, toPos, returnIntermediatePoints, cancel);
    }

    internal int PreferredFlightGoal(Vector3 start, Vector3[] targets, bool raycast, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        bool Inside(Vector3 p) => Vector3.GreaterThanOrEqualAll(p, _volume.RootTile.BoundsMin) &&
            Vector3.LessThanAll(p, _volume.RootTile.BoundsMax);
        if (!Inside(start)) return 0;
        var origin = _volume.FindLeafVoxel(start);
        if (!origin.empty || targets.Length < 2) return 0;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(20);
        try
        {
            var goals = new List<(ulong, Vector3)>(targets.Length);
            for (int i = 0; i < targets.Length; i++)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (!Inside(targets[i])) continue;
                var leaf = _volume.FindLeafVoxel(targets[i]);
                if (!leaf.empty) continue;
                if (VoxelSearch.LineOfSight(_volume, origin.voxel, leaf.voxel, start, targets[i])) return i;
                goals.Add((leaf.voxel, targets[i]));
            }
            if (goals.Count < 2) return 0;
            var path = FindPathToAny(origin.voxel, start, goals, float.NegativeInfinity, raycast, budget.Token);
            return path.Count == 0 ? 0 : Math.Max(0, Array.IndexOf(targets, path[^1].p));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return 0;
        }
    }

    public List<PathPoint> FindPathToAny(ulong fromVoxel, Vector3 fromPos,
        IReadOnlyList<(ulong Voxel, Vector3 Position)> goals, float minimumY, bool useRaycast, CancellationToken cancel)
    {
        if (goals.Count == 0)
            return [];
        _hardAreas = [];
        _regionGoals = new();
        _minimumY = minimumY;
        _allowVolumeLinks = false;
        _avoid = default;
        _useRaycast = useRaycast;
        try
        {
            foreach (var goal in goals)
            {
                var node = _graph.Representative(goal.Voxel);
                if (!_regionGoals.TryGetValue(node, out var points))
                    _regionGoals[node] = points = [];
                points.Add((goal.Voxel, goal.Position));
            }
            var startNode = _graph.Representative(fromVoxel);
            if (_regionGoals.TryGetValue(startNode, out var nearby))
            {
                foreach (var point in nearby)
                    if (VoxelSearch.LineOfSight(_volume, fromVoxel, point.Leaf, fromPos, point.Position))
                        return [new(fromVoxel, fromPos), new(point.Leaf, point.Position)];
                _regionGoals.Remove(startNode);
            }
            if (_regionGoals.Count == 0)
                return [];
            var first = _regionGoals.Values.First()[0];
            var path = Search(fromVoxel, first.Leaf, fromPos, first.Position, false, cancel);
            _routes.RoundTurns(path, NavigationPreferences.Current.Movement.CornerRadius, minimumY, cancel);
            return path;
        }
        finally
        {
            _regionGoals = null;
            _minimumY = float.NegativeInfinity;
            _allowVolumeLinks = true;
        }
    }

    private List<PathPoint>? TryFindPathAroundAvoid(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool returnIntermediatePoints, CancellationToken cancel)
    {
        var corners = new List<Vector3> { fromPos, toPos };
        for (int pass = 0; pass <= _hardAreas.Length; pass++)
        {
            int i = 1;
            while (i < corners.Count && !Avoided(corners[i - 1], corners[i])) i++;
            if (i == corners.Count) break;
            var a = corners[i - 1];
            var b = corners[i];
            var disc = _avoid;
            if (!disc.Blocks(a, b))
            {
                var area = _hardAreas.First(r => r.Intersects(new(a.X, a.Z), new(b.X, b.Z)));
                var c = area.Center;
                disc = new(fromPos, new(c.X, a.Y, c.Y), area.Bound + .5f);
            }
            if (disc.Detour(a, b) is not { Length: > 2 } points) return null;
            corners.InsertRange(i, points[1..^1]);
        }

        var merged = new List<PathPoint> { new(fromVoxel, fromPos) };
        var curPos = fromPos;
        var curVoxel = fromVoxel;
        for (var i = 1; i < corners.Count; ++i)
        {
            cancel.ThrowIfCancellationRequested();
            var nextPos = corners[i];
            if (Avoided(nextPos, nextPos)) return null;
            var nextVoxel = i == corners.Count - 1 ? toVoxel : VoxelSearch.FindNearestEmptyVoxel(_volume, nextPos, new(5));
            if (nextVoxel == VoxelMap.InvalidVoxel)
                return null;

            if (HasClearApproach(curVoxel, nextVoxel, curPos, nextPos))
            {
                merged.Add(new(nextVoxel, nextPos));
            }
            else
            {
                var leg = Search(curVoxel, nextVoxel, curPos, nextPos, returnIntermediatePoints, cancel);
                if (leg.Count == 0 || PathViolatesAvoid(leg))
                    return null;
                for (int j = 1; j < leg.Count; j++)
                    merged.Add(leg[j]);
                if (leg.Count == 1 || (leg[^1].p - nextPos).LengthSquared() > 0.01f)
                    merged.Add(new(nextVoxel, nextPos));
            }

            curPos = nextPos;
            curVoxel = nextVoxel;
        }

        if (merged.Count == 0 || (merged[^1].p - toPos).LengthSquared() > 0.01f)
            merged.Add(new(toVoxel, toPos));
        return PathViolatesAvoid(merged) ? null : merged;
    }

    private bool PathViolatesAvoid(List<PathPoint> path)
    {
        for (var i = 1; i < path.Count; ++i)
        {
            if (Avoided(path[i - 1].p, path[i].p))
                return true;
        }
        return false;
    }

    private List<PathPoint> Search(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos, bool returnIntermediatePoints, CancellationToken cancel)
    {
        long started = Stopwatch.GetTimestamp();
        Start(fromVoxel, toVoxel, fromPos, toPos);
        bool limited = Execute(cancel, _alternative ? 4096 : MaxSteps, checkPocket: _regionGoals == null);
        if (!_alternative) StepLimitHit = limited;
        if (NodeSpan.Length == 0 || NodeSpan[_frontier.Best].HScore > 0)
            return [];
        var numNodes = NodeSpan.Length;
        var searchTime = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        var path = _routes.Trace(NodeSpan, _frontier.Best, returnIntermediatePoints);
        if (returnIntermediatePoints)
            return path;
        _regionGoals = null;
        if (path.Count == 1 && fromVoxel != toVoxel && !VoxelSearch.LineOfSight(_volume, fromVoxel, toVoxel, fromPos, toPos))
            path.Add(new(toVoxel, toPos));
        path = RefineSegments(path, cancel);
        var refineTime = Stopwatch.GetElapsedTime(started).TotalMilliseconds - searchTime;
        _routes.Smooth(path, cancel);
        report(TraceLevel.Verbose, $"[pathfind] volume search: {numNodes} nodes in {searchTime:f0}ms, refine {refineTime:f0}ms, smooth {Stopwatch.GetElapsedTime(started).TotalMilliseconds - searchTime - refineTime:f0}ms, {path.Count} points");
        return path;
    }

    public bool HasClearFlightLegs(IReadOnlyList<PathPoint> path, ulong goalVoxel, Vector3 goal, CancellationToken cancel, out string failure)
    {
        if (path.Count == 0)
        {
            failure = "volume search returned no path";
            return false;
        }
        if (_graph.Representative(path[^1].voxel) != _graph.Representative(goalVoxel))
        {
            failure = $"path ends at voxel {path[^1].voxel:X}, not goal voxel {goalVoxel:X}";
            return false;
        }
        var goalLeaf = _volume.FindLeafVoxel(goal);
        if (!goalLeaf.empty)
        {
            failure = $"exact destination {goal} is inside occupied voxel {goalLeaf.voxel:X}; nearest empty goal voxel is {goalVoxel:X}";
            return false;
        }
        PathPoint flightPoint(PathPoint point) => point.area == WaypointKind.None ||
            point.area == WaypointKind.ClientPath && PortalHolding(point.p) >= 0
            ? point : point with { p = VoxelSearch.FindClosestVoxelPoint(_volume, point.voxel, point.p) };
        for (var i = 1; i < path.Count; ++i)
        {
            cancel.ThrowIfCancellationRequested();
            if (path[i - 1].area == WaypointKind.ClientPath && path[i].area == WaypointKind.ClientPathEnd)
                continue;
            if (!SegmentClear(flightPoint(path[i - 1]), flightPoint(path[i])))
            {
                failure = $"blocked flight leg {i}/{path.Count - 1}: {path[i - 1].p} -> {path[i].p}";
                return false;
            }
        }
        cancel.ThrowIfCancellationRequested();
        if (!SegmentClear(flightPoint(path[^1]), new(goalVoxel, goal)))
        {
            failure = $"blocked final flight leg: {path[^1].p} -> {goal}";
            return false;
        }
        failure = "";
        return true;
    }

    internal bool ClearSteering(Vector3 from, Vector3 to)
    {
        var a = _volume.FindLeafVoxel(from);
        var b = _volume.FindLeafVoxel(to);
        return a.empty && b.empty && !SheetBlocks(from, to) &&
            _exits.FirstHit(from, to, from, false, out _, out _) < 0 &&
            VoxelSearch.LineOfSight(_volume, a.voxel, b.voxel, from, to);
    }

    private bool SegmentClear(PathPoint a, PathPoint b)
    {
        if (Avoided(a.p, b.p) || SheetBlocks(a.p, b.p))
            return false;
        var intoPortal = b.area == WaypointKind.ClientPath;
        if (ExitHit(a.p, b.p, intoPortal, out _, out _) >= 0)
            return false;
        if (intoPortal && PortalHolding(b.p) is var portal && portal >= 0)
        {
            _exits[portal].Box.ClosestPoint(a.p, out var distance);
            if (distance <= FlightExits.Reach + 0.5f)
                return true;
        }
        return VoxelSearch.LineOfSight(_volume, a.voxel, b.voxel, a.p, b.p);
    }

    private bool SheetBlocks(Vector3 a, Vector3 b)
    {
        if (_sheets.Length == 0) return false;
        foreach (int i in new FlightBoundsBatch.Matches(_sheetBounds, Vector3.Min(a, b), Vector3.Max(a, b)))
            if (_sheets[i].Blocks(a, b)) return true;
        return false;
    }

    private int PortalHolding(Vector3 p) => _exits.Holding(p);

    private void VisitPortals(int nodeIndex)
    {
        var position = NodeSpan[nodeIndex].Position;
        foreach (int i in _exits.Nearby(position))
        {
            ref readonly var box = ref _exits[i].Box;
            var nearest = box.ClosestPoint(position, out var distance);
            if (distance <= 0 || distance > FlightExits.Reach || box.Contains(_goalPos))
                continue;
            var inward = box.Center - nearest;
            var entry = inward.LengthSquared() > 0.25f ? nearest + Vector3.Normalize(inward) * 0.5f : box.Center;
            if (!box.Contains(entry) || SheetBlocks(position, entry))
                continue;
            VisitVolumeLink(nodeIndex, new(entry, box.Pop!.Value, VoxelMap.InvalidVoxel, _exits[i].PortalVoxel), PortalCost);
        }
    }

    private int ExitHit(Vector3 a, Vector3 b, bool endInside, out float t0, out float t1)
    {
        if (_allowVolumeLinks)
            return _exits.FirstHit(a, b, _goalPos, endInside, out t0, out t1);
        (t0, t1) = (float.MaxValue, 0f);
        return -1;
    }

    private List<PathPoint> RefineSegments(List<PathPoint> path, CancellationToken cancel)
    {
        if (path.Count < 2)
            return path;
        var res = new List<PathPoint>(path.Count) { path[0] };
        var goal = _goalPos;
        _graph.GroupBricks = false;
        try
        {
            for (int i = 1; i < path.Count; ++i)
            {
                var (a, b) = (path[i - 1], path[i]);
                if (_routes.NeedsRepair(a, b))
                {
                    Start(a.voxel, b.voxel, a.p, b.p);
                    Execute(cancel, _alternative ? 1024 : 100000);
                    if (NodeSpan.Length > 0 && NodeSpan[_frontier.Best].HScore <= 0)
                    {
                        var leg = _routes.Trace(NodeSpan, _frontier.Best, false);
                        for (int j = 1; j < leg.Count - 1; j++)
                            res.Add(leg[j]);
                    }
                }
                res.Add(b);
            }
        }
        finally
        {
            _graph.GroupBricks = true;
            _goalPos = goal;
        }
        _routes.SplitCorners(res);
        return res;
    }

    public void Start(ulong fromVoxel, ulong toVoxel, Vector3 fromPos, Vector3 toPos)
    {
        _frontier.Reset();
        if (fromVoxel == VoxelMap.InvalidVoxel || toVoxel == VoxelMap.InvalidVoxel)
        {
            report(TraceLevel.Error, $"Bad input cells: {fromVoxel:X} -> {toVoxel:X}");
            return;
        }

        _goalLeaf = toVoxel;
        _goalVoxel = _graph.Representative(toVoxel);
        _goalPos = toPos;

        var startNode = _graph.Representative(fromVoxel);
        int id = _frontier.Discover(startNode, 0);
        ref var origin = ref NodeSpan[id];
        origin.Position = fromPos;
        origin.Leaf = fromVoxel;
        origin.GScore = 0;
        origin.HScore = HeuristicDistance(startNode, fromPos);
        _frontier.Schedule(id);
    }

    public void Execute(CancellationToken cancel, int maxSteps = 1000000) => Execute(cancel, maxSteps, false);

    private bool Execute(CancellationToken cancel, int maxSteps, bool checkPocket)
    {
        const int pollInterval = 1024;
        int steps = 0;
        FlightVisibility? visibility = null;
        while (steps < maxSteps && Expand(visibility))
        {
            if ((steps++ & (pollInterval - 1)) != 0)
                continue;
            cancel.ThrowIfCancellationRequested();

            if (checkPocket && steps == 16 * pollInterval + 1 && _frontier.CanExpand && _frontier.Find(_goalVoxel) < 0
                && IsolatedGoal(NodeSpan[0].Leaf, _goalLeaf, 32 * 1024, cancel) != null)
                return false;

            if (steps == pollInterval + 1 && steps < maxSteps && _useRaycast)
            {
                visibility = _visibility ??= new(HasClearApproach);
                visibility.Reset();
            }
        }
        return steps >= maxSteps;
    }

    private bool Expand(FlightVisibility? visibility)
    {
        if (!_frontier.CanExpand)
            return false;

        int curNodeIndex = _frontier.Take();
        ulong curVoxel = NodeSpan[curNodeIndex].Voxel;
        foreach (var dest in _graph.Expand(curVoxel))
            VisitNeighbour(curNodeIndex, dest, visibility);
        if (!_allowVolumeLinks)
            return true;

        var outgoing = _graph.GroupBricks ? _linksByRegion : _linksByLeaf;
        if (outgoing != null && outgoing.TryGetValue(curVoxel, out var edges))
            foreach (var link in edges)
                VisitVolumeLink(curNodeIndex, link);
        if (_exits.HasPortals)
            VisitPortals(curNodeIndex);
        return true;
    }

    public HashSet<ulong> ReachableNodes(ulong fromVoxel, int limit = int.MaxValue) =>
        Flood(fromVoxel, limit, true);

    internal HashSet<ulong>? IsolatedGoal(ulong start, ulong goal, int limit = 512, CancellationToken cancel = default)
    {
        if (_linksByLeaf != null || _exits.HasPortals)
            return null;
        var pocket = _sheets.Length == 0 ? Flood(goal, limit, false, cancel) : FloodTowards(goal, limit, cancel);
        return pocket?.Count < limit && !pocket.Contains(SearchNode(start)) ? pocket : null;
    }

    private HashSet<ulong> Flood(ulong fromVoxel, int limit, bool checkSheets, CancellationToken cancel = default)
    {
        var start = _graph.Representative(fromVoxel);
        var seen = new HashSet<ulong> { start };
        var stack = new Stack<ulong>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            cancel.ThrowIfCancellationRequested();
            var from = stack.Pop();
            var (fromMin, fromMax) = checkSheets ? _volume.VoxelBounds(from, 0) : default;
            foreach (var node in _graph.Expand(from))
            {
                if (checkSheets)
                {
                    if (seen.Contains(node)) continue;
                    var (min, max) = _volume.VoxelBounds(node, 0);
                    if (SheetBlocks((fromMin + fromMax) * 0.5f, (min + max) * 0.5f))
                        continue;
                }
                if (!seen.Add(node)) continue;
                if (seen.Count >= limit)
                    return seen;
                stack.Push(node);
            }
        }
        return seen;
    }

    private HashSet<ulong>? FloodTowards(ulong goal, int limit, CancellationToken cancel)
    {
        var first = (Cell: _graph.Representative(goal), Behind: 0ul);
        var states = new HashSet<(ulong, ulong)> { first };
        var cells = new HashSet<ulong> { first.Cell };
        var stack = new Stack<(ulong Cell, ulong Behind)>();
        stack.Push(first);
        while (stack.TryPop(out var target))
        {
            cancel.ThrowIfCancellationRequested();
            var targetBounds = _graph.Bounds(target.Cell);
            foreach (var cell in _graph.Expand(target.Cell))
            {
                if (SheetSides(_graph.Bounds(cell), targetBounds, target.Behind) is not { } behind || !states.Add((cell, behind)))
                    continue;
                cells.Add(cell);
                if (states.Count >= limit) return null;
                stack.Push((cell, behind));
            }
        }
        return cells;
    }

    private ulong? SheetSides((Vector3 Min, Vector3 Max) from, (Vector3 Min, Vector3 Max) to, ulong targetBehind)
    {
        var (min, max) = (Vector3.Min(from.Min, to.Min), Vector3.Max(from.Max, to.Max));
        ulong behind = 0;
        foreach (int i in new FlightBoundsBatch.Matches(_sheetBounds, min, max))
        {
            if (i >= 64) continue;
            ref readonly var sheet = ref _sheets[i];
            if (!sheet.Covers(min, max)) continue;
            ulong bit = 1ul << i;
            if ((targetBehind & bit) == 0 && sheet.Side(to.Min, to.Max) >= 0) continue;
            int side = sheet.Side(from.Min, from.Max);
            if (side > 0) return null;
            if (side == 0) behind |= bit;
        }
        return behind;
    }

    internal Vector3? EscapeStart(Vector3 from, ulong nearest, Func<Vector3, List<Vector3>, bool, int> sweep) =>
        _graph.EscapeStart(from, nearest, sweep);

    internal List<Vector3> FreePoints(Vector3 centre, HashSet<ulong>? pocket = null) =>
        _graph.FreePoints(centre, pocket);

    public ulong SearchNode(ulong leaf) => _graph.Representative(leaf);

    private void VisitNeighbour(int parentIndex, ulong nodeVoxel, FlightVisibility? visibility)
    {
        var nodeSpan = NodeSpan;
        ref var parentNode = ref nodeSpan[parentIndex];
        var nodeIndex = _frontier.Find(nodeVoxel);
        if (nodeIndex >= 0 && nodeSpan[nodeIndex].OpenHeapIndex < 0)
        {
            return;
        }

        (ulong Leaf, Vector3 Position) regionGoal = default;
        var isRegionGoal = false;
        List<(ulong Leaf, Vector3 Position)>? points = null;
        if (_regionGoals?.TryGetValue(nodeVoxel, out points) == true)
            foreach (var point in points)
                if (VoxelSearch.LineOfSight(_volume, parentNode.Leaf, point.Leaf, parentNode.Position, point.Position))
                {
                    regionGoal = point;
                    isRegionGoal = true;
                    break;
                }
        if (points is not null && !isRegionGoal)
            return;
        var (enterPos, enterLeaf) = isRegionGoal ? (regionGoal.Position, regionGoal.Leaf) :
            nodeVoxel == _goalVoxel ? (_goalPos, _goalLeaf) : _graph.Approach(nodeVoxel, parentNode.Position);
        if (enterPos.Y < _minimumY || SheetBlocks(parentNode.Position, enterPos))
            return;
        var exit = ExitHit(parentNode.Position, enterPos, false, out var exitEnter, out var exitLeave);
        if (exit >= 0)
        {
            if (_exits[exit].PortalVoxel != VoxelMap.InvalidVoxel)
            {
                var length = MathF.Max((enterPos - parentNode.Position).Length(), 1e-3f);
                var entry = parentNode.Position + (enterPos - parentNode.Position) * MathF.Min(exitEnter + 0.5f / length, (exitEnter + exitLeave) * 0.5f);
                VisitVolumeLink(parentIndex, new(entry, _exits[exit].Box.Pop!.Value, VoxelMap.InvalidVoxel, _exits[exit].PortalVoxel), PortalCost);
            }
            return;
        }

        if (Avoided(parentNode.Position, enterPos))
            return;

        if (nodeIndex >= 0 && LowerBoundGScore(ref parentNode, enterLeaf, enterPos) + ImprovementThreshold >= nodeSpan[nodeIndex].GScore)
            return;

        if (nodeIndex < 0)
            nodeIndex = _frontier.DiscoverNew(nodeVoxel, parentIndex);

        var nodes = NodeSpan;
        float jitter = _alternative ? 0 : (float)_rng.NextDouble() * NavigationPreferences.Current.Flight.Randomness;
        int source = SelectApproach(nodes, parentIndex, nodeIndex, enterLeaf, enterPos, visibility);
        ref readonly var from = ref nodes[source];
        float score = from.GScore + MoveCost(from.Position, enterPos) + jitter + NearGeometryCost(enterLeaf);
        if (score + ImprovementThreshold < nodes[nodeIndex].GScore)
            ScheduleArrival(nodeIndex, source, score, enterLeaf, enterPos);
    }

    private int SelectApproach(Span<Node> nodes, int parent, int destination, ulong leaf, Vector3 target, FlightVisibility? visibility)
    {
        if (!_useRaycast || nodes[parent].EnteredViaLink)
            return parent;

        int previous = nodes[parent].ParentIndex;
        ref readonly var candidate = ref nodes[previous];
        var origin = candidate.Position;
        bool clear = visibility?.CanSee(destination, candidate.Leaf, leaf, origin, target)
            ?? HasClearApproach(candidate.Leaf, leaf, origin, target);
        return clear ? previous : parent;
    }

    private bool HasClearApproach(ulong from, ulong to, Vector3 origin, Vector3 target) =>
        float.IsFinite((origin - target).LengthSquared()) &&
        ExitHit(origin, target, false, out _, out _) < 0 && !SheetBlocks(origin, target) &&
        VoxelSearch.LineOfSight(_volume, from, to, origin, target) && !Avoided(origin, target);

    private void VisitVolumeLink(int parentIndex, VolumeLink link, float? transitionCost = null)
    {
        ref var parentNode = ref NodeSpan[parentIndex];
        if (Avoided(parentNode.Position, link.Start) || Avoided(link.Start, link.End))
            return;

        var endNode = _graph.Representative(link.EndVoxel);
        var nodeIndex = _frontier.Find(endNode);
        if (nodeIndex < 0)
            nodeIndex = _frontier.DiscoverNew(endNode, parentIndex);
        else if (NodeSpan[nodeIndex].OpenHeapIndex < 0)
            return;

        parentNode = ref NodeSpan[parentIndex];
        var approachDistance = (parentNode.Position - link.Start).Length();
        var transitionDistance = transitionCost ?? (link.Start - link.End).Length();
        var verticalPenalty = 0.2f * (MathF.Abs(parentNode.Position.Y - link.Start.Y) + (transitionCost != null ? 0 : MathF.Abs(link.Start.Y - link.End.Y)));
        var nodeG = parentNode.GScore + approachDistance + transitionDistance + verticalPenalty;

        if (nodeG + ImprovementThreshold >= NodeSpan[nodeIndex].GScore)
            return;
        ScheduleArrival(nodeIndex, parentIndex, nodeG, link.EndVoxel, link.End, link.Start);
    }

    private void ScheduleArrival(int id, int source, float cost, ulong leaf, Vector3 position, Vector3? linkStart = null)
    {
        ref var arrival = ref NodeSpan[id];
        arrival.GScore = cost;
        arrival.HScore = HeuristicDistance(arrival.Voxel, position);
        arrival.ParentIndex = source;
        arrival.Position = position;
        arrival.Leaf = leaf;
        arrival.EnteredViaLink = linkStart.HasValue;
        arrival.LinkStart = linkStart.GetValueOrDefault();
        arrival.Area = linkStart.HasValue ? WaypointKind.ClientPathEnd : WaypointKind.None;
        _frontier.Schedule(id);
    }

    private readonly Random _rng;

    private float LowerBoundGScore(ref Node parent, ulong destLeaf, Vector3 destPos)
    {
        var cost = parent.GScore + MoveCost(parent.Position, destPos);
        if (_useRaycast)
        {
            ref var grandParent = ref NodeSpan[parent.ParentIndex];
            cost = MathF.Min(cost, grandParent.GScore + MoveCost(grandParent.Position, destPos));
        }
        return cost + NearGeometryCost(destLeaf);
    }

    private static float MoveCost(Vector3 from, Vector3 to) => (to - from).Length() + 0.2f * MathF.Abs(from.Y - to.Y);

    private float NearGeometryCost(ulong destLeaf) => _graph.GroupBricks && (ushort)(destLeaf >> (VoxelMap.IndexLevelShift * _volume.BrickLevel)) != VoxelMap.IndexLevelMask ? NearGeometryPenalty : 0;

    private float HeuristicDistance(ulong nodeVoxel, Vector3 v) =>
        _regionGoals is not null ? (_regionGoals.ContainsKey(nodeVoxel) ? 0 : (v - _goalPos).Length() * 3.0f) :
        nodeVoxel == _goalVoxel ? 0 : (v - _goalPos).Length() * (_alternative ? 1.75f : 3.0f);
}
