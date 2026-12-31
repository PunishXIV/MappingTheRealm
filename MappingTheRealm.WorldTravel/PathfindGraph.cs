using System.Diagnostics;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal partial class PathfindGraph
{
    internal readonly struct GraphEdge(
        int toNodeId,
        float cost,
        TravelMode mode,
        NodeType destType,
        string metadataId,
        Func<bool>? isAvailable = null,
        float distance = 0,
        GroundMovementMode groundMovement = GroundMovementMode.Foot,
        ulong gilCost = 0,
        float? legacyWalkDistance = null,
        bool allowRemoteWalk = true)
    {
        public readonly int ToNodeId = toNodeId;
        public readonly float Cost = cost;
        public readonly float Distance = distance;
        public readonly TravelMode Mode = mode;
        public readonly NodeType DestType = destType;
        public readonly string MetadataId = metadataId;
        public readonly Func<bool>? IsAvailable = isAvailable;
        public readonly GroundMovementMode GroundMovement = groundMovement;
        public readonly ulong GilCost = gilCost;
        public readonly float? LegacyWalkDistance = legacyWalkDistance;
        internal bool RideAround { get; init; }
        public readonly bool AllowRemoteWalk = allowRemoteWalk;

        public GraphEdge WithGroundTravel(float cost, GroundMovementMode movement) =>
            new(ToNodeId, cost, Mode, DestType, MetadataId, IsAvailable, Distance, movement, GilCost,
                LegacyWalkDistance, AllowRemoteWalk);

        public bool IsLegacyWalkExcluded => Mode == TravelMode.Walk &&
            (LegacyWalkDistance ?? Distance) > MappingConfig.MaxWalkDistance;
    }

    private TerritoryNode[] _nodes = Array.Empty<TerritoryNode>();
    private List<GraphEdge>[] _adjacency = Array.Empty<List<GraphEdge>>();
    private Dictionary<TerritoryNode, int> _nodeToId = new();
    private Dictionary<uint, List<int>> _nodesByTerritory = new();
    private readonly HashSet<(int From, int To)> _blockedWalkEdges = new();
    private HashSet<int> _aethernetArrivals = [];
    internal bool IsAethernetArrival(int nodeId) => _aethernetArrivals.Contains(nodeId);
    internal int BlockedWalkEdgeCount(uint territory) => _blockedWalkEdges.Count(edge => _nodes[edge.From].TerritoryId == territory);
    public int NodeCount => _nodes.Length;
    public int EdgeCount { get; private set; }

    internal static bool CanWalkFrom(NodeType type) =>
        type is NodeType.PopRange or NodeType.WksAethernet or NodeType.OccultAethernet or NodeType.BozjaAethernet or NodeType.EurekaAethernet or NodeType.ChocoboPorter;

    private static bool IsPorterApproach(GraphEdge edge) =>
        edge.DestType == NodeType.ChocoboPorter && edge.Mode != TravelMode.ChocoboPorter;

    private static bool CanTraversePorterEdge(GraphEdge edge, bool awaitingPorterRide) =>
        edge.Mode == TravelMode.ChocoboPorter
            ? MappingConfig.UseChocoboPorter
            : !awaitingPorterRide && (MappingConfig.UseChocoboPorter || !IsPorterApproach(edge));

    public void Build(MappingNavigator nav)
    {
        var sw = Stopwatch.StartNew();
        var walkProv = nav.MovementProviders.OfType<WalkProvider>().First();

        _nodeToId.Clear();
        _blockedWalkEdges.Clear();
        var nodeList = new List<TerritoryNode>();
        _nodesByTerritory = new Dictionary<uint, List<int>>();

        foreach (var (territoryId, anchors) in walkProv.WorldAnchors)
        {
            if (territoryId == 0) continue;

            foreach (var rawNode in anchors)
            {
                var canonical = walkProv.GetAnchorInstance(rawNode);
                if (_nodeToId.ContainsKey(canonical)) continue;

                int id = nodeList.Count;
                _nodeToId[canonical] = id;
                nodeList.Add(canonical);

                if (!_nodesByTerritory.TryGetValue(canonical.TerritoryId, out var tList))
                {
                    tList = new List<int>();
                    _nodesByTerritory[canonical.TerritoryId] = tList;
                }
                tList.Add(id);
            }
        }

        _nodes = nodeList.ToArray();
        _adjacency = new List<GraphEdge>[_nodes.Length];
        for (int i = 0; i < _adjacency.Length; i++)
            _adjacency[i] = new List<GraphEdge>(8);

        var aethernetByGroup = new Dictionary<uint, List<(int nodeId, Aetheryte crystal)>>();

        foreach (var crystal in nav.GetAetherytes().Values.Where(a => a.AethernetGroup != 0))
        {
            if (crystal.TargetOnly)
            {
                if (crystal.PopRange?.Location == null) continue;

                var popNode = new TerritoryNode
                {
                    TerritoryId = crystal.PopRange.Location.TerritoryId,
                    Position = crystal.PopRange.Location.Position3D,
                    Type = NodeType.PopRange
                };
                var canonicalTarget = walkProv.GetAnchorInstance(popNode);
                if (!_nodeToId.TryGetValue(canonicalTarget, out int nodeIdTarget)) continue;

                if (!aethernetByGroup.TryGetValue(crystal.AethernetGroup, out var groupListTarget))
                {
                    groupListTarget = new List<(int, Aetheryte)>();
                    aethernetByGroup[crystal.AethernetGroup] = groupListTarget;
                }
                groupListTarget.Add((nodeIdTarget, crystal));
                continue;
            }

            var crystalNode = new TerritoryNode
            {
                TerritoryId = crystal.Location.TerritoryId,
                Position = crystal.Location.Position3D,
                Type = NodeType.Aethernet
            };
            var canonical = walkProv.GetAnchorInstance(crystalNode);
            if (!_nodeToId.TryGetValue(canonical, out int nodeId)) continue;

            if (!aethernetByGroup.TryGetValue(crystal.AethernetGroup, out var groupList))
            {
                groupList = new List<(int, Aetheryte)>();
                aethernetByGroup[crystal.AethernetGroup] = groupList;
            }
            groupList.Add((nodeId, crystal));
        }

        var warpEdges = BuildWarpLookup(nav, walkProv);
        var exitEdges = BuildExitRangeLookup(nav, walkProv);
        var porterEdges = BuildChocoboPorterLookup(nav, walkProv);
        var portalEdges = BuildPortalObjLookup(nav, walkProv);
        var moonTravelProvider = nav.MovementProviders.OfType<MoonTravelProvider>().First();
        var rideProvider = nav.MovementProviders.OfType<EventPathMoveProvider>().First();
        var reachabilityData = nav.WalkReachability;
        EdgeCount = 0;

        BuildWalkEdges(nav, walkProv, reachabilityData);
        BuildAethernetEdges(aethernetByGroup, walkProv);
        BuildWksAethernetEdges(nav, walkProv);
        BuildInstanceAethernetEdges(nav.OccultAethernetShards, walkProv);
        BuildInstanceAethernetEdges(nav.BozjaAethernetShards, walkProv);
        BuildInstanceAethernetEdges(nav.EurekaAethernetShards, walkProv);
        BuildFirmamentAethernetEdges(nav, walkProv);
        _aethernetArrivals = _adjacency.SelectMany(edges => edges)
            .Where(edge => edge.Mode == TravelMode.Aethernet).Select(edge => edge.ToNodeId).ToHashSet();
        BuildFirmamentEntryWarp(nav, walkProv);

        foreach (var (sourceNodeId, edges) in warpEdges)
        {
            foreach (var (targetNodeId, warpId, ownerId, ownerType, gilCost, availCheck) in edges)
            {
                var cost = _nodes[sourceNodeId].TerritoryId == _nodes[targetNodeId].TerritoryId
                    ? MappingNavigator.TravelCostModel.LocalWarpFixedCost : MappingNavigator.TravelCostModel.WarpNpcFixedCost;
                _adjacency[sourceNodeId].Add(new GraphEdge(
                    targetNodeId, cost,
                    TravelMode.Warp, NodeType.PopRange,
                    $"{warpId}:{ownerId}:{ownerType}", availCheck,
                    gilCost: gilCost));
                EdgeCount++;
            }
        }

        foreach (var (sourceNodeId, edges) in exitEdges)
        {
            foreach (var (targetNodeId, exitId, availCheck) in edges)
            {
                _adjacency[sourceNodeId].Add(new GraphEdge(
                    targetNodeId, MappingNavigator.TravelCostModel.ZoneTransitionFixedCost,
                    TravelMode.ExitRange, NodeType.PopRange,
                    exitId.ToString(), availCheck));
                EdgeCount++;
            }
        }

        foreach (var (sourceNodeId, edges) in porterEdges)
        {
            foreach (var (targetNodeId, sourceId, sourceStandId, targetStandId, rideCost, fare, availCheck) in edges)
            {
                _adjacency[sourceNodeId].Add(new GraphEdge(
                    targetNodeId, rideCost, TravelMode.ChocoboPorter,
                    NodeType.ChocoboPorter, $"{sourceId}:{sourceStandId}:{targetStandId}", availCheck,
                    gilCost: fare));
                EdgeCount++;
            }
        }

        foreach (var (sourceNodeId, edges) in portalEdges)
        {
            foreach (var (targetNodeId, portalId, avail) in edges)
            {
                _adjacency[sourceNodeId].Add(new GraphEdge(
                    targetNodeId,
                    MappingNavigator.TravelCostModel.ZoneTransitionFixedCost,
                    TravelMode.Portal,
                    NodeType.PopRange,
                    portalId.ToString(),
                    avail));
                EdgeCount++;
            }
        }

        foreach (var route in moonTravelProvider.Routes)
        {
            var source = walkProv.GetAnchorInstance(route.Source);
            var destination = walkProv.GetAnchorInstance(route.Destination);
            if (!_nodeToId.TryGetValue(source, out var sourceId) ||
                !_nodeToId.TryGetValue(destination, out var destinationId))
                continue;

            _adjacency[sourceId].Add(new GraphEdge(
                destinationId,
                MappingNavigator.TravelCostModel.ZoneTransitionFixedCost,
                TravelMode.MoonTravel,
                NodeType.PopRange,
                $"{route.NpcId}:{route.PlanetId}",
                () => GlobalState.Current?.ExcludedWarp != ((ulong)uint.MaxValue << 32 | route.NpcId)));
            EdgeCount++;
        }

        foreach (var route in rideProvider.Routes)
        {
            var source = walkProv.GetAnchorInstance(route.Source);
            var destination = walkProv.GetAnchorInstance(route.Destination);
            if (!_nodeToId.TryGetValue(source, out var sourceId) ||
                !_nodeToId.TryGetValue(destination, out var destinationId)) continue;
            var questId = route.RequiredQuestId;
            _adjacency[sourceId].Add(new GraphEdge(destinationId,
                15f + route.RideDistance / route.Speed, TravelMode.EventPathMove,
                NodeType.PopRange, $"{route.Id}:{route.NpcId}",
                questId == 0 ? null : () => GlobalState.Current is { } state &&
                    (state.CompletedQuestIds.Contains(questId) || state.AcceptedQuestIds.Contains(questId))));
            EdgeCount++;
        }

        sw.Stop();
        Console.Error.WriteLine(
            $"[PathfindGraph] Built: {_nodes.Length} nodes, {EdgeCount} edges in {sw.ElapsedMilliseconds}ms");
    }

    internal HashSet<uint> GetTravelDestinations(MappingNavigator nav, uint currentTerritory)
    {
        var destinations = new HashSet<uint>();
        var pending = new Queue<(int NodeId, bool AwaitingPorterRide)>();
        var visited = new bool[_nodes.Length];
        var approachedPorters = new HashSet<int>();
        var walk = nav.MovementProviders.OfType<WalkProvider>().First();

        bool WasVisited(int nodeId, bool awaitingPorterRide) =>
            awaitingPorterRide ? approachedPorters.Contains(nodeId) : visited[nodeId];

        void Visit(int nodeId, bool awaitingPorterRide)
        {
            if (WasVisited(nodeId, awaitingPorterRide)) return;
            if (awaitingPorterRide) approachedPorters.Add(nodeId);
            else visited[nodeId] = true;
            pending.Enqueue((nodeId, awaitingPorterRide));
        }

        void Follow(uint from, GraphEdge edge, bool awaitingPorterRide)
        {
            var approachesPorter = IsPorterApproach(edge);
            if (WasVisited(edge.ToNodeId, approachesPorter) ||
                edge.Mode == TravelMode.Portal ||
                (edge.Mode == TravelMode.Warp && !MappingConfig.UseWarps) ||
                (edge.Mode == TravelMode.Aethernet && !MappingConfig.UseAethernet) ||
                !CanTraversePorterEdge(edge, awaitingPorterRide))
                return;

            var target = _nodes[edge.ToNodeId];
            if (edge.IsLegacyWalkExcluded &&
                !(from == target.TerritoryId && edge.Distance <= MappingConfig.MaxWalkDistance &&
                  nav.CanMount(from) && nav.CanFly(from)) && (from == currentTerritory || from != target.TerritoryId ||
                !edge.AllowRemoteWalk || edge.Distance > MappingConfig.MaxWalkDistance))
                return;
            if (!nav.CanEnterTerritory(from, target.TerritoryId, 0, edge.Mode) ||
                edge.IsAvailable?.Invoke() == false)
                return;

            if ((target.Type == NodeType.PopRange || edge.Mode == TravelMode.ChocoboPorter) &&
                nav.CanEnterTerritory(0, target.TerritoryId, 0, TravelMode.Walk))
                destinations.Add(target.TerritoryId);
            Visit(edge.ToNodeId, approachesPorter);
        }

        if (nav.CanEnterTerritory(0, currentTerritory, 0, TravelMode.Walk))
            destinations.Add(currentTerritory);
        if (_nodesByTerritory.TryGetValue(currentTerritory, out var anchors))
            foreach (var nodeId in anchors)
            {
                bool isPorter = _nodes[nodeId].Type == NodeType.ChocoboPorter;
                if (!isPorter || MappingConfig.UseChocoboPorter)
                    Visit(nodeId, isPorter);
            }
        foreach (var edge in GetTeleportEdges(nav, walk))
            Follow(currentTerritory, edge, false);

        while (pending.TryDequeue(out var visit))
            foreach (var edge in _adjacency[visit.NodeId])
                Follow(_nodes[visit.NodeId].TerritoryId, edge, visit.AwaitingPorterRide);

        return destinations;
    }

    internal bool TrySwitchWarpOwner(PathStep step, uint missing, Func<uint, bool> inRange)
    {
        if (step.Mode != TravelMode.Warp || !_nodeToId.TryGetValue(step.From, out var from) ||
            !_nodeToId.TryGetValue(step.To, out var to)) return false;
        var original = step.MetadataId.Split(':');
        if (original.Length != 3 || original[2] != "npc" || !uint.TryParse(original[1], out var owner) || owner != missing)
            return false;
        foreach (var edge in _adjacency[from])
        {
            if (edge.Mode != TravelMode.Warp || edge.ToNodeId != to || edge.GilCost != step.GilCost) continue;
            var parts = edge.MetadataId.Split(':');
            if (parts.Length != 3 || parts[2] != "npc" || !uint.TryParse(parts[1], out var alternate) ||
                alternate == missing || GlobalState.Current?.VisibleWarpOwnerIds.Contains(alternate) != true ||
                edge.IsAvailable?.Invoke() == false || !inRange(alternate)) continue;
            step.MetadataId = edge.MetadataId;
            step.IsAvailable = edge.IsAvailable;
            step.Cost = edge.Cost;
            return true;
        }
        return false;
    }

    public (int NodeId, TerritoryNode Node, NodeType Type)[] GetNodesInTerritory(uint territoryId)
    {
        if (!_nodesByTerritory.TryGetValue(territoryId, out var ids))
            return Array.Empty<(int, TerritoryNode, NodeType)>();

        var result = new (int, TerritoryNode, NodeType)[ids.Count];
        for (int i = 0; i < ids.Count; i++)
            result[i] = (ids[i], _nodes[ids[i]], _nodes[ids[i]].Type);
        return result;
    }

}
