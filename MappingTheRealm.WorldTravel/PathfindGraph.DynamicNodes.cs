using System.Numerics;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal partial class PathfindGraph
{
    private List<TerritoryNode> _overflowNodes = new();
    private List<List<GraphEdge>> _overflowAdjacency = new();

    private TerritoryNode GetNode(int id)
        => id < _nodes.Length ? _nodes[id] : _overflowNodes[id - _nodes.Length];

    private List<GraphEdge> GetEdges(int id)
        => id < _adjacency.Length ? _adjacency[id] : _overflowAdjacency[id - _nodes.Length];

    private int ResolveOrInject(TerritoryNode node, WalkProvider walkProv)
    {
        var canonical = walkProv.GetAnchorInstance(node);
        if (_nodeToId.TryGetValue(canonical, out int existingId))
            return existingId;

        int overflowId = _nodes.Length + _overflowNodes.Count;
        _overflowNodes.Add(node);
        _overflowAdjacency.Add(new List<GraphEdge>(16));
        return overflowId;
    }

    private int InjectRaw(TerritoryNode node)
    {
        int overflowId = _nodes.Length + _overflowNodes.Count;
        _overflowNodes.Add(node);
        _overflowAdjacency.Add(new List<GraphEdge>(16));
        return overflowId;
    }

    private void CleanupOverflow()
    {
        _overflowNodes.Clear();
        _overflowAdjacency.Clear();
        _pendingGoalId = -1;
        _pendingGoalAllowedSources = null;
        _pendingGoalDirectlyReachableFromStart = null;
    }

    private void InjectPlayerEdges(
        int playerNodeId, TerritoryNode playerNode,
        MappingNavigator nav, WalkProvider walkProv,
        List<GraphEdge> playerEdges, HashSet<int>? currentTerritoryReachable)
    {
        bool canMount = nav.CanMount(playerNode.TerritoryId, fromCurrentPosition: true);
        bool canFly = nav.CanFly(playerNode.TerritoryId, fromCurrentPosition: true) && MappingConfig.UseMount;

        if (_nodesByTerritory.TryGetValue(playerNode.TerritoryId, out var sameTerritoryNodes))
        {
            foreach (int targetId in sameTerritoryNodes)
            {
                if (targetId == playerNodeId) continue;
                var targetNode = _nodes[targetId];

                if (targetNode.Type == NodeType.PopRange) continue;

                if (targetNode.Type == NodeType.Warp)
                {
                    if (nav.GetWarps().TryGetValue(targetNode.MetadataId, out var warp)
                        && warp.WarpLogicRowId == 2)
                        continue;
                }

                if (currentTerritoryReachable != null && !currentTerritoryReachable.Contains(targetId))
                    continue;
                if (currentTerritoryReachable is null && !canFly && playerNodeId < _nodes.Length &&
                    !nav.WalkReachability.IsReachable(playerNode.TerritoryId, _nodes[playerNodeId], targetNode))
                    continue;

                float distance = Vector3.Distance(playerNode.Position, targetNode.Position);
                var travel = MappingNavigator.TravelCostModel.GroundTravelCost(
                    distance, playerNode.TerritoryId, canMount, canFly,
                    isInitialEdge: true);

                if (distance > MappingConfig.MaxWalkDistance)
                    continue;

                playerEdges.Add(new GraphEdge(
                    targetId, travel.Cost, TravelMode.Walk, targetNode.Type,
                    string.Empty, null, distance, travel.Mode));
            }
        }

        foreach (var edge in GetTeleportEdges(nav, walkProv, playerNode))
        {
            var territory = _nodes[edge.ToNodeId].TerritoryId;
            if (nav.CurrentHopsToGoal.ContainsKey(territory) || territory == nav.CurrentGoal?.TerritoryId)
                playerEdges.Add(edge);
        }

        if (GetReturnEdge(nav, walkProv, playerNode) is { } home)
            playerEdges.Add(home);
    }

    private GraphEdge? GetReturnEdge(MappingNavigator nav, WalkProvider walkProv, TerritoryNode origin)
    {
        if (!MappingConfig.UseAetherytes || GlobalState.Current is not { ReturnActionId: not 0 } state ||
            nav.GetReturn(origin.TerritoryId) is not { } home || home.ActionId != state.ReturnActionId ||
            state.ExcludedWarp == (ulong)home.ActionId << 32 || IsAtTeleportArrival(origin, home.Arrival) ||
            !_nodeToId.TryGetValue(walkProv.GetAnchorInstance(home.Arrival), out var arrivalId))
            return null;

        var action = home.ActionId.ToString();
        if (state.FlightChecks?.LocalTeleportChecks.TryGetValue((action, origin.TerritoryId, origin.Position), out var skip) == true && skip)
            return null;
        return new GraphEdge(arrivalId, MappingNavigator.TravelCostModel.ReturnFixedCost, TravelMode.Return, NodeType.PopRange, action);
    }

    private IEnumerable<GraphEdge> GetTeleportEdges(MappingNavigator nav, WalkProvider walkProv, TerritoryNode? origin = null)
    {
        if (!MappingConfig.UseAetherytes || GlobalState.Current is not { TeleportUnlocked: true, TeleportBlocked: false } state)
            yield break;

        foreach (var aetheryte in nav.GetMainAetherytes().Values)
        {
            if (MappingConfig.ExcludedAetheryteIds.Contains(aetheryte.Id)) continue;
            if (!aetheryte.IsAetheryte || !aetheryte.IsAttuned) continue;
            if (!aetheryte.TryGetGilCost(out var gilCost)) continue;
            if (gilCost > (ulong)Math.Max(0L, state.Gil - Math.Max(0, MappingConfig.MinimumGilReserve))) continue;
            if (aetheryte.PopRange?.Location == null) continue;
            if (!nav.GetPopRanges().TryGetValue(aetheryte.PopRange.Id, out var pop)) continue;

            var popNode = new TerritoryNode
            {
                TerritoryId = pop.Location!.TerritoryId,
                Position = pop.Location.Position3D,
                Type = NodeType.PopRange
            };
            var canonicalPop = walkProv.GetAnchorInstance(popNode);
            if (!_nodeToId.TryGetValue(canonicalPop, out int popNodeId)) continue;

            var crystalId = aetheryte.Id.ToString();
            if (origin is { } localStart && localStart.TerritoryId == popNode.TerritoryId &&
                state.FlightChecks?.LocalTeleportChecks.TryGetValue(
                    (crystalId, localStart.TerritoryId, localStart.Position), out var skipTeleport) == true && skipTeleport)
                continue;
            if (origin is { } start && (IsAtTeleportArrival(start, popNode) ||
                IsAtTeleportArrival(start, new TerritoryNode
                {
                    TerritoryId = aetheryte.Location.TerritoryId,
                    Position = aetheryte.Location.Position3D,
                }))) continue;

            yield return new GraphEdge(popNodeId, MappingNavigator.TravelCostModel.TeleportFixedCost,
                TravelMode.Teleport, NodeType.PopRange, crystalId, aetheryte.AvailabilityCheck,
                gilCost: gilCost);
        }
    }

    internal static bool IsAtTeleportArrival(TerritoryNode start, TerritoryNode arrival)
    {
        var offset = start.Position - arrival.Position;
        return start.TerritoryId == arrival.TerritoryId && MathF.Abs(offset.Y) <= 1.5f &&
               offset.X * offset.X + offset.Z * offset.Z <= 16f;
    }

    private GraphEdge? ScoreWalkEdge(GraphEdge edge, int fromId, TerritoryNode from, TerritoryNode to,
        MappingNavigator nav, bool initial, float sprintAge, bool locallyReachable, float? directWalkLength = null, bool syntheticGoal = false)
    {
        if (edge.Mode != TravelMode.Walk) return edge;
        var straight = edge.Distance;
        var legacy = edge.LegacyWalkDistance ?? straight;
        var state = GlobalState.Current;
        var distance = legacy;
        var canFly = directWalkLength is null && nav.CanFly(to.TerritoryId, fromCurrentPosition: initial) && MappingConfig.UseMount;
        var canMount = nav.CanMount(to.TerritoryId, fromCurrentPosition: initial);
        bool blockedOnFoot = _blockedWalkEdges.Contains((fromId, edge.ToNodeId)) && !locallyReachable;

        if (edge.AllowRemoteWalk && state?.FlightChecks is { } checks && from.TerritoryId != state.CurrentTerritory &&
            FlightRouteChecks.CanProbeWalk(from, to))
        {
            bool measured;
            var leg = checks.WalkLeg(from, to);
            (distance, measured) = checks.WalkDistance(leg, state.CurrentTerritory, straight, legacy);
            bool hasFlight = checks.RemoteFlights.TryGetValue(leg, out var flightDistance);
            if (measured || checks.RemoteWalkBounds.ContainsKey(leg) || hasFlight)
            {
                var walk = MappingNavigator.TravelCostModel.GroundTravelCost(distance, to.TerritoryId, canMount, false, initial, sprintAge);
                if (!hasFlight)
                    flightDistance = checks.CoveredStarts.Contains(leg) && float.IsFinite(distance) ? distance : straight;
                var flight = MappingNavigator.TravelCostModel.FlightTravelCost(flightDistance, initial);
                if (canFly && canMount && (straight >= MappingConfig.MinMountDistance || state.IsMounted) &&
                    (distance > MappingConfig.MaxWalkDistance || flight < walk.Cost))
                    return edge.WithGroundTravel(flight, GroundMovementMode.Flight);
                return syntheticGoal && !measured || distance <= MappingConfig.MaxWalkDistance
                    ? edge.WithGroundTravel(walk.Cost, walk.Mode) : null;
            }
        }

        if (float.IsPositiveInfinity(distance) && canFly && canMount && straight <= MappingConfig.MaxWalkDistance)
            return edge.WithGroundTravel(MappingNavigator.TravelCostModel.FlightTravelCost(straight, initial), GroundMovementMode.Flight);
        if (!syntheticGoal && distance > MappingConfig.MaxWalkDistance) return null;
        if (blockedOnFoot)
        {
            if (!canFly || distance < MappingConfig.MinMountDistance && state?.IsMounted != true) return null;
            return edge.WithGroundTravel(MappingNavigator.TravelCostModel.FlightTravelCost(distance, initial), GroundMovementMode.Flight);
        }
        if (initial && !syntheticGoal && state?.FlightChecks?.WarpCrossings.TryGetValue(
                new(from.TerritoryId, from.Position, to.Position), out var crossing) == true && crossing.HasValue)
            directWalkLength = crossing;
        if (directWalkLength is >= 0 and < float.PositiveInfinity)
            distance = directWalkLength.Value;
        if (distance == 0f) return edge;
        var travel = MappingNavigator.TravelCostModel.GroundTravelCost(distance, to.TerritoryId, canMount, canFly, initial, sprintAge);
        if (initial && !syntheticGoal && travel.Mode != GroundMovementMode.Flight &&
            state?.FlightChecks?.StartWalkLengths?.TryGetValue((edge.ToNodeId, from.Position), out var walked) == true &&
            float.IsFinite(walked) && walked > distance)
            travel = MappingNavigator.TravelCostModel.GroundTravelCost(walked, to.TerritoryId, canMount, canFly: false, initial, sprintAge);
        return edge.WithGroundTravel(travel.Cost, travel.Mode);
    }

    private static GraphEdge? ApplyFlightCheck(GraphEdge edge, TerritoryNode from, TerritoryNode to,
        MappingNavigator nav, bool isInitialEdge, float sprintAge)
    {
        var checks = GlobalState.Current?.FlightChecks;
        if (checks is null)
            return edge;
        var leg = new FlightLeg(from.TerritoryId, from.Position, to.Position);
        if (edge.GroundMovement == GroundMovementMode.Flight && checks.Landings.TryGetValue(leg, out var landing))
            return edge.WithGroundTravel(MappingNavigator.TravelCostModel.FlightTravelCost(landing.FlightLength, isInitialEdge) +
                landing.GroundTravel(leg.TerritoryId).Cost, GroundMovementMode.Flight);
        if (edge.GroundMovement == GroundMovementMode.Flight && checks.TryGroundAlternative(leg, out var groundLength))
        {
            if (groundLength is not { } length)
                return null;
            var travel = MappingNavigator.TravelCostModel.GroundTravelCost(length, to.TerritoryId,
                nav.CanMount(to.TerritoryId, fromCurrentPosition: isInitialEdge), canFly: false, isInitialEdge: isInitialEdge, sprintAge);
            edge = edge.WithGroundTravel(travel.Cost, travel.Mode);
        }

        if (edge.GroundMovement == GroundMovementMode.Flight && checks.FlightLengths.TryGetValue(leg, out var lengthFlown))
            return edge.WithGroundTravel(MappingNavigator.TravelCostModel.FlightTravelCost(lengthFlown, isInitialEdge), GroundMovementMode.Flight);

        if (edge.GroundMovement == GroundMovementMode.GroundMount && checks.FootAlternatives.TryGetValue(leg, out var footLength))
        {
            var foot = MappingNavigator.TravelCostModel.FootTravelCost(footLength, sprintAge);
            edge = edge.WithGroundTravel(foot.Cost, foot.Mode);
        }
        else if (edge.GroundMovement == GroundMovementMode.GroundMount && checks.Transfers.TryGetValue(leg, out var paths))
        {
            var choice = MappingNavigator.TravelCostModel.TransferTravelCost(paths, leg.TerritoryId, isInitialEdge, sprintAge);
            edge = edge.WithGroundTravel(choice.Cost, choice.Mode) with { RideAround = choice.RideAround };
        }
        return edge;
    }

    private void InjectGoalEdges(
        int goalId,
        TerritoryNode goal,
        MappingNavigator nav,
        HashSet<int>? allowedSources,
        bool? directlyReachableFromStart)
    {
        bool canMount = nav.CanMount(goal.TerritoryId);
        bool canFly = nav.CanFly(goal.TerritoryId) && MappingConfig.UseMount;

        _pendingGoalId = goalId;
        _pendingGoalNode = goal;
        _pendingGoalCanFly = canFly;
        _pendingGoalCanMount = canMount;
        _pendingGoalAllowedSources = allowedSources;
        _pendingGoalDirectlyReachableFromStart = directlyReachableFromStart;
    }

    private int _pendingGoalId = -1;
    private TerritoryNode _pendingGoalNode;
    private bool _pendingGoalCanFly;
    private bool _pendingGoalCanMount;
    private HashSet<int>? _pendingGoalAllowedSources;
    private bool? _pendingGoalDirectlyReachableFromStart;

    private GraphEdge? GetSyntheticGoalEdge(
        int fromNodeId, TerritoryNode fromNode, int startId)
    {
        if (_pendingGoalId < 0) return null;
        if (!TerritoryAccess.AreEquivalent(fromNode.TerritoryId, _pendingGoalNode.TerritoryId)) return null;
        if (fromNodeId == _pendingGoalId) return null;
        if (!CanWalkFrom(fromNode.Type) && fromNodeId != startId) return null;
        if (fromNodeId == startId && _pendingGoalDirectlyReachableFromStart == false) return null;
        if (_pendingGoalAllowedSources != null && fromNodeId != startId && !_pendingGoalAllowedSources.Contains(fromNodeId)) return null;

        float distance = Vector3.Distance(fromNode.Position, _pendingGoalNode.Position);
        var travel = MappingNavigator.TravelCostModel.GroundTravelCost(
            distance,
            _pendingGoalNode.TerritoryId,
            _pendingGoalCanMount,
            _pendingGoalCanFly,
            isInitialEdge: fromNodeId == startId);

        return new GraphEdge(
            _pendingGoalId, travel.Cost, TravelMode.Walk, NodeType.Undefined,
            string.Empty, null, distance, travel.Mode);
    }

}
