using System.Diagnostics;
using System.Numerics;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal partial class PathfindGraph
{
    private sealed class SearchLabel(
        int nodeId,
        float cost,
        ulong gilSpent,
        int parentIndex,
        GraphEdge? incomingEdge,
        bool usesStartReachability)
    {
        internal int NodeId { get; } = nodeId;
        internal float Cost { get; } = cost;
        internal ulong GilSpent { get; } = gilSpent;
        internal int ParentIndex { get; } = parentIndex;
        internal GraphEdge? IncomingEdge { get; } = incomingEdge;
        internal bool UsesStartReachability { get; } = usesStartReachability;
        internal bool AwaitingPorterRide => IncomingEdge is { } edge && IsPorterApproach(edge);
        internal float SprintStart { get; init; }
        internal float SprintAge => Cost - SprintStart;
        internal bool Active { get; set; } = true;
    }

    private readonly record struct RouteResult(List<PathStep> Steps, float Cost = 0f, bool UsesPaidTravel = false);

    private static List<PathStep> SelectRoute(MappingNavigator nav, Func<bool, ulong, RouteResult> search)
    {
        if (MappingConfig.PreferCheapest)
        {
            var best = search(true, 0);
            if (best.Steps.Count != 0) return best.Steps;
            best = search(true, ulong.MaxValue);
            if (best.Steps.Count == 0) return best.Steps;
            ulong low = 1, high = Fare(best);
            var replan = nav._pathNeedsRecalcOnArrival;
            while (low < high)
            {
                var cap = low + (high - low) / 2;
                var candidate = search(true, cap);
                if (candidate.Steps.Count == 0) low = cap + 1;
                else
                {
                    best = candidate;
                    high = Math.Min(cap, Fare(best));
                    replan = nav._pathNeedsRecalcOnArrival;
                }
            }
            nav._pathNeedsRecalcOnArrival = replan;
            return best.Steps;

            static ulong Fare(RouteResult result) => result.Steps.Aggregate(0ul, (sum, step) => sum + step.GilCost);
        }
        if (MappingConfig.PreferFastest) return search(true, ulong.MaxValue).Steps;
        int minimumSavings = MappingConfig.MinimumPaidTravelSavingsSeconds;
        if (minimumSavings <= 0)
            return search(false, ulong.MaxValue).Steps;

        var fastest = search(true, ulong.MaxValue);
        if (fastest.Steps.Count == 0)
            return search(false, ulong.MaxValue).Steps;
        if (!fastest.UsesPaidTravel)
            return fastest.Steps;

        var recalcOnArrival = nav._pathNeedsRecalcOnArrival;
        var free = search(true, 0);
        if (free.Steps.Count > 0 && free.Cost - fastest.Cost < minimumSavings)
            return free.Steps;

        nav._pathNeedsRecalcOnArrival = recalcOnArrival;
        return fastest.Steps;
    }

    public List<PathStep> FindPath(
        TerritoryNode start, TerritoryNode goal, MappingNavigator nav,
        HashSet<int>? currentTerritoryReachable, HashSet<int>? goalReachableNodes,
        bool? directGoalReachable = null, float? directFlightLength = null, float? directWalkLength = null)
    {
        if (GlobalState.Current?.FlightChecks is { } checks) checks.ShardFinish = null;
        return RecordFlightPlan(SelectRoute(nav, (rankByCost, budget) => SearchPath(start, goal, nav, currentTerritoryReachable,
            goalReachableNodes, directGoalReachable, directFlightLength, directWalkLength, rankByCost, budget)));
    }

    private static List<PathStep> RecordFlightPlan(List<PathStep> steps) =>
        GlobalState.Current?.FlightChecks?.Record(steps) ?? steps;

    private RouteResult SearchPath(
        TerritoryNode start, TerritoryNode goal, MappingNavigator nav,
        HashSet<int>? currentTerritoryReachable, HashSet<int>? goalReachableNodes,
        bool? directGoalReachable, float? directFlightLength, float? directWalkLength,
        bool rankByCost, ulong budget)
    {
        float? directFlightCost = directFlightLength is >= 0 and < float.PositiveInfinity &&
            start.TerritoryId == goal.TerritoryId && MappingConfig.UseFlight && nav.CanMount(start.TerritoryId, fromCurrentPosition: true) &&
            GlobalState.Current?.NoFlightTerritoryId != start.TerritoryId &&
            GlobalState.Current?.FlightChecks?.GroundAlternatives.ContainsKey(new(start.TerritoryId, start.Position, goal.Position)) != true
            ? MappingNavigator.TravelCostModel.FlightTravelCost(directFlightLength.Value, true)
            : null;
        if (directFlightCost.HasValue && GlobalState.Current?.FlightChecks?.Landings.TryGetValue(
                new(start.TerritoryId, start.Position, goal.Position), out var landing) == true)
            directFlightCost += landing.GroundTravel(start.TerritoryId).Cost;

        var sw = Stopwatch.StartNew();
        var walkProv = nav.MovementProviders.OfType<WalkProvider>().First();

        nav.PrecomputeHops(goal.TerritoryId);

        int startId = ResolveOrInject(start, walkProv);
        int goalId = InjectRaw(goal);

        if (startId < 0 || goalId < 0)
        {
            Console.Error.WriteLine("[PathfindGraph] Could not resolve start/goal to graph nodes");
            CleanupOverflow();
            return new([]);
        }

        var playerEdges = new List<GraphEdge>();
        if (startId >= 0)
            InjectPlayerEdges(startId, start, nav, walkProv, playerEdges, currentTerritoryReachable);
        if (start.TerritoryId == goal.TerritoryId && GlobalState.Current?.FlightChecks?.TeleportArrival == start.TerritoryId &&
            (directFlightCost.HasValue || directGoalReachable == true && directWalkLength.HasValue))
            playerEdges.RemoveAll(edge => edge.Mode is TravelMode.Teleport or TravelMode.Return);

        bool goalIsOverflow = goalId >= _nodes.Length;
        if (goalIsOverflow)
        {
            bool goalMeshAvailable = goalReachableNodes != null;
            InjectGoalEdges(
                goalId, goal, nav,
                goalMeshAvailable ? goalReachableNodes : null,
                directGoalReachable);
            nav._pathNeedsRecalcOnArrival = !goalMeshAvailable;
        }

        int totalNodes = _nodes.Length + _overflowNodes.Count;
        var availableGil = Math.Min(budget, (ulong)Math.Max(0L,
            (GlobalState.Current?.Gil ?? 0L) - Math.Max(0, MappingConfig.MinimumGilReserve)));
        var labels = new List<SearchLabel>(totalNodes);
        var labelsByNode = CreateLabelIndex(totalNodes);
        var startLabel = AddLabel(
            labels, labelsByNode, startId, 0f, 0, -1, null, currentTerritoryReachable is not null);
        var frontier = new PriorityQueue<int, float>();
        frontier.Enqueue(startLabel, 0f);

        int iterations = 0;
        var safetyLimit = Math.Max(3000, totalNodes * 8);
        bool useCostPriority = rankByCost || directFlightCost.HasValue || currentTerritoryReachable is not null ||
            GlobalState.Current?.FlightChecks?.RankRemoteWalksByCost == true;
        var finishes = new GoalCosts();

        while (frontier.Count > 0)
        {
            int currentLabelIndex = frontier.Dequeue();
            var currentLabel = labels[currentLabelIndex];
            if (!currentLabel.Active)
                continue;
            if (directFlightCost is { } cost && currentLabel.Cost > cost)
                break;
            if (++iterations > safetyLimit)
            {
                Console.Error.WriteLine($"[PathfindGraph] Safety limit reached after {safetyLimit} iterations");
                break;
            }
            int currentId = currentLabel.NodeId;

            if (currentId == goalId)
            {
                var path = ReconstructPath(currentLabelIndex, labels, out var usesPaidTravel);
                if (useCostPriority && currentTerritoryReachable != null && !MappingConfig.PreferCheapest &&
                    (MappingConfig.PreferFastest || MappingConfig.MinimumPaidTravelSavingsSeconds <= 0) &&
                    GlobalState.Current?.FlightChecks is { } checks && path.Count >= 2 &&
                    path[^2].Mode == TravelMode.Aethernet && path[^1] is { GoalProbeNodeId: >= 0 } last &&
                    last.GroundMovement != GroundMovementMode.Flight && IsAethernetArrival(last.GoalProbeNodeId))
                {
                    var pending = PendingFinishBound(frontier, labels, startId, goalId);
                    var bound = finishes.Alternative(currentLabel.Cost, pending, directFlightCost);
                    checks.ShardFinish = new(last, labels[currentLabel.ParentIndex].Cost, bound, _pendingGoalCanMount);
                }
                sw.Stop();
                Console.Error.WriteLine(
                    $"[PathfindGraph] Path found: {path.Count} steps, {iterations} iterations, {sw.Elapsed.TotalMilliseconds:F2}ms");
                CleanupOverflow();
                return new(path, currentLabel.Cost, usesPaidTravel);
            }

            float currentCost = currentLabel.Cost;
            var edges = GetEdges(currentId);
            IEnumerable<GraphEdge> allEdges = edges;
            if (currentId == startId && playerEdges.Count > 0)
                allEdges = edges.Concat(playerEdges);

            var currentNode = GetNode(currentId);

            var comparingDirectWalk = currentId == startId &&
                (directFlightCost.HasValue || directWalkLength.HasValue);
            var syntheticGoalEdge = currentLabel.AwaitingPorterRide || (comparingDirectWalk && directGoalReachable != true)
                ? null
                : GetSyntheticGoalEdge(currentId, currentNode, startId);
            if (syntheticGoalEdge.HasValue)
            {
                var goalEdge = syntheticGoalEdge.Value;
                var goalNeighbor = GetNode(goalEdge.ToNodeId);

                if (ScoreWalkEdge(goalEdge, currentId, currentNode, goalNeighbor, nav, currentId == startId,
                    currentLabel.SprintAge, locallyReachable: false, directWalkLength: comparingDirectWalk ? directWalkLength ?? goalEdge.Distance : null,
                    syntheticGoal: true) is { } selectedGoalEdge &&
                    ApplyFlightCheck(selectedGoalEdge, currentNode, goalNeighbor, nav, currentId == startId, currentLabel.SprintAge) is { } checkedGoal)
                {
                    if (currentId != startId && checkedGoal.GroundMovement != GroundMovementMode.Flight &&
                        GlobalState.Current?.FlightChecks?.Transfers.ContainsKey(new(currentNode.TerritoryId, currentNode.Position, goalNeighbor.Position)) != true &&
                        GlobalState.Current?.FlightChecks?.GoalWalkLengths.TryGetValue(
                            (currentId, goalNeighbor.Position), out var measuredLength) == true &&
                        float.IsFinite(measuredLength))
                    {
                        var travel = MappingNavigator.TravelCostModel.GroundTravelCost(
                            MathF.Max(measuredLength, goalEdge.Distance), goalNeighbor.TerritoryId,
                            nav.CanMount(goalNeighbor.TerritoryId), canFly: false, isInitialEdge: false, currentLabel.SprintAge);
                        checkedGoal = checkedGoal.WithGroundTravel(travel.Cost, travel.Mode);
                    }
                    float goalNewCost = currentCost + checkedGoal.Cost;
                    finishes.Include(goalNewCost);
                    int goalLabel = TryAddCandidate(
                        labels, labelsByNode, currentLabelIndex,
                        checkedGoal, goalNewCost, availableGil);
                    if (goalLabel >= 0)
                        frontier.Enqueue(goalLabel, goalNewCost);
                }
            }

            foreach (var edge in allEdges)
            {
                if (edge.Mode == TravelMode.Warp && !MappingConfig.UseWarps) continue;
                if (edge.Mode == TravelMode.Aethernet && !MappingConfig.UseAethernet) continue;
                if (edge.Mode == TravelMode.Teleport && !MappingConfig.UseAetherytes) continue;
                if (!CanTraversePorterEdge(edge, currentLabel.AwaitingPorterRide)) continue;
                if (edge.IsAvailable != null && !edge.IsAvailable()) continue;

                var neighborNode = GetNode(edge.ToNodeId);

                if (!nav.CanEnterTerritory(currentNode.TerritoryId, neighborNode.TerritoryId, goal.TerritoryId, edge.Mode))
                    continue;

                if (neighborNode.TerritoryId != goal.TerritoryId
                 && !nav.CurrentHopsToGoal.ContainsKey(neighborNode.TerritoryId))
                    continue;

                if (currentLabel.UsesStartReachability
                 && edge.Mode == TravelMode.Walk
                 && neighborNode.TerritoryId == start.TerritoryId
                 && !currentTerritoryReachable!.Contains(edge.ToNodeId))
                    continue;

                if (ScoreWalkEdge(edge, currentId, currentNode, neighborNode, nav, currentId == startId,
                    currentLabel.SprintAge, locallyReachable: currentId == startId && currentTerritoryReachable?.Contains(edge.ToNodeId) == true)
                    is not { } selectedEdge ||
                    ApplyFlightCheck(selectedEdge, currentNode, neighborNode, nav, currentId == startId, currentLabel.SprintAge) is not { } checkedEdge)
                    continue;
                float edgeCost = checkedEdge.Cost;

                float sameTerritoryDetourPenalty =
                    !rankByCost && goal.TerritoryId == start.TerritoryId
                    && currentNode.TerritoryId == goal.TerritoryId
                    && neighborNode.TerritoryId != goal.TerritoryId
                        ? MappingNavigator.TravelCostModel.SameTerritoryDetourPenalty
                        : 0f;

                float newCost = currentCost + edgeCost + sameTerritoryDetourPenalty;
                int nextLabel = TryAddCandidate(
                    labels, labelsByNode, currentLabelIndex,
                    checkedEdge, newCost, availableGil);
                if (nextLabel >= 0)
                {
                    if (useCostPriority)
                    {
                        frontier.Enqueue(nextLabel, newCost);
                        continue;
                    }
                    int currentHops = nav.CurrentHopsToGoal.GetValueOrDefault(currentNode.TerritoryId, int.MaxValue);
                    int neighborHops = nav.CurrentHopsToGoal.GetValueOrDefault(neighborNode.TerritoryId, 0);
                    float backtrackPenalty = neighborHops > currentHops
                        ? MappingNavigator.TravelCostModel.TeleportFixedCost * 2f
                        : 0f;

                    float heuristic = MappingNavigator.TravelCostModel.Heuristic(neighborNode, goal, nav.CurrentHopsToGoal);
                    frontier.Enqueue(nextLabel, newCost + backtrackPenalty + heuristic);
                }
            }
        }

        sw.Stop();
        CleanupOverflow();
        if (directFlightCost is { } flightCost)
        {
            nav._pathNeedsRecalcOnArrival = false;
            Console.Error.WriteLine($"[PathfindGraph] Direct flight selected: {flightCost:F1}s, {iterations} iterations, {sw.Elapsed.TotalMilliseconds:F2}ms");
            return new([new PathStep
            {
                From = start,
                To = goal,
                Cost = flightCost,
                Mode = TravelMode.Walk,
                GroundMovement = GroundMovementMode.Flight,
            }], flightCost);
        }
        Console.Error.WriteLine(
            $"[PathfindGraph] No path found after {iterations} iterations, {sw.Elapsed.TotalMilliseconds:F2}ms");
        return new([]);
    }

    private float PendingFinishBound(PriorityQueue<int, float> frontier, List<SearchLabel> labels, int startId, int goalId)
    {
        var bound = float.PositiveInfinity;
        while (frontier.TryDequeue(out var index, out var cost) && cost < bound)
        {
            var label = labels[index];
            if (!label.Active) continue;
            var id = label.NodeId;
            if (id == goalId || id == startId || CanWalkFrom(GetNode(id).Type)) return cost;
            foreach (var edge in GetEdges(id))
            {
                if (edge.Mode == TravelMode.Walk || edge.GroundMovement != GroundMovementMode.Foot) return cost;
                bound = MathF.Min(bound, cost + edge.Cost);
            }
        }
        return bound;
    }

    internal struct GoalCosts()
    {
        private float best = float.PositiveInfinity, second = float.PositiveInfinity;

        internal void Include(float cost)
        {
            if (cost < best) (best, second) = (cost, best);
            else if (cost < second) second = cost;
        }

        internal readonly float Alternative(float winner, float pending, float? flight) =>
            MathF.Min(winner == best ? second : best, MathF.Min(pending, flight ?? float.PositiveInfinity));
    }

    public List<PathStep> FindPathToTerritory(TerritoryNode start, uint targetTerritoryId, MappingNavigator nav,
        HashSet<int>? currentTerritoryReachable, TerritoryApproach? approachArea = null)
    {
        var steps = RecordFlightPlan(SelectRoute(nav, (rankByCost, budget) => SearchTerritory(start, targetTerritoryId, nav,
            currentTerritoryReachable, approachArea, rankByCost, budget)));
        if (steps.Count > 0 && approachArea is { } area &&
            GlobalState.Current is { FlightChecks: { TryRemoteWalks: true } checks } state &&
            targetTerritoryId != state.CurrentTerritory)
        {
            var approach = area.From(steps[^1].To);
            checks.PlannedWalks.Add(approach);
            if (nav.CanMount(targetTerritoryId) && nav.CanFly(targetTerritoryId))
                checks.Planned.Add(approach.Leg);
        }
        return steps;
    }

    private RouteResult SearchTerritory(TerritoryNode start, uint targetTerritoryId, MappingNavigator nav,
        HashSet<int>? currentTerritoryReachable, TerritoryApproach? approachArea, bool rankByCost, ulong budget)
    {
        var sw = Stopwatch.StartNew();
        var walkProv = nav.MovementProviders.OfType<WalkProvider>().First();

        nav.PrecomputeHops(targetTerritoryId);

        int startId = ResolveOrInject(start, walkProv);
        if (startId < 0)
        {
            CleanupOverflow();
            return new([]);
        }

        var playerEdges = new List<GraphEdge>();
        if (startId >= 0)
            InjectPlayerEdges(startId, start, nav, walkProv, playerEdges, currentTerritoryReachable);

        int totalNodes = _nodes.Length + _overflowNodes.Count;
        var availableGil = Math.Min(budget, (ulong)Math.Max(0L,
            (GlobalState.Current?.Gil ?? 0L) - Math.Max(0, MappingConfig.MinimumGilReserve)));
        var labels = new List<SearchLabel>(totalNodes);
        var labelsByNode = CreateLabelIndex(totalNodes);
        var startLabel = AddLabel(
            labels, labelsByNode, startId, 0f, 0, -1, null, currentTerritoryReachable is not null);
        var heuristicDummy = new TerritoryNode { TerritoryId = targetTerritoryId, Position = Vector3.Zero };
        var frontier = new PriorityQueue<int, float>();
        frontier.Enqueue(startLabel, 0f);

        int iterations = 0;
        var safetyLimit = Math.Max(3000, totalNodes * 8);

        int bestArrival = -1;
        float bestArrivalCost = float.PositiveInfinity;
        var directTeleport = approachArea.HasValue && playerEdges.Any(edge =>
            edge.Mode == TravelMode.Teleport && edge.GilCost <= availableGil &&
            _nodes[edge.ToNodeId].TerritoryId == targetTerritoryId &&
            nav.CanEnterTerritory(start.TerritoryId, targetTerritoryId, targetTerritoryId, edge.Mode));
        bool useCostPriority = rankByCost || GlobalState.Current?.FlightChecks?.RankRemoteWalksByCost == true;
        while (frontier.Count > 0)
        {
            int currentLabelIndex = frontier.Dequeue();
            var currentLabel = labels[currentLabelIndex];
            if (!currentLabel.Active)
                continue;
            if (useCostPriority && currentLabel.Cost >= bestArrivalCost)
                break;
            if (++iterations > safetyLimit)
            {
                Console.Error.WriteLine($"[PathfindGraph.FindPathToTerritory] Safety limit reached");
                break;
            }
            int currentId = currentLabel.NodeId;

            if (currentId < _nodes.Length)
            {
                var currentNode = _nodes[currentId];
                if (currentNode.TerritoryId == targetTerritoryId &&
                    (currentNode.Type == NodeType.PopRange || currentLabel.IncomingEdge?.Mode == TravelMode.ChocoboPorter))
                {
                    if (useCostPriority && approachArea.HasValue)
                    {
                        var arrivalCost = currentLabel.Cost + OnwardCost(currentNode);
                        if (arrivalCost < bestArrivalCost)
                        {
                            bestArrival = currentLabelIndex;
                            bestArrivalCost = arrivalCost;
                        }
                    }
                    else
                    {
                        var path = ReconstructPath(currentLabelIndex, labels, out var usesPaidTravel);
                        sw.Stop();
                        Console.Error.WriteLine(
                            $"[PathfindGraph.FindPathToTerritory] Path found: {path.Count} steps, {iterations} iterations, {sw.Elapsed.TotalMilliseconds:F2}ms");
                        CleanupOverflow();
                        return new(path, currentLabel.Cost, usesPaidTravel);
                    }
                }
            }

            float currentCost = currentLabel.Cost;
            var edges = GetEdges(currentId);
            IEnumerable<GraphEdge> allEdges = edges;
            if (currentId == startId && playerEdges.Count > 0)
                allEdges = edges.Concat(playerEdges);

            var expandingNode = GetNode(currentId);

            foreach (var edge in allEdges)
            {
                if (edge.Mode == TravelMode.Warp && !MappingConfig.UseWarps) continue;
                if (edge.Mode == TravelMode.Aethernet && !MappingConfig.UseAethernet) continue;
                if (edge.Mode == TravelMode.Teleport && !MappingConfig.UseAetherytes) continue;
                if (!CanTraversePorterEdge(edge, currentLabel.AwaitingPorterRide)) continue;
                if (edge.IsAvailable != null && !edge.IsAvailable()) continue;
                if (edge.ToNodeId >= _nodes.Length) continue;

                var neighborNode = _nodes[edge.ToNodeId];

                if (!nav.CanEnterTerritory(expandingNode.TerritoryId, neighborNode.TerritoryId, targetTerritoryId, edge.Mode))
                    continue;

                if (neighborNode.TerritoryId != targetTerritoryId
                 && !nav.CurrentHopsToGoal.ContainsKey(neighborNode.TerritoryId))
                    continue;

                if (currentLabel.UsesStartReachability
                 && edge.Mode == TravelMode.Walk
                 && neighborNode.TerritoryId == start.TerritoryId
                 && !currentTerritoryReachable!.Contains(edge.ToNodeId))
                    continue;

                if (ScoreWalkEdge(edge, currentId, expandingNode, neighborNode, nav, currentId == startId,
                    currentLabel.SprintAge, locallyReachable: currentId == startId && currentTerritoryReachable?.Contains(edge.ToNodeId) == true)
                    is not { } selectedEdge ||
                    ApplyFlightCheck(selectedEdge, expandingNode, neighborNode, nav, currentId == startId, currentLabel.SprintAge) is not { } checkedEdge)
                    continue;
                if (directTeleport && currentLabel.IncomingEdge?.Mode == TravelMode.Teleport &&
                    expandingNode.TerritoryId != targetTerritoryId && checkedEdge.GroundMovement == GroundMovementMode.Flight &&
                    GlobalState.Current?.FlightChecks is { } checks)
                {
                    var leg = checks.WalkLeg(expandingNode, neighborNode);
                    if (checks.RemoteWalks.TryGetValue(leg, out var walk) && walk is null or float.PositiveInfinity &&
                        !checks.RemoteFlights.ContainsKey(leg))
                        continue;
                }
                float edgeCost = checkedEdge.Cost;

                float newCost = currentCost + edgeCost;
                int nextLabel = TryAddCandidate(
                    labels, labelsByNode, currentLabelIndex,
                    checkedEdge, newCost, availableGil);
                if (nextLabel >= 0)
                {
                    if (useCostPriority)
                    {
                        frontier.Enqueue(nextLabel, newCost);
                        continue;
                    }
                    int currentHops = nav.CurrentHopsToGoal.GetValueOrDefault(expandingNode.TerritoryId, int.MaxValue);
                    int neighborHops = nav.CurrentHopsToGoal.GetValueOrDefault(neighborNode.TerritoryId, 0);
                    float backtrackPenalty = neighborHops > currentHops
                        ? MappingNavigator.TravelCostModel.TeleportFixedCost * 2f
                        : 0f;

                    float heuristic = neighborNode.TerritoryId == targetTerritoryId
                        ? 0f
                        : MappingNavigator.TravelCostModel.Heuristic(neighborNode, heuristicDummy, nav.CurrentHopsToGoal);
                    if (approachArea.HasValue && neighborNode.TerritoryId == targetTerritoryId &&
                        (neighborNode.Type == NodeType.PopRange || selectedEdge.Mode == TravelMode.ChocoboPorter))
                        heuristic = OnwardCost(neighborNode);
                    frontier.Enqueue(nextLabel, currentTerritoryReachable is null
                        ? newCost + backtrackPenalty + heuristic
                        : newCost + (neighborNode.TerritoryId == targetTerritoryId ? heuristic : 0f));
                }
            }
        }

        sw.Stop();
        if (bestArrival >= 0)
        {
            var path = ReconstructPath(bestArrival, labels, out var usesPaidTravel);
            CleanupOverflow();
            return new(path, bestArrivalCost, usesPaidTravel);
        }

        Console.Error.WriteLine($"[PathfindGraph.FindPathToTerritory] No path found after {iterations} iterations");
        CleanupOverflow();
        return new([]);

        float OnwardCost(TerritoryNode arrival)
        {
            var area = approachArea!.Value;
            var distance = Vector2.Distance(new(arrival.Position.X, arrival.Position.Z), new(area.Center.X, area.Center.Z));
            var canMount = nav.CanMount(targetTerritoryId);
            var canFly = nav.CanFly(targetTerritoryId) && MappingConfig.UseMount;
            if (GlobalState.Current is { FlightChecks: { } checks } state)
            {
                var leg = area.From(arrival);
                var walk = checks.WalkDistance(leg, state.CurrentTerritory, distance, distance);
                if (canFly && canMount && checks.RemoteFlights.TryGetValue(leg, out var flight))
                {
                    var ground = MappingNavigator.TravelCostModel.GroundTravelCost(Math.Max(0, walk.Distance - area.Radius),
                        targetTerritoryId, canMount, false, isInitialEdge: false);
                    if (distance - area.Radius < MappingConfig.MinMountDistance && !state.IsMounted) return ground.Cost;
                    return Math.Min(ground.Cost, MappingNavigator.TravelCostModel.FlightTravelCost(
                        Math.Max(0, flight - area.Radius), isInitialEdge: false));
                }
                if (!canFly || !canMount || checks.CoveredStarts.Contains(leg))
                    distance = walk.Distance;
            }
            var remaining = Math.Max(0f, distance - area.Radius);
            return MappingNavigator.TravelCostModel.GroundTravelCost(remaining, targetTerritoryId,
                canMount, canFly,
                isInitialEdge: false).Cost;
        }
    }

    private List<PathStep> ReconstructPath(int goalLabelIndex, IReadOnlyList<SearchLabel> labels, out bool usesPaidTravel)
    {
        usesPaidTravel = false;
        var steps = new List<PathStep>();
        var startId = labels[0].NodeId;
        var startTerritory = GetNode(startId).TerritoryId;
        int currentLabelIndex = goalLabelIndex;

        while (labels[currentLabelIndex].ParentIndex >= 0)
        {
            var label = labels[currentLabelIndex];
            var parent = labels[label.ParentIndex];
            var edge = label.IncomingEdge!.Value;
            usesPaidTravel |= edge.GilCost > 0 && edge.Mode is TravelMode.Teleport or TravelMode.Warp;
            var fromNode = GetNode(parent.NodeId);
            var toNode = GetNode(label.NodeId);

            steps.Add(new PathStep
            {
                From = fromNode,
                To = toNode,
                Cost = edge.Cost,
                GilCost = edge.GilCost,
                Mode = edge.Mode,
                GroundMovement = edge.GroundMovement,
                RideAround = edge.RideAround,
                AllowRemoteWalk = edge.AllowRemoteWalk,
                DestinationType = edge.DestType,
                MetadataId = edge.MetadataId,
                StartProbeNodeId = edge.Mode == TravelMode.Walk && parent.UsesStartReachability &&
                    label.NodeId < _nodes.Length && toNode.TerritoryId == startTerritory ? label.NodeId : -1,
                GoalProbeNodeId = edge.Mode == TravelMode.Walk && label.NodeId == _pendingGoalId &&
                    _pendingGoalAllowedSources is not null && parent.NodeId != startId ? parent.NodeId : -1,
                DistancedTo = toNode.DistancedPosition.HasValue
                    ? new TerritoryNode { TerritoryId = toNode.TerritoryId, Position = toNode.DistancedPosition.Value, Type = toNode.Type }
                    : null
            });

            currentLabelIndex = label.ParentIndex;
        }

        steps.Reverse();
        return steps;
    }

    private static List<int>[] CreateLabelIndex(int nodeCount)
    {
        var result = new List<int>[nodeCount];
        for (var index = 0; index < result.Length; index++)
            result[index] = new List<int>(1);
        return result;
    }

    private static int AddLabel(
        List<SearchLabel> labels,
        IReadOnlyList<List<int>> labelsByNode,
        int nodeId,
        float cost,
        ulong gilSpent,
        int parentIndex,
        GraphEdge? incomingEdge,
        bool usesStartReachability)
    {
        var index = labels.Count;
        var sprintStart = GlobalState.Current?.IsSprinting == true ? 0f : float.NegativeInfinity;
        if (parentIndex >= 0)
        {
            var parent = labels[parentIndex];
            sprintStart = incomingEdge?.GroundMovement == GroundMovementMode.Sprint &&
                parent.SprintAge >= MappingNavigator.TravelCostModel.SprintCooldown ? parent.Cost : parent.SprintStart;
        }
        labels.Add(new SearchLabel(nodeId, cost, gilSpent, parentIndex, incomingEdge, usesStartReachability)
            { SprintStart = sprintStart });
        labelsByNode[nodeId].Add(index);
        return index;
    }

    private static int TryAddCandidate(
        List<SearchLabel> labels,
        IReadOnlyList<List<int>> labelsByNode,
        int parentIndex,
        GraphEdge edge,
        float cost,
        ulong availableGil)
    {
        var parent = labels[parentIndex];
        if (edge.GilCost > availableGil - parent.GilSpent)
            return -1;

        var gilSpent = parent.GilSpent + edge.GilCost;
        var usesStartReachability = parent.UsesStartReachability && edge.Mode == TravelMode.Walk;
        var awaitingPorterRide = IsPorterApproach(edge);
        var nodeLabels = labelsByNode[edge.ToNodeId];

        foreach (var existingIndex in nodeLabels)
        {
            var existing = labels[existingIndex];
            if (existing.Active && existing.UsesStartReachability == usesStartReachability &&
                existing.AwaitingPorterRide == awaitingPorterRide &&
                existing.Cost <= cost && existing.GilSpent <= gilSpent)
                return -1;
        }

        foreach (var existingIndex in nodeLabels)
        {
            var existing = labels[existingIndex];
            if (existing.Active && existing.UsesStartReachability == usesStartReachability &&
                existing.AwaitingPorterRide == awaitingPorterRide &&
                cost <= existing.Cost && gilSpent <= existing.GilSpent)
                existing.Active = false;
        }

        return AddLabel(
            labels, labelsByNode, edge.ToNodeId, cost, gilSpent,
            parentIndex, edge, usesStartReachability);
    }

}
