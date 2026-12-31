using System.Numerics;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Runtime;

internal readonly record struct TransferPaths(float Length, float Approach, float? Detour);
internal readonly record struct FlightLeg(uint TerritoryId, Vector3 From, Vector3 To);
internal readonly record struct RemoteWalkLeg(FlightLeg Leg, bool ExactEndpoints, bool ResolveFloor = false)
{
    internal float? ApproachRadius { get; init; }
}
internal readonly record struct TerritoryApproach(Vector3 Center, float Radius, bool ResolveFloor = false)
{
    internal RemoteWalkLeg From(TerritoryNode arrival) =>
        new(new(arrival.TerritoryId, arrival.Position, Center), ExactEndpoints: false, ResolveFloor) { ApproachRadius = Radius };
}
internal readonly record struct RestrictedFlightLanding(Vector3 Hover, Vector3 Floor, float FlightLength, float GroundLength, bool CanMount)
{
    internal (float Cost, GroundMovementMode Mode) GroundTravel(uint territory) =>
        MappingNavigator.TravelCostModel.GroundTravelCost(GroundLength, territory, CanMount, canFly: false, isInitialEdge: false);
}

internal sealed class FlightRouteChecks
{
    private readonly HashSet<FlightLeg>? rejectedFlights;

    internal FlightRouteChecks() { }

    internal FlightRouteChecks(HashSet<FlightLeg> rejectedFlights)
    {
        this.rejectedFlights = rejectedFlights;
        foreach (var leg in rejectedFlights)
            GroundAlternatives.Add(leg, null);
    }

    internal bool RejectFlight(FlightLeg leg)
    {
        if (!GroundAlternatives.TryAdd(leg, null)) return false;
        rejectedFlights?.Add(leg);
        return true;
    }

    internal List<RemoteWalkLeg> PlannedWalks { get; } = [];
    internal RemoteWalkLeg[] PendingRemoteWalks(uint current) =>
        PlannedWalks.Where(p => p.Leg.TerritoryId != current && !RemoteWalks.ContainsKey(p))
            .Distinct().ToArray();
    internal Dictionary<RemoteWalkLeg, float?> RemoteWalks { get; } = [];
    internal Dictionary<RemoteWalkLeg, float> RemoteFlights { get; } = [];
    internal Dictionary<RemoteWalkLeg, float> RemoteWalkBounds { get; } = [];
    internal HashSet<RemoteWalkLeg> CoveredStarts { get; } = [];
    internal bool TryRemoteWalks { get; set; }
    internal bool RankRemoteWalksByCost => TryRemoteWalks || RemoteWalks.Count > 0;

    internal float? InteractionRadius { get; init; }

    internal RemoteWalkLeg WalkLeg(TerritoryNode from, TerritoryNode to)
    {
        var radius = to.Type == NodeType.Undefined ? InteractionRadius : null;
        return new(new(from.TerritoryId, from.Position, to.Position),
            radius is null && from.Type is NodeType.PopRange or NodeType.Undefined && to.Type == NodeType.Undefined &&
            !from.DistancedPosition.HasValue && !to.DistancedPosition.HasValue) { ApproachRadius = radius };
    }

    internal static bool CanProbeWalk(TerritoryNode from, TerritoryNode to) =>
        from.TerritoryId != 0 && from.TerritoryId == to.TerritoryId &&
        from.Type != NodeType.EventPathMove && to.Type != NodeType.EventPathMove;

    internal (float Distance, bool Measured) WalkDistance(RemoteWalkLeg leg, uint current, float straight, float legacy)
    {
        if (leg.Leg.TerritoryId == current) return (legacy, false);
        if (RemoteWalkBounds.TryGetValue(leg, out var bound)) return (MathF.Max(bound, straight), false);
        if (RemoteWalks.TryGetValue(leg, out var length)) return (length ?? legacy, length.HasValue);
        return (TryRemoteWalks ? straight : legacy, false);
    }

    internal List<FlightLeg> Planned { get; } = [];
    internal Dictionary<FlightLeg, uint> PlannedSameZoneExits { get; } = [];
    internal Dictionary<FlightLeg, uint> PlannedZoneExits { get; } = [];
    private readonly Dictionary<FlightLeg, Vector3> plannedArrivalOrigins = [];
    internal bool IsDryArrival(FlightLeg leg, Func<Vector3, bool> isDiving) =>
        plannedArrivalOrigins.TryGetValue(leg, out var origin) && isDiving(origin) && !isDiving(leg.From);

    internal bool RejectDomeCrossing(uint territory, Func<Vector3, bool> isDiving)
    {
        foreach (var leg in plannedArrivalOrigins.Keys)
            if (leg.TerritoryId == territory && !PlannedSameZoneExits.ContainsKey(leg) &&
                IsDryArrival(leg, isDiving) && isDiving(leg.To) && GroundAlternatives.TryAdd(leg, null))
                return true;
        return false;
    }

    internal Dictionary<FlightLeg, float> FlightLengths { get; } = [];
    internal bool HasLocalWarp { get; private set; }
    internal HashSet<FlightLeg> Confirmed { get; } = [];
    internal FlightLeg? WarpApproach { get; private set; }
    internal Dictionary<FlightLeg, float?> WarpCrossings { get; } = [];
    internal List<FlightLeg> PlannedMounted { get; } = [];
    internal Dictionary<FlightLeg, TransferPaths> Transfers { get; } = [];
    internal HashSet<FlightLeg> CheckedMounted { get; } = [];
    internal Dictionary<FlightLeg, float> FootAlternatives { get; } = [];
    internal Dictionary<FlightLeg, RestrictedFlightLanding> Landings { get; } = [];
    internal MovementRestrictionVolume[] Restrictions { get; set; } = [];
    internal Dictionary<FlightLeg, float?> GroundAlternatives { get; } = [];
    internal (FlightLeg Leg, float? WalkLength)? FailedDirect { get; set; }

    internal bool TryGroundAlternative(FlightLeg leg, out float? length)
    {
        if (GroundAlternatives.TryGetValue(leg, out length)) return true;
        if (FailedDirect is not { } failed || failed.Leg != leg) return false;
        length = failed.WalkLength;
        return true;
    }
    internal Dictionary<(int NodeId, Vector3 Goal), float> GoalWalkLengths { get; } = [];
    internal Dictionary<(int NodeId, Vector3 Start), float>? StartWalkLengths { get; set; }
    internal int MeasuredWalks => GoalWalkLengths.Count + (StartWalkLengths?.Count ?? 0);
    internal readonly record struct ShardPrice(PathStep Step, float Prefix, float Alternative, bool CanMount);
    internal ShardPrice? ShardFinish { get; set; }

    internal bool TryKeepMeasuredShard(RuntimeQueryContext snapshot, int node, Vector3 goal)
    {
        if (ShardFinish is not { } price || price.Step.GoalProbeNodeId != node || price.Step.To.Position != goal ||
            !GoalWalkLengths.TryGetValue((node, goal), out var length) || !float.IsFinite(length))
            return false;
        var step = price.Step;
        if (Transfers.ContainsKey(new(step.From.TerritoryId, step.From.Position, goal))) return false;
        var previous = GlobalState.Current;
        try
        {
            GlobalState.Begin(snapshot);
            var distance = MathF.Max(length, Vector3.Distance(step.From.Position, goal));
            var travel = MappingNavigator.TravelCostModel.GroundTravelCost(distance, step.To.TerritoryId,
                price.CanMount, canFly: false, isInitialEdge: false);
            if (travel.Mode != step.GroundMovement) return false;
            if (travel.Cost == step.Cost) return true;
            if (travel.Cost < step.Cost || !(price.Prefix + travel.Cost < price.Alternative)) return false;
            step.Cost = travel.Cost;
            return true;
        }
        finally { GlobalState.Current = previous; }
    }
    internal PathStep? PlannedLocalTeleport { get; set; }
    internal uint TeleportArrival { get; set; }
    internal Dictionary<(string AetheryteId, uint TerritoryId, Vector3 Origin), bool> LocalTeleportChecks { get; } = [];

    internal void ClearPlan()
    {
        PlannedWalks.Clear();
        Planned.Clear();
        HasLocalWarp = false;
        PlannedSameZoneExits.Clear();
        PlannedZoneExits.Clear();
        plannedArrivalOrigins.Clear();
        PlannedMounted.Clear();
        WarpApproach = null;
        PlannedLocalTeleport = null;
        ShardFinish = null;
    }

    internal List<PathStep> Record(List<PathStep> steps)
    {
        if (steps.Count > 0 && steps[0] is { Mode: TravelMode.Teleport or TravelMode.Return } teleport &&
            teleport.From.TerritoryId == teleport.To.TerritoryId)
            PlannedLocalTeleport = teleport;
        if (steps is [{ Mode: TravelMode.Walk, GroundMovement: not GroundMovementMode.Flight } approach,
            { Mode: TravelMode.Warp } warp, ..] && warp.From.TerritoryId == warp.To.TerritoryId)
            WarpApproach = new(approach.From.TerritoryId, approach.From.Position, approach.To.Position);
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            if (step.Mode == TravelMode.Warp && step.From.TerritoryId == step.To.TerritoryId)
                HasLocalWarp = true;
            var leg = new FlightLeg(step.From.TerritoryId, step.From.Position, step.To.Position);
            if (step.Mode == TravelMode.Walk &&
                step.AllowRemoteWalk && CanProbeWalk(step.From, step.To))
                PlannedWalks.Add(WalkLeg(step.From, step.To));
            if (step.GroundMovement == GroundMovementMode.Flight)
            {
                if (!Landings.TryGetValue(leg, out var landing))
                {
                    Planned.Add(leg);
                    if (index >= 2 && steps[index - 1] is { Mode: TravelMode.ExitRange } arrival &&
                        arrival.From.TerritoryId == arrival.To.TerritoryId && steps[index - 2].Mode == TravelMode.Walk)
                        plannedArrivalOrigins[leg] = steps[index - 2].From.Position;
                    if (step.To.Type == NodeType.ExitRange && index + 1 < steps.Count &&
                        steps[index + 1] is { Mode: TravelMode.ExitRange } exit)
                        (exit.From.TerritoryId == exit.To.TerritoryId ? PlannedSameZoneExits : PlannedZoneExits)[leg] = step.To.MetadataId;
                    continue;
                }
                var (cost, movement) = landing.GroundTravel(leg.TerritoryId);
                steps.Insert(index++, new PathStep
                {
                    From = step.From,
                    To = new TerritoryNode { TerritoryId = leg.TerritoryId, Position = landing.Hover },
                    Mode = TravelMode.Walk,
                    GroundMovement = GroundMovementMode.Flight,
                    Cost = MathF.Max(0, step.Cost - cost),
                });
                step.From = new TerritoryNode { TerritoryId = leg.TerritoryId, Position = landing.Floor };
                step.GroundMovement = movement;
                step.Cost = cost;
                step.LandBeforeMove = true;
                step.DismountBeforeMove = !landing.CanMount;
            }
            else if (step.GroundMovement == GroundMovementMode.GroundMount)
                PlannedMounted.Add(leg);
            else if (FootAlternatives.ContainsKey(leg))
                step.DismountBeforeMove = true;
        }
        return steps;
    }
}
