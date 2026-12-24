using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm;

internal sealed partial class MappingTheRealmCore
{
    internal (List<PathStep> Steps, int[] Dependencies) PreviewCandidate(
        RuntimeQueryContext snapshot, uint territory, Vector3 start, uint target, Vector3? goal,
        int[]? starts, int[]? goals, bool? direct, float? flightLength, float? walkLength)
    {
        var steps = goal is { } position
            ? PlanPath(snapshot, territory, start, target, position, starts, goals, direct, flightLength, walkLength)
            : PlanPathToTerritory(snapshot, territory, start, target, starts);
        return (steps, ProbeDependencies(steps));
    }

    internal CoreTravelStep[] FindPath(
        RuntimeQueryContext snapshot, uint startTerritory, Vector3 start, uint goalTerritory, Vector3 goal,
        int[]? reachableNodeIds = null, int[]? goalReachableNodeIds = null,
        bool? directGoalReachable = null, float? directFlightLength = null, float? directWalkLength = null) =>
        ConvertSteps(PlanPath(snapshot, startTerritory, start, goalTerritory, goal,
            reachableNodeIds, goalReachableNodeIds, directGoalReachable, directFlightLength, directWalkLength));

    internal CoreTravelStep[] FindPathToTerritory(
        RuntimeQueryContext snapshot, uint startTerritory, Vector3 start, uint goalTerritory,
        int[]? reachableNodeIds = null) =>
        ConvertSteps(PlanPathToTerritory(snapshot, startTerritory, start, goalTerritory, reachableNodeIds));

    private List<PathStep> PlanPath(
        RuntimeQueryContext snapshot, uint startTerritory, Vector3 start, uint goalTerritory, Vector3 goal,
        int[]? reachableNodeIds, int[]? goalReachableNodeIds, bool? directGoalReachable,
        float? directFlightLength, float? directWalkLength, ulong? excludedWarp = null)
    {
        var runtime = PrepareRuntime(snapshot, startTerritory, start, reachableNodeIds, goalReachableNodeIds, directGoalReachable);
        if (excludedWarp is { } excluded) runtime.ExcludedWarp = excluded;
        return navigator.PlanPath(runtime, Node(startTerritory, start), Node(goalTerritory, goal),
            directFlightLength, directGoalReachable == true && directWalkLength is >= 0 ? directWalkLength : null);
    }

    private List<PathStep> PlanPathToTerritory(
        RuntimeQueryContext snapshot, uint startTerritory, Vector3 start, uint goalTerritory,
        int[]? reachableNodeIds, ulong? excludedWarp = null, TerritoryApproach? approachArea = null)
    {
        var runtime = PrepareRuntime(snapshot, startTerritory, start, reachableNodeIds);
        if (excludedWarp is { } excluded) runtime.ExcludedWarp = excluded;
        return navigator.PlanPathToTerritory(runtime, Node(startTerritory, start), goalTerritory, approachArea);
    }

    private static RuntimeQueryContext PrepareRuntime(
        RuntimeQueryContext snapshot, uint territory, Vector3 position, int[]? reachableNodeIds,
        int[]? goalReachableNodeIds = null, bool? directGoalReachable = null)
    {
        var runtime = snapshot.Clone();
        runtime.CurrentTerritory = territory;
        runtime.PlayerPosition = position;
        runtime.HasReachability = reachableNodeIds is not null;
        runtime.ReachableNodeIds = reachableNodeIds is null ? [] : new HashSet<int>(reachableNodeIds);
        runtime.HasGoalReachability = goalReachableNodeIds is not null;
        runtime.GoalReachableNodeIds = goalReachableNodeIds is null ? [] : new HashSet<int>(goalReachableNodeIds);
        runtime.DirectGoalReachable = directGoalReachable;
        return runtime;
    }

    private static TerritoryNode Node(uint territory, Vector3 position) =>
        new() { TerritoryId = territory, Position = position };

    internal static CoreTravelStep[] ConvertSteps(List<PathStep> steps) => steps.Select(step => new CoreTravelStep(
        step.From.TerritoryId, step.From.Position, step.To.TerritoryId, step.To.Position,
        step.DistancedTo?.Position, step.Mode, step.Cost, step.MetadataId, GroundMovement: step.GroundMovement, GilCost: step.GilCost) { RideAround = step.RideAround }).ToArray();
}
