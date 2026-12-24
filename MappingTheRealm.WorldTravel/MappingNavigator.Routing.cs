using System.Numerics;
using MappingTheRealm.WorldTravel.GameInterop;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal Vector3? HousingArrival(uint district, uint warpId)
    {
        if (Warps.TryGetValue(warpId, out var selected) && selected.PopRange?.Location is { } exact &&
            exact.TerritoryId == district) return exact.Position3D;
        return Warps.Values.Where(w => w.Instances.Exists(i => i.Location.TerritoryId != district))
            .Select(w => w.PopRange?.Location).FirstOrDefault(l => l?.TerritoryId == district)?.Position3D;
    }

    internal List<PathStep> PreviewRemoteDistrict(RuntimeQueryContext snapshot, uint district, Vector3 start, Vector3 goal)
    {
        var state = snapshot.Clone();
        state.IsMounted = false;
        state.PlayerPosition = start;
        return PlanPath(state, new() { TerritoryId = district, Position = start },
            new() { TerritoryId = district, Position = goal });
    }

    internal RuntimeQueryContext CaptureRuntime(uint territoryId, Vector3 position)
    {
        var runtime = new RuntimeQueryContext
        {
            CurrentTerritory = territoryId,
            PlayerPosition = position,
        };
        ClientStructsRuntime.PopulateRuntimeState(this, runtime);
        return runtime;
    }

    internal List<PathStep> PlanPath(RuntimeQueryContext runtime, TerritoryNode start, TerritoryNode goal,
        float? directFlightLength = null, float? directWalkLength = null)
    {
        GlobalState.Begin(runtime);
        try
        {
            CurrentGoal = goal;
            return Graph.FindPath(start, goal, this,
                runtime.HasReachability ? runtime.ReachableNodeIds : null,
                runtime.HasGoalReachability ? runtime.GoalReachableNodeIds : null,
                runtime.DirectGoalReachable, directFlightLength, directWalkLength);
        }
        finally
        {
            CurrentGoal = null;
            GlobalState.End();
        }
    }

    internal List<PathStep> PlanPathToTerritory(RuntimeQueryContext runtime, TerritoryNode start,
        uint targetTerritory, TerritoryApproach? approachArea = null)
    {
        GlobalState.Begin(runtime);
        try
        {
            CurrentGoal = new TerritoryNode { TerritoryId = targetTerritory };
            return Graph.FindPathToTerritory(start, targetTerritory, this,
                runtime.HasReachability ? runtime.ReachableNodeIds : null, approachArea);
        }
        finally
        {
            CurrentGoal = null;
            GlobalState.End();
        }
    }

    internal uint[] GetTravelDestinations(RuntimeQueryContext snapshot)
    {
        var runtime = snapshot.Clone();
        GlobalState.Begin(runtime);
        try
        {
            var destinations = Graph.GetTravelDestinations(this, runtime.CurrentTerritory);
            var result = new uint[destinations.Count];
            destinations.CopyTo(result);
            return result;
        }
        finally { GlobalState.End(); }
    }
}
