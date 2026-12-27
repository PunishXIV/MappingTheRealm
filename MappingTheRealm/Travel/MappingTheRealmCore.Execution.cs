using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.GameInterop;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm;

internal sealed partial class MappingTheRealmCore
{
    internal RuntimeQueryContext CaptureRuntimeSnapshot(uint territoryId, Vector3 position) =>
        navigator.CaptureRuntime(territoryId, position);

    internal void BeginCompletedExecution() => execution.BeginCompleted();

    internal bool BeginTeleportExecution(uint from, Vector3 start, uint territory, Vector3 destination,
        uint aetheryte, byte subIndex, uint fare) =>
        execution.Begin([new PathStep
        {
            From = Node(from, start),
            To = Node(territory, destination),
            Mode = TravelMode.Teleport,
            MetadataId = aetheryte.ToString(System.Globalization.CultureInfo.InvariantCulture),
            TeleportSubIndex = subIndex,
            Cost = MappingNavigator.TravelCostModel.TeleportFixedCost,
            GilCost = fare
        }]);

    internal bool BeginExecutionToTerritory(
        RuntimeQueryContext snapshot, uint startTerritory, Vector3 start, uint targetTerritory,
        int[]? reachableNodeIds, ulong excludedWarp, TerritoryApproach? approachArea) =>
        execution.Begin(PlanPathToTerritory(snapshot, startTerritory, start, targetTerritory,
            reachableNodeIds, excludedWarp, approachArea));

    internal bool BeginLocalExecution(
        RuntimeQueryContext snapshot, uint territoryId, Vector3 start, Vector3 goal, float pathLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pathLength);
        GlobalState.Begin(snapshot.Clone());
        try
        {
            var travel = MappingNavigator.TravelCostModel.FootTravelCost(pathLength);
            return execution.Begin([
                new PathStep
                {
                    From = Node(territoryId, start),
                    To = Node(territoryId, goal),
                    Cost = travel.Cost,
                    Mode = TravelMode.Walk,
                    GroundMovement = travel.Mode,
                },
            ]);
        }
        finally { GlobalState.End(); }
    }

    internal bool BeginExecution(
        RuntimeQueryContext snapshot, uint startTerritory, Vector3 start, uint goalTerritory, Vector3 goal,
        int[]? reachableNodeIds = null, int[]? goalReachableNodeIds = null, bool? directGoalReachable = null,
        float? directFlightLength = null, float? directWalkLength = null, ulong excludedWarp = 0) =>
        execution.Begin(PlanPath(snapshot, startTerritory, start, goalTerritory, goal, reachableNodeIds,
            goalReachableNodeIds, directGoalReachable, directFlightLength, directWalkLength, excludedWarp));

    internal ReachabilityProbe[] GetReachabilityProbes(uint territoryId) => navigator.GetReachabilityProbes(territoryId)
        .Select(probe => new ReachabilityProbe(probe.NodeId, probe.Position, probe.Flags)).ToArray();

    internal MappingEnpcLocation[] GetEnpcLocations(uint enpcId) => navigator.GetEnpcLocations(enpcId)
        .Select(location => new MappingEnpcLocation(location.TerritoryId, location.Position3D)).ToArray();

    internal MappingEnpcLocation? OccultCrescentReturn => navigator.OccultCrescentReturn is { } location
        ? new MappingEnpcLocation(location.TerritoryId, location.Position3D)
        : null;

    internal bool IsInstanceContentWarp(uint warpId, out uint eventId) => navigator.IsInstanceContentWarp(warpId, out eventId);

    internal MappingEnpcLocation[] GetEobjLocations(uint eobjId) => navigator.GetEobjLocations(eobjId)
        .Select(location => new MappingEnpcLocation(location.TerritoryId, location.Position3D)).ToArray();

    internal (uint BaseId, string Name, uint TerritoryId, Vector3 Position, Vector3 ApproachPosition)[] GetMenders() =>
        navigator.GetMenderPlacements();

    internal TravelPlace[] GetTravelPlaces() => navigator.GetTravelPlaces()
        .Select(place => new TravelPlace(place.Category, place.Id, place.Name, place.TerritoryId, place.Position, place.ShopMask)).ToArray();

    internal bool NeedsLiveReachability(uint territoryId, RuntimeQueryContext? snapshot) =>
        navigator.NeedsLiveReachability(territoryId, snapshot);

    internal MappingCommand NextCommand() => execution.Next();

    internal bool TrySwitchNextWarpOwner(uint missing, Vector3 position, Func<uint, bool> inRange)
    {
        var next = execution.StepIndex + 1;
        if (next >= execution.Steps.Count || execution.Steps[next].Mode != TravelMode.Warp) return false;
        var step = execution.Steps[next];
        var previous = GlobalState.Current;
        GlobalState.Begin(CaptureRuntimeSnapshot(step.From.TerritoryId, position));
        try { return navigator.Graph.TrySwitchWarpOwner(step, missing, inRange); }
        finally { GlobalState.Current = previous; }
    }
    internal void CompleteCommand(bool success) => execution.Complete(success);
    internal void CancelExecution() => execution.Cancel();

    internal bool TargetNearestByBaseId(uint baseId) => ClientStructsRuntime.TargetNearestByBaseId(baseId) > 0;
    internal bool IsNearestInInteractRange(uint baseId) => ClientStructsRuntime.IsNearestInInteractRange(baseId) > 0;
    internal int GetObjectInteractRangeResult(ulong objectId) => ClientStructsRuntime.IsObjectInInteractRange(objectId);
    internal bool InteractWithTarget(bool checkLineOfSight = false) =>
        ClientStructsRuntime.InteractWithTarget(checkLineOfSight ? 1 : 0) > 0;

    internal uint? FindClosestAetheryte(uint territoryId, Vector3 position) =>
        navigator.FindClosestAetheryte(territoryId, position);

    internal int AdvanceWarpUi(uint warpId) => AddonRuntime.AdvanceWarpUi(navigator, warpId);
    internal int AdvanceAethernetUi(uint destination, uint? sourceId = null) =>
        AddonRuntime.AdvanceAethernetUi(destination, sourceId);
    internal int AdvanceScriptedShardUi(uint sourceBaseId, uint destinationPlaceNameId) =>
        AddonRuntime.AdvanceOccultAethernetUi(navigator, sourceBaseId, destinationPlaceNameId);
    internal int AdvanceHousingWardUi(uint territoryId, uint wardIndex, int action) =>
        AddonRuntime.AdvanceHousingWardUi(navigator, territoryId, wardIndex, action);
    internal int CurrentHousingWard => AddonRuntime.GetCurrentHousingWard();
    internal IReadOnlyDictionary<uint, HousingDistrict> HousingDistricts => navigator.GetHousingDistricts();
    internal bool IsQuestComplete(uint questId) => ClientStructsRuntime.IsQuestComplete(questId) > 0;

    internal MappingAetheryteLocation? GetAetheryteLocation(uint aetheryteId) =>
        navigator.GetAetheryteLocation(aetheryteId) is { } location
            ? new MappingAetheryteLocation(location.TerritoryId, location.Position, location.BaseId)
            : null;

    internal Vector3? GetAetheryteApproach(uint territoryId, uint aetheryteId) =>
        navigator.GetAetheryteApproach(aetheryteId) is { } approach && approach.TerritoryId == territoryId
            ? approach.Position : null;

    internal int AdvanceMoonTravelUi(uint planetId) => AddonRuntime.AdvanceMoonTravelUi(navigator, planetId);
    internal int AdvanceEventPathMoveUi(uint rideId) => AddonRuntime.AdvanceEventPathMoveUi(navigator, rideId);

    internal CoreTravelStep[] GetExecutionSteps(out int index)
    {
        index = execution.StepIndex;
        return ConvertSteps(execution.Steps);
    }

    internal int[] GetExecutionProbeDependencies()
    {
        if (execution.Steps.Count == 0)
            throw new InvalidOperationException("Could not read the live checks required by the planned route.");

        return ProbeDependencies(execution.Steps);
    }

    private static int[] ProbeDependencies(System.Collections.Generic.List<PathStep> steps)
    {
        var dependencies = new System.Collections.Generic.List<int>();
        foreach (var step in steps)
        {
            if (step.StartProbeNodeId >= 0) dependencies.Add(step.StartProbeNodeId);
            if (step.GoalProbeNodeId >= 0) dependencies.Add(~step.GoalProbeNodeId);
        }
        return dependencies.ToArray();
    }

    internal uint[] GetTravelDestinations(RuntimeQueryContext snapshot) => navigator.GetTravelDestinations(snapshot);

    internal (int Nodes, int Edges) GetGraphSummary() => (navigator.Graph.NodeCount, navigator.Graph.EdgeCount);
    internal int AdvanceTalk() => AddonRuntime.AdvanceTalk();

    internal string GetRouteRuntimeDiagnostics(uint territoryId, ulong excluded) =>
        navigator.GetRouteRuntimeDiagnostics(territoryId, excluded);

    internal string GetWksRuntimeDiagnostics(uint territoryId) => navigator.GetWksRuntimeDiagnostics(territoryId);

    internal static void Configure(MappingConfiguration configuration)
    {
        MappingConfig.StayInZone = configuration.StayInZone;
        MappingConfig.UseAetherytes = configuration.UseAetherytes;
        MappingConfig.UseAethernet = configuration.UseAethernet;
        MappingConfig.UseMount = configuration.UseMount;
        MappingConfig.UseWarps = configuration.UseWarps;
        MappingConfig.UseChocoboPorter = configuration.UseChocoboPorter;
        MappingConfig.UseConnectionCheck = configuration.UseConnectionCheck;
        MappingConfig.UseFlight = configuration.UseFlight;
        MappingConfig.MountId = configuration.MountId;
        MappingConfig.DistanceToNPCs = configuration.DistanceToNpcs;
        MappingConfig.MaxWalkDistance = (uint)Math.Max(0, configuration.MaxWalkDistance);
        MappingConfig.MinRunDistance = configuration.UseSprint ? configuration.MinRunDistance : uint.MaxValue;
        MappingConfig.MinMountDistance = configuration.MinMountDistance;
        MappingConfig.MinimumGilReserve = configuration.MinimumGilReserve;
        MappingConfig.MinimumPaidTravelSavingsSeconds = configuration.MinimumPaidTravelSavingsSeconds;
        MappingConfig.PreferCheapest = configuration.PreferCheapest;
        MappingConfig.PreferFastest = configuration.PreferFastest;
        MappingConfig.ExcludedAetheryteIds = new(configuration.ExcludedAetheryteIds);
    }
}
