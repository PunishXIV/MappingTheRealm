using System.Numerics;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal partial class PathfindGraph
{
    private void BuildWalkEdges(MappingNavigator nav, WalkProvider walkProv, WalkReachabilityData? reachabilityData)
    {
        var rideRoutes = nav.MovementProviders.OfType<EventPathMoveProvider>().SelectMany(provider => provider.Routes).ToArray();
        var rideArrivals = rideRoutes.Select(route => walkProv.GetAnchorInstance(route.Destination)).ToHashSet();
        var rideSources = rideRoutes.Select(route => walkProv.GetAnchorInstance(route.Source)).ToHashSet();
        foreach (var (territoryId, anchors) in walkProv.WorldAnchors)
        {
            if (territoryId == 0 || anchors.Count < 2) continue;

            bool useSavedPairs = reachabilityData?.HasOverride(territoryId) == true;

            var walkSources = new List<(int id, TerritoryNode node)>();
            var destinations = new List<(int id, TerritoryNode node)>();

            foreach (var rawNode in anchors)
            {
                var canonical = walkProv.GetAnchorInstance(rawNode);
                if (!_nodeToId.TryGetValue(canonical, out int nodeId)) continue;

                if (CanWalkFrom(canonical.Type))
                    walkSources.Add((nodeId, canonical));
                if (canonical.Type != NodeType.PopRange)
                    destinations.Add((nodeId, canonical));
            }

            foreach (var (fromId, fromNode) in walkSources)
            {
                foreach (var (toId, toNode) in destinations)
                {
                    if (fromId == toId) continue;
                    if (toNode.Type == NodeType.Warp)
                    {
                        if (nav.GetWarps().TryGetValue(toNode.MetadataId, out var warp) && warp.WarpLogicRowId == 2)
                            continue;
                    }

                    float? measuredDistance = reachabilityData?.GetDistance(territoryId, fromNode, toNode);
                    float distance = Vector3.Distance(fromNode.Position, toNode.Position);

                    bool rideEndpoint = rideArrivals.Contains(fromNode) || rideSources.Contains(toNode);
                    bool excluded = reachabilityData?.IsCollected(territoryId) == true &&
                        !reachabilityData.IsReachable(territoryId, fromNode, toNode);
                    float? legacyDistance = excluded ? float.PositiveInfinity : measuredDistance;
                    bool legacyIncluded = (legacyDistance ?? distance) <= MappingConfig.MaxWalkDistance;
                    if (!legacyIncluded && distance > MappingConfig.MaxWalkDistance) continue;
                    if (measuredDistance is null && rideEndpoint && legacyIncluded)
                        _blockedWalkEdges.Add((fromId, toId));

                    _adjacency[fromId].Add(new GraphEdge(toId, MappingNavigator.TravelCostModel.WalkCost(distance),
                        TravelMode.Walk, toNode.Type, string.Empty, distance: distance, legacyWalkDistance: legacyDistance,
                        allowRemoteWalk: !rideEndpoint && !useSavedPairs));
                    EdgeCount++;
                }
            }
        }
    }

    private void BuildWksAethernetEdges(MappingNavigator nav, WalkProvider walkProv)
    {
        var entries = new List<(int NodeId, WksAetheryte Aetheryte, WksAetheryteInstance Instance)>();
        foreach (var aetheryte in nav.GetWksAetherytes().Values)
        foreach (var instance in aetheryte.Instances)
        {
            var node = walkProv.GetAnchorInstance(new TerritoryNode
            {
                TerritoryId = aetheryte.TerritoryId,
                Position = instance.Location.Position3D,
                Type = NodeType.WksAethernet,
                MetadataId = instance.BaseId,
            });
            if (_nodeToId.TryGetValue(node, out var nodeId))
                entries.Add((nodeId, aetheryte, instance));
        }

        foreach (var source in entries)
        foreach (var target in entries)
        {
            if (source.Aetheryte.TerritoryId != target.Aetheryte.TerritoryId ||
                source.Aetheryte.Id == target.Aetheryte.Id)
                continue;

            var sourceInstance = source.Instance;
            var targetInstance = target.Instance;
            var availability = new WksAethernetAvailability(source.Aetheryte, sourceInstance, target.Aetheryte, targetInstance);
            _adjacency[source.NodeId].Add(new GraphEdge(
                target.NodeId,
                MappingNavigator.TravelCostModel.AethernetFixedCost,
                TravelMode.Aethernet,
                NodeType.WksAethernet,
                $"{sourceInstance.BaseId}:{target.Aetheryte.TeleportIndex}:wks",
                availability.IsAvailable));
            EdgeCount++;
        }
    }

    private void BuildOccultAethernetEdges(MappingNavigator nav, WalkProvider walkProv)
    {
        var shards = nav.OccultAethernetShards
            .Select(shard => (Shard: shard, Node: walkProv.GetAnchorInstance(shard.Node)))
            .Where(entry => _nodeToId.ContainsKey(entry.Node)).ToArray();
        foreach (var (source, sourceNode) in shards)
        foreach (var (target, targetNode) in shards)
        {
            if (sourceNode.TerritoryId != targetNode.TerritoryId || source.PlaceNameId == target.PlaceNameId)
                continue;

            _adjacency[_nodeToId[sourceNode]].Add(new GraphEdge(
                _nodeToId[targetNode], MappingNavigator.TravelCostModel.AethernetFixedCost,
                TravelMode.Aethernet, NodeType.OccultAethernet,
                $"{source.Node.MetadataId}:{target.PlaceNameId}:occult",
                () => GlobalState.Current is { } state && source.IsAttuned(state) && target.IsAttuned(state) &&
                    state.ExcludedWarp != ((ulong)uint.MaxValue << 32 | source.Node.MetadataId)));
            EdgeCount++;
        }
    }

    // TODO: combine with above
    private void BuildBozjaAethernetEdges(MappingNavigator nav, WalkProvider walkProv)
    {
        var shards = nav.BozjaAethernetShards
            .Select(shard => (Shard: shard, Node: walkProv.GetAnchorInstance(shard.Node)))
            .Where(entry => _nodeToId.ContainsKey(entry.Node)).ToArray();
        foreach (var (source, sourceNode) in shards)
        foreach (var (target, targetNode) in shards)
        {
            if (sourceNode.TerritoryId != targetNode.TerritoryId || source.PlaceNameId == target.PlaceNameId)
                continue;

            _adjacency[_nodeToId[sourceNode]].Add(new GraphEdge(
                _nodeToId[targetNode], MappingNavigator.TravelCostModel.AethernetFixedCost,
                TravelMode.Aethernet, NodeType.BozjaAethernet,
                $"{source.Node.MetadataId}:{target.PlaceNameId}:bozja",
                () => GlobalState.Current is { } state && source.IsAttuned(state) && target.IsAttuned(state) &&
                    state.ExcludedWarp != ((ulong)uint.MaxValue << 32 | source.Node.MetadataId)));
            EdgeCount++;
        }
    }

    private void BuildFirmamentAethernetEdges(MappingNavigator nav, WalkProvider walkProv)
    {
        var destinations = nav.FirmamentShards.DistinctBy(shard => shard.PlaceNameId).ToArray();
        foreach (var shard in nav.FirmamentShards)
        {
            if (!_nodeToId.TryGetValue(walkProv.GetAnchorInstance(shard.Source), out var source))
                continue;
            foreach (var target in destinations)
            {
                if (shard.PlaceNameId == target.PlaceNameId ||
                    !_nodeToId.TryGetValue(walkProv.GetAnchorInstance(target.Arrival), out var arrival))
                    continue;
                _adjacency[source].Add(new GraphEdge(arrival, MappingNavigator.TravelCostModel.AethernetFixedCost,
                    TravelMode.Aethernet, NodeType.FirmamentAethernet, $"{shard.Source.MetadataId}:{target.PlaceNameId}:firmament",
                    () => GlobalState.Current?.ExcludedWarp != ((ulong)uint.MaxValue << 32 | shard.Source.MetadataId)));
                EdgeCount++;
            }
        }
    }

    private void BuildFirmamentEntryWarp(MappingNavigator nav, WalkProvider walkProv)
    {
        var sourceId = nav.FirmamentAetheryteId;
        const uint warpId = MappingNavigator.FirmamentCrystalWarpId;
        if (!nav.GetMainAetherytes().TryGetValue(sourceId, out var crystal) ||
            nav.FirmamentEntrance is not { PopRange.Location: { } arrival } warp)
            return;

        var sourceNode = walkProv.GetAnchorInstance(new TerritoryNode
        {
            TerritoryId = crystal.Location.TerritoryId, Position = crystal.Location.Position3D, Type = NodeType.Aetheryte
        });
        var arrivalNode = walkProv.GetAnchorInstance(new TerritoryNode
        {
            TerritoryId = arrival.TerritoryId, Position = arrival.Position3D, Type = NodeType.PopRange
        });
        if (!_nodeToId.TryGetValue(sourceNode, out var source) || !_nodeToId.TryGetValue(arrivalNode, out var target))
            return;

        _adjacency[source].Add(new GraphEdge(target, MappingNavigator.TravelCostModel.WarpNpcFixedCost,
            TravelMode.Warp, NodeType.PopRange, $"{warpId}:{sourceId}:aetheryte",
            () => crystal.IsAttuned && warp.IsUnlocked &&
                GlobalState.Current?.ExcludedWarp != ((ulong)warpId << 32 | sourceId)));
        EdgeCount++;
    }

    private void BuildAethernetEdges(
        Dictionary<uint, List<(int nodeId, Aetheryte crystal)>> aethernetByGroup,
        WalkProvider walkProv)
    {
        foreach (var crystals in aethernetByGroup.Values)
        {
            foreach (var (sourceNodeId, sourceCrystal) in crystals)
            {
                if (sourceCrystal.TargetOnly) continue;
                var sourceIsHousing = sourceCrystal.IsHousingAethernet;
                if (sourceCrystal.Id > 240 && !sourceIsHousing) continue;

                foreach (var (targetNodeId, targetCrystal) in crystals)
                {
                    if (targetNodeId == sourceNodeId) continue;
                    var targetIsHousing = targetCrystal.IsHousingAethernet;
                    if (sourceIsHousing != targetIsHousing) continue;

                    int arrivalNodeId = targetNodeId;

                    if (targetCrystal.PopRange?.Location != null)
                    {
                        var popNode = new TerritoryNode
                        {
                            TerritoryId = targetCrystal.PopRange.Location.TerritoryId,
                            Position = targetCrystal.PopRange.Location.Position3D,
                            Type = NodeType.PopRange
                        };
                        var canonicalPop = walkProv.GetAnchorInstance(popNode);
                        if (_nodeToId.TryGetValue(canonicalPop, out int resolvedId))
                            arrivalNodeId = resolvedId;
                    }

                    string metadataId = sourceIsHousing
                        ? $"{sourceCrystal.DataId}:{targetCrystal.SubIndex}:housing"
                        : $"{sourceCrystal.Id}:{targetCrystal.Id}:{(sourceCrystal.IsAetheryte ? "aetheryte" : "aethernet")}";

                    var src = sourceCrystal;
                    var tgt = targetCrystal;

                    _adjacency[sourceNodeId].Add(new GraphEdge(
                        arrivalNodeId, MappingNavigator.TravelCostModel.AethernetFixedCost,
                        TravelMode.Aethernet, NodeType.Aethernet,
                        metadataId, sourceIsHousing ? null : () => src.IsAttuned && tgt.IsAttuned &&
                            GlobalState.Current?.ExcludedWarp != ((ulong)uint.MaxValue << 32 | src.Id)));
                    EdgeCount++;
                }
            }
        }
    }

    private Dictionary<int, List<(int targetNodeId, uint warpId, uint ownerId, string ownerType, uint gilCost, Func<bool>? availCheck)>>
        BuildWarpLookup(MappingNavigator nav, WalkProvider walkProv)
    {
        var result = new Dictionary<int, List<(int, uint, uint, string, uint, Func<bool>?)>>();

        foreach (var warp in nav.GetWarps().Values)
        {
            if (warp.Instances.Count == 0 || warp.PopRange == null) continue;
            if (warp.WarpLogicRowId == 2) continue;

            foreach (var sourceLocation in warp.Instances)
            {
                var rawSource = new TerritoryNode
                {
                    TerritoryId = sourceLocation.Location.TerritoryId,
                    Position = sourceLocation.Location.Position3D
                };
                var sourceNode = walkProv.GetAnchorInstance(rawSource);
                if (!_nodeToId.TryGetValue(sourceNode, out int sourceId)) continue;

                var rawTarget = new TerritoryNode
                {
                    TerritoryId = warp.PopRange.Location!.TerritoryId,
                    Position = warp.PopRange.Location.Position3D
                };
                var targetNode = walkProv.GetAnchorInstance(rawTarget);
                if (!_nodeToId.TryGetValue(targetNode, out int targetId)) continue;

                uint ownerId = 0;
                string ownerType = string.Empty;

                var owningNpc = nav.GetWarpNpcs().GetValueOrDefault(sourceLocation.OwnerId);
                if (sourceLocation.OwnerType != "npc" || owningNpc?.Warps.Contains(warp) != true)
                    owningNpc = nav.GetWarpNpcs().Values.FirstOrDefault(n => n.Warps.Any(w => w.Id == warp.Id)
                        && n.Location.Any(l => l.TerritoryId == sourceLocation.Location.TerritoryId
                            && Vector3.Distance(l.Position3D, sourceLocation.Location.Position3D) < 0.5f));
                if (owningNpc != null)
                {
                    ownerId = owningNpc.Id;
                    ownerType = "npc";
                }
                else
                {
                    var owningObj = nav.GetWarpObjs().GetValueOrDefault(sourceLocation.OwnerId);
                    if (sourceLocation.OwnerType != "obj" || owningObj?.Warps.Contains(warp) != true)
                        owningObj = nav.GetWarpObjs().Values
                            .FirstOrDefault(o => o.Warps.Any(w => w.Id == warp.Id)
                                && o.Location != null
                                && o.Location.TerritoryId == sourceLocation.Location.TerritoryId
                                && Vector3.Distance(o.Location.Position3D, sourceLocation.Location.Position3D) < 0.5f);
                    if (owningObj != null)
                    {
                        ownerId = owningObj.Id;
                        ownerType = "obj";
                    }
                }

                if (ownerId == 0) continue;

                if (!result.TryGetValue(sourceId, out var list))
                {
                    list = [];
                    result[sourceId] = list;
                }

                var capturedWarp = warp;
                list.Add((targetId, warp.Id, ownerId, ownerType, warp.GilCost,
                    () => sourceLocation.IsAvailable(capturedWarp.Id) && capturedWarp.AvailabilityCheck()));
            }
        }

        return result;
    }

    private Dictionary<int, List<(int targetNodeId, uint exitId, Func<bool>? availCheck)>>
        BuildExitRangeLookup(MappingNavigator nav, WalkProvider walkProv)
    {
        var result = new Dictionary<int, List<(int, uint, Func<bool>?)>>();

        foreach (var territory in nav.GetTerritories().Values)
        {
            foreach (var exit in territory.ExitRanges)
            {
                if (!nav.GetPopRanges().TryGetValue(exit.Value.PopRange!.Id, out var pop)) continue;

                var exitNode = new TerritoryNode { TerritoryId = territory.Id, Position = exit.Value.Position };
                var canonicalExit = walkProv.GetAnchorInstance(exitNode);
                if (!_nodeToId.TryGetValue(canonicalExit, out int exitId)) continue;

                var popNode = new TerritoryNode
                {
                    TerritoryId = pop.Location!.TerritoryId,
                    Position = pop.Location.Position3D
                };
                var canonicalPop = walkProv.GetAnchorInstance(popNode);
                if (!_nodeToId.TryGetValue(canonicalPop, out int popId)) continue;

                if (!result.TryGetValue(exitId, out var list))
                {
                    list = new List<(int, uint, Func<bool>?)>();
                    result[exitId] = list;
                }
                var exitAvailable = exit.Value.AvailabilityCheck;
                list.Add((popId, exit.Key, () => GlobalState.Current?.ExcludedWarp != exit.Key &&
                    GlobalState.Current?.ExcludedWarp != ((ulong)pop.Id << 32) &&
                    (exitAvailable is null || exitAvailable())));
            }
        }

        return result;
    }

    private Dictionary<int, List<(int targetNodeId, uint sourceId, uint sourceStandId, uint targetStandId,
        float rideCost, uint fare, Func<bool>? availCheck)>>
        BuildChocoboPorterLookup(MappingNavigator nav, WalkProvider walkProv)
    {
        var result = new Dictionary<int, List<(int, uint, uint, uint, float, uint, Func<bool>?)>>();

        foreach (var porter in nav.GetChocoboPorters().Values)
        {
            if (porter.Location.Count == 0) continue;

            var porterNode = new TerritoryNode
            {
                TerritoryId = porter.Location[0].TerritoryId,
                Position = porter.Location[0].Position3D,
                Type = NodeType.ChocoboPorter,
                MetadataId = porter.Id,
            };
            var canonicalPorter = walkProv.GetAnchorInstance(porterNode);
            if (!_nodeToId.TryGetValue(canonicalPorter, out int porterId)) continue;

            foreach (var route in porter.Routes)
            {
                ChocoboPorter? targetPorter = null;
                foreach (var p in nav.GetChocoboPorters().Values)
                {
                    if (p.StandId == route.DestinationStandId) { targetPorter = p; break; }
                }

                if (targetPorter == null || targetPorter.Location.Count == 0) continue;

                var targetNode = new TerritoryNode
                {
                    TerritoryId = targetPorter.Location[0].TerritoryId,
                    Position = targetPorter.Location[0].Position3D,
                    Type = NodeType.ChocoboPorter,
                    MetadataId = targetPorter.Id,
                };
                var canonicalTarget = walkProv.GetAnchorInstance(targetNode);
                if (!_nodeToId.TryGetValue(canonicalTarget, out int targetId)) continue;

                if (!result.TryGetValue(porterId, out var list))
                {
                    list = new List<(int, uint, uint, uint, float, uint, Func<bool>?)>();
                    result[porterId] = list;
                }
                list.Add((targetId, porter.Id, porter.StandId, targetPorter.StandId,
                    route.TimeRequired * 60f, route.Fare,
                    () => targetPorter.IsUnlocked));
            }
        }

        return result;
    }

    private Dictionary<int, List<(int targetNodeId, uint portalId, Func<bool>? avail)>>
        BuildPortalObjLookup(MappingNavigator nav, WalkProvider walkProv)
    {
        var result = new Dictionary<int, List<(int, uint, Func<bool>?)>>();

        foreach (var portal in nav.GetPortalObjs().Values)
        {
            uint capturedQuestId = portal.QuestId;
            var sequences = nav.GetPortalQuestSequences(capturedQuestId, portal.Id);
            if (sequences.Length == 0) continue;

            bool IsAvailable() =>
                GlobalState.Current is { } state &&
                state.ActiveQuestSequences.TryGetValue(capturedQuestId, out var sequence) &&
                sequences.Contains(sequence);
            Func<bool> avail = IsAvailable;

            foreach (var srcLoc in portal.Location)
            {
                var rawSource = new TerritoryNode
                {
                    TerritoryId = srcLoc.TerritoryId,
                    Position = srcLoc.Position3D,
                    Type = NodeType.Portal,
                    MetadataId = portal.Id
                };
                var sourceNode = walkProv.GetAnchorInstance(rawSource);
                if (!_nodeToId.TryGetValue(sourceNode, out int sourceId)) continue;

                foreach (var destLoc in portal.DestLocations)
                {
                    if (!nav.CanUseInferredPortal(destLoc.TerritoryId, capturedQuestId))
                        continue;

                    var rawTarget = new TerritoryNode
                    {
                        TerritoryId = destLoc.TerritoryId,
                        Position = destLoc.Position3D,
                        Type = NodeType.PopRange,
                        MetadataId = portal.Id
                    };
                    var targetNode = walkProv.GetAnchorInstance(rawTarget);
                    if (!_nodeToId.TryGetValue(targetNode, out int targetId)) continue;

                    if (!result.TryGetValue(sourceId, out var list))
                        result[sourceId] = list = new List<(int, uint, Func<bool>?)>();
                    list.Add((targetId, portal.Id, avail));
                }
            }
        }

        return result;
    }

    public void LogSummary()
    {
        Console.Error.WriteLine($"[PathfindGraph] Nodes: {_nodes.Length}, Edges: {EdgeCount}");
        int walk = 0, aethernet = 0, warp = 0, exit = 0, porter = 0, portal = 0, moon = 0, rides = 0;
        foreach (var adj in _adjacency)
            foreach (var e in adj)
                switch (e.Mode)
                {
                    case TravelMode.Walk: walk++; break;
                    case TravelMode.Aethernet: aethernet++; break;
                    case TravelMode.Warp: warp++; break;
                    case TravelMode.ExitRange: exit++; break;
                    case TravelMode.ChocoboPorter: porter++; break;
                    case TravelMode.Portal: portal++; break;
                    case TravelMode.MoonTravel: moon++; break;
                    case TravelMode.EventPathMove: rides++; break;
                }
        Console.Error.WriteLine(
            $"[PathfindGraph] Edges by type: Walk={walk} Aethernet={aethernet} Warp={warp} Exit={exit} Porter={porter} Portal={portal} Moon={moon} Rides={rides}");
    }
}
