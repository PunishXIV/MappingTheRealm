using System.Numerics;
using System.Collections.Concurrent;
using System.Linq;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm;

internal readonly record struct PlannerOrigin(Vector3 Position, long CompletedAt)
{
    internal bool NeedsRefresh(Vector3 current, long now) =>
        now - CompletedAt >= 1000 && Vector3.DistanceSquared(Position, current) > 4;
}

internal sealed class SprintReservations
{
    private readonly ConcurrentDictionary<(uint Territory, Vector3 To), byte> goals = new();

    internal void Require(uint territory, Vector3 to) => goals.TryAdd((territory, to), 0);

    internal int LastRequiredStep(CoreTravelStep[] steps)
    {
        for (int i = steps.Length - 1; i >= 0; i--)
        {
            var step = steps[i];
            if (step.Mode == TravelMode.Walk && step.GroundMovement != GroundMovementMode.Flight &&
                (goals.ContainsKey((step.ToTerritoryId, step.To)) ||
                 step.DistancedTo is { } adjusted && goals.ContainsKey((step.ToTerritoryId, adjusted))))
                return i;
        }
        return -1;
    }
}

internal sealed record DirectWalkPreview(Vector3 Goal, Vector3[] Points, float Length,
    System.WeakReference<object> Mesh, object Collision, object Areas, object? Furniture)
{
    internal bool Matches(CoreTravelStep step, object? mesh, object? collision, object areas, object? furniture) =>
        Points.Length > 1 && step.IsDirectWalk(Points[0], Goal) &&
        Mesh.TryGetTarget(out var source) && ReferenceEquals(source, mesh) &&
        ReferenceEquals(Collision, collision) && ReferenceEquals(Areas, areas) && ReferenceEquals(Furniture, furniture);
}

internal readonly record struct CoreTravelStep(
    uint FromTerritoryId,
    Vector3 From,
    uint ToTerritoryId,
    Vector3 To,
    Vector3? DistancedTo,
    TravelMode Mode,
    float Cost,
    string MetadataId,
    bool ResolveDestinationHeight = false,
    GroundMovementMode GroundMovement = GroundMovementMode.Foot, ulong GilCost = 0)
{
    internal bool RideAround { get; init; }
    internal DirectWalkPreview? WalkPreview { get; init; }
    internal bool IsWardChange => Mode == TravelMode.Warp && MetadataId.StartsWith("ward:", System.StringComparison.Ordinal);

    internal Vector3 PreviewDestination => Mode == TravelMode.Walk ? DistancedTo ?? To : To;

    internal bool IsDirectWalk(Vector3 from, Vector3 goal) =>
        Mode == TravelMode.Walk && GroundMovement is GroundMovementMode.Foot or GroundMovementMode.Sprint &&
        !RideAround && From == from && PreviewDestination == goal;

    internal bool CanPreviewPath(uint territory, bool local) =>
        FromTerritoryId == territory && ToTerritoryId == territory && Mode == TravelMode.Walk &&
        (local || GroundMovement != GroundMovementMode.Flight);

    internal uint SameZoneExitId(CoreTravelStep next) =>
        Mode == TravelMode.Walk && next.Mode == TravelMode.ExitRange &&
        ToTerritoryId == next.FromTerritoryId && next.FromTerritoryId == next.ToTerritoryId &&
        To == next.From && uint.TryParse(next.MetadataId, out var id) ? id : 0;

    internal bool ReachedGuideStep(uint territory, Vector3 position) =>
        ToTerritoryId == territory && Mode != TravelMode.ExitRange &&
        (Vector3.DistanceSquared(To, position) <= (Mode == TravelMode.Walk ? 4f : 100f) ||
         Mode == TravelMode.Walk && DistancedTo is { } approach && Vector3.DistanceSquared(approach, position) <= 4f);
}

internal readonly record struct ReachabilityProbe(int NodeId, Vector3 Position, uint Flags)
{
    internal bool IsPlayerDestination => (Flags & 1) != 0;
    internal bool IsGoalSource => (Flags & 2) != 0;
    internal bool IsScriptedShard => (Flags & 4) != 0;
    internal bool IsGroundExitCandidate => (Flags & 8) != 0;
    internal bool IsGroundExitCenter => (Flags & 16) != 0;
    internal bool IsAethernetArrival => (Flags & 32) != 0;

    internal static bool PreferShardRoute(ReachabilityProbe[] probes, Vector3 start, Vector3 goal, float localWalkThreshold)
    {
        var budget = Vector3.Distance(start, goal) - localWalkThreshold;
        foreach (var departure in probes)
        {
            if (!departure.IsScriptedShard || !departure.IsPlayerDestination) continue;
            var remaining = budget - Vector3.Distance(start, departure.Position);
            if (remaining <= 0) continue;
            foreach (var arrival in probes)
                if (arrival.IsAethernetArrival && arrival.IsGoalSource && arrival.NodeId != departure.NodeId &&
                    Vector3.Distance(arrival.Position, goal) < remaining)
                    return true;
        }
        return false;
    }

    internal static (ReachabilityProbe Departure, ReachabilityProbe Arrival)? AethernetPair(
        int[] dependencies, ILookup<int, ReachabilityProbe> starts, ILookup<int, ReachabilityProbe> goals)
    {
        if (dependencies.Length != 2 || (dependencies[0] < 0) == (dependencies[1] < 0)) return null;
        int from = System.Math.Max(dependencies[0], dependencies[1]);
        int to = ~System.Math.Min(dependencies[0], dependencies[1]);
        if (!starts.Contains(from) || !goals.Contains(to)) return null;
        var departure = starts[from].First();
        var arrival = goals[to].First();
        return !departure.IsGroundExitCandidate && arrival.IsAethernetArrival ? (departure, arrival) : null;
    }

    internal static Vector3[] ExitPositions(ReachabilityProbe[] probes, Vector3 destination)
    {
        for (var start = 0; start < probes.Length; start++)
        {
            var anchor = probes[start];
            if (!anchor.IsGroundExitCandidate || anchor.Position != destination)
                continue;

            var end = start + 1;
            while (end < probes.Length && probes[end].NodeId == anchor.NodeId)
                end++;
            var result = new Vector3[end - start];
            for (var i = start; i < end; i++)
                result[i - start] = probes[i].Position;
            return result;
        }
        return [destination];
    }
}

internal readonly record struct MappingEnpcLocation(uint TerritoryId, Vector3 Position);
internal readonly record struct TravelPlace(int Category, uint Id, string Name, uint TerritoryId, Vector3 Position, int ShopMask);
internal readonly record struct MappingAetheryteLocation(uint TerritoryId, Vector3 Position, uint BaseId);
