using MappingTheRealm.Ground.Search;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.NavVolume;
using System.Linq;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Scene;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

public sealed partial class TerritoryNavigation
{
    private PolyanyaSearch? spareSearch;

    private PolyanyaSearch TakeSearch()
    {
        var search = spareSearch ?? GroundRoutes.NewSearch();
        spareSearch = null;
        return search;
    }

    private void ReturnSearch(PolyanyaSearch search)
    {
        if (search.NodeCapacity <= 262_144)
            spareSearch = search;
    }

    public Task<List<Waypoint>> QueryPath(Vector3 from, Vector3 to, bool flying, float range = 0,
        CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0,
        uint exitRangeId = 0, bool interactionApproach = false, bool openGates = false) =>
        QueuePath(_active, new(from, to, flying, range, avoidCenter, avoidRadius, exitRangeId, interactionApproach)
            { OpenGates = openGates && !flying }, externalCancel);

    internal Task<List<Waypoint>> QueryInteractionPath(Vector3 from, Vector3 to, uint exitRangeId, CancellationToken token,
        float height = WalkingPathValidation.ApproachHeight) =>
        QueuePath(_active, new(from, to, exitRangeId != 0, 0, null, 0, exitRangeId, true)
            { InteractionHeight = height }, token);

    internal Task<List<Waypoint>> QueryFacingWalk(Vector3 from, Vector3 to, CancellationToken token) =>
        QueuePath(_active, new(from, to, false, 0, null, 0, 0, false) { Precise = true }, token);

    private static bool AirborneAt(Vector3 from) =>
        Svc.Framework.IsInFrameworkUpdateThread && Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InFlight] &&
        Svc.Objects.LocalPlayer is { } player && Vector3.DistanceSquared(player.Position, from) < 1;

    private Task<List<Waypoint>> QueuePath(TerritoryLoad? active, RouteRequest request, CancellationToken externalCancel)
    {
        if (active is null)
            throw new Exception("Can't initiate query - navmesh is not loaded");

        if (request.Flying) request = request with { AirborneStart = AirborneAt(request.From) };
        return _work.Search(cancel => PlanAsync(request, cancel), active.Token, externalCancel, worker: !request.Flying);
    }

    private async Task<List<Waypoint>> PlanAsync(RouteRequest request, CancellationToken cancel)
    {
        LogInfo($"Kicking off pathfind from {request.From} to {request.To}");
        var snapshot = request.Flying ? null : Ground?.WalkSnapshot(CurrentKey)
            ?? await Svc.Framework.Run<MeshSnapshot?>(() => WalkSnapshotAsync(cancel), cancel).ConfigureAwait(false);
        if (request.Flying && request.ExitRangeId == 0)
            await WaitForLandingMesh([request.To], cancel).ConfigureAwait(false);
        var path = await Task.Run(() =>
        {
            if (snapshot != null && (Plots != null || request.OpenGates))
                snapshot = Ground?.RouteSnapshot(CurrentKey, request.From, request.To, false, cancel, request.OpenGates);
            var route = PlanWithAreas(request, snapshot, cancel);
            if (route.Count != 0 || !request.ApproachGate || snapshot == null ||
                Ground?.ColliderBaseline(CurrentKey) is not { } colliders) return route;
            var gates = colliders.Where(pair => !pair.Key.BgPart && pair.Value.State is { Type: (int)ColliderType.Box } state &&
                    MaterialRules.Conditional(state.MaterialId) && MaterialRules.InBodySoup(state.MaterialId))
                .Select(pair => new GroundRoutes.Gate(pair.Key.Id, pair.Value.State.Position, pair.Value.State.Scale, pair.Value.State.Rotation));
            foreach (var (id, point) in GroundRoutes.GateApproaches(snapshot.World, snapshot.Locator, request.From, request.To, gates, cancel))
            {
                if (PlanWithAreas(request with { To = point }, snapshot, cancel) is not GroundRoute { Count: > 0 } approach) continue;
                approach.GateDestination = request.To;
                Ground?.PrioritizeGate(id);
                LogInfo($"Approaching gate {id:X} at {point} before retrying {request.To}");
                return approach;
            }
            return route;
        }, cancel).ConfigureAwait(false);
        Log($"Pathfinding done: {path.Count} waypoints");
        return path;
    }

    internal Task<MeasuredPath?> FirstFlightAsync(Vector3 from, Vector3[] goals, CancellationToken token)
    {
        if (_active is not { } active || CurrentMap is not { } map)
            throw new InvalidOperationException("The flight map is not loaded.");

        var airborne = AirborneAt(from);
        var metrics = RouteMetrics.Current.Value;
        return _work.Search(async cancel =>
        {
            await WaitForLandingMesh(goals, cancel).ConfigureAwait(false);
            bool transition = Dive is { Count: > 0 } water && (water.Divable(from) || goals.Any(p => water.Divable(p)));
            int count = transition ? 1 : NavigationPreferences.Current.Ground.SearchWorkerCount;
            var planners = new FlightQuery?[count];
            planners[0] = Query;
            int first = 0;
            if (!transition && goals.Length > 1 && Query?.VolumeQuery is { } volume && !Restrictions.Any(a => a.Flight))
                first = await Task.Run(() => volume.PreferredFlightGoal(from, goals, UseRaycasts, cancel), cancel).ConfigureAwait(false);
            float lowerBound = goals.Length == 0 ? 0 : goals.Min(p => Vector3.Distance(from, p));
            return await FlightBatch.FirstAsync<MeasuredPath>(goals.Length, count, (slot, index, stop) =>
            {
                var planner = planners[slot] ??= new FlightQuery(map);
                var to = goals[index == 0 ? first : index <= first ? index - 1 : index];
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(stop);
                attempt.CancelAfter(TimeSpan.FromSeconds(2.5));
                bool found = false;
                try
                {
                    var route = PlanWithAreas(new(from, to, true, 0, null, 0, 0, false) { AirborneStart = airborne }, null, attempt.Token, planner);
                    if (route.Count == 0 || route[^1].Position != to) return null;
                    var path = new MeasuredPath(route, map);
                    var end = WalkingPathValidation.LastMeasuredIndex(path, to);
                    found = end >= 0 && Vector3.DistanceSquared(path[end], to) <= 0.25f;
                    return found ? path : null;
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested && !stop.IsCancellationRequested)
                {
                    return null;
                }
                finally { if (!stop.IsCancellationRequested) metrics?.Search(found); }
            }, cancel, path => RouteLength.Measure(path, from, path[^1]) - lowerBound);
        }, active.Token, token);
    }

    private List<Waypoint> Plan(RouteRequest request, MeshSnapshot? snapshot, CancellationToken cancel, FlightQuery? worker = null)
    {
        cancel.ThrowIfCancellationRequested();
        var query = worker ?? Query ?? throw new Exception("Can't pathfind, navmesh did not build successfully");
        Log($"Executing pathfind from {request.From} to {request.To}");
        if (!request.Flying && snapshot == null) return [];

        var ranges = Dive;
        var water = request.Water(ranges, query.VolumeQuery != null);
        if (water is WaterLeg.Dive or WaterLeg.Underwater)
        {
            if (query.VolumeQuery is not { } volume ||
                VoxelSearch.SwimGoal(volume.Volume, request.To, ranges!.Divable) is not { } goal)
                return [];
            if (goal != request.To)
            {
                LogInfo($"Using open water at {goal} for blocked swim destination {request.To}");
                request = request with { To = goal };
            }
        }
        if (water == WaterLeg.Underwater)
        {
            var swim = query.PathfindVolume(request.From, request.To, UseRaycasts, cancel);
            if (GroundRoutes.StaysInWater(ranges!, request.From, swim)) return swim;
            if (!request.Flying) return [];
            return DiveRoute(query, ranges!, request, true, cancel, resurface: true) ?? [];
        }
        if (water is WaterLeg.Dive or WaterLeg.Surface)
            return DiveRoute(query, ranges!, request, water == WaterLeg.Dive, cancel) ?? [];

        if (!request.Flying)
            return Walk(request, snapshot!, query, cancel);
        if (request.ExitRangeId != 0)
            return query.PathfindVolumeToExitRange(request.From, request.To, request.ExitRangeId, UseRaycasts, cancel);
        return query.PathfindVolume(request.From, request.To, UseRaycasts, cancel,
            request.AvoidCenter, request.AvoidRadius, GroundLanding(), BodySweep(),
            request.AvoidCenter == null ? null : Array.FindAll(Restrictions, a => a.Flight && a.Penalty == 0), request.AirborneStart);
    }

    private List<Waypoint> Walk(RouteRequest request, MeshSnapshot snapshot, FlightQuery query, CancellationToken cancel)
    {
        var search = TakeSearch();
        var blocked = ChangedColliderAreas();
        var world = snapshot.World;
        var locator = snapshot.Locator;
        var from = request.From;
        var to = request.To;
        GroundRoute? approvedWalk = null;
        var route = request.Goal switch
        {
            WalkGoal.AvoidCircle => GroundRoutes.FindWalkAvoiding(world, locator, search, from, to,
                request.AvoidCenter!.Value, request.AvoidRadius, blocked, cancel),
            WalkGoal.Interaction => GroundRoutes.FindWalkToInteraction(world, locator, search, from, to, blocked, cancel, request.InteractionHeight),
            WalkGoal.WithinRange => GroundRoutes.FindWalkNear(world, locator, search, from, to, request.Range, blocked, cancel),
            _ => GroundRoutes.FindWalkOutside(world, locator, search, from, to, CrossedExitRange, blocked, cancel)
        };
        if (route.Found && request.Goal != WalkGoal.AvoidCircle &&
            query.UnwantedRide(GroundRoute.FromWalk(route, snapshot), to) is { } ride)
        {
            var end = request.Goal is WalkGoal.Interaction or WalkGoal.WithinRange ? route.Points[^1] : to;
            var through = approvedWalk;
            var around = GroundRoutes.FindWalkOutside(world, locator, search, from, end, CrossedRange, blocked, cancel);
            LogInfo($"Ground route walks through ride range {ride.Id:X}: {around.Reason}");
            if (around.Found) route = around;
            else approvedWalk = through;
        }
        ReturnSearch(search);
        var detail = request.Goal switch
        {
            WalkGoal.AvoidCircle => $" avoiding {request.AvoidRadius:F1} m round {request.AvoidCenter}",
            WalkGoal.Interaction => " to interaction",
            _ => ""
        };
        LogInfo($"Ground route{detail}: {route.Reason}, {route.Points.Length} points, {route.Length:F2} m, {route.Stats.Milliseconds:F2} ms, " +
            $"pushed {route.Stats.Pushed}{(route.Stats.NodeLimitHit ? ", node limit" : "")}");
        if (!route.Found) return [];

        var waypoints = approvedWalk ?? GroundRoute.FromWalk(route, snapshot);
        if (!query.PathCrossesExitRange(waypoints, to))
            return request.Precise || request.Goal == WalkGoal.AvoidCircle ? waypoints :
                RoundWalk(waypoints, snapshot, from, to, blocked, cancel);
        LogInfo($"Ground route to {to} refused: it walks through an exit range");
        return [];

        (Vector2[], float, float, string)? CrossedExitRange(WalkRoute candidate)
        {
            var path = GroundRoute.FromWalk(candidate, snapshot);
            if (query.CrossedExitRange(path, to) is { } box)
                return (box.Footprint(0.75f), box.Bounds.Min.Y, box.Bounds.Max.Y, $"exit range {box.Id:X}");
            approvedWalk = path;
            return null;
        }

        (Vector2[], float, float, string)? CrossedRange(WalkRoute candidate) => CrossedExitRange(candidate) ??
            (query.UnwantedRide(approvedWalk!, to) is { } box
                ? (box.Footprint(0.75f), box.Bounds.Min.Y, box.Bounds.Max.Y, $"ride range {box.Id:X}") : null);
    }

    private GroundRoute RoundWalk(GroundRoute path, MeshSnapshot snapshot, Vector3 from, Vector3 to,
        (Vector2 Min, Vector2 Max)[] blocked, CancellationToken cancel)
    {
        var rounded = path.RoundTurns(snapshot, NavigationPreferences.Current.Movement.Style, blocked, cancel);
        if (ReferenceEquals(path, rounded) || Query?.PathCrossesExitRange(rounded, to) != false ||
            Query.UnwantedRide(rounded, to) != null) return path;
        if (Ground?.Furniture?.FirstHit(from, rounded) >= 0) return path;
        foreach (var area in Restrictions)
            if (area.Ground && Crosses(area, from, rounded)) return path;
        return rounded;
    }

    private List<Waypoint>? DiveRoute(FlightQuery query, DiveRanges dive, RouteRequest request, bool down, CancellationToken cancel, bool resurface = false, bool overhead = false)
    {
        var from = request.From;
        var to = request.To;
        bool flying = request.Flying;
        if (Ground is not { } ground || (request.OpenGates ? ground.RouteSnapshot(CurrentKey, from, to, false, cancel, true)
                : ground.WalkSnapshot(CurrentKey)) is not { } snapshot)
            return null;
        var underwater = down ? to : from;
        var toward = overhead || resurface ? underwater : down ? from : to;
        List<Waypoint>? RetryOverhead() => toward != underwater
            ? DiveRoute(query, dive, request, down, cancel, overhead: true) : null;
        if (GroundRoutes.DiveRoof(snapshot.Locator, ground.Collision, dive, underwater, toward) is not { } roof)
        {
            LogInfo($"Dive route: no swim floor to {(down ? "dive from" : "surface at")} near {underwater}");
            return RetryOverhead();
        }
        var below = roof - new Vector3(0, 3, 0);
        var hover = roof + new Vector3(0, 1.5f, 0);
        var volume = down ? query.PathfindVolume(below, to, UseRaycasts, cancel) : query.PathfindVolume(from, below, UseRaycasts, cancel);
        var swim = GroundRoutes.StaysInWater(dive, down ? below : from, volume);
        if (!swim)
        {
            LogInfo($"Dive route: no continuous swim at {roof}");
            return RetryOverhead();
        }
        var helper = GroundRoutes.DiveHelperPoints(volume, below, down, static w => w.Position);
        volume.RemoveRange(down ? 0 : volume.Count - helper, helper);
        List<Waypoint> land;
        string landInfo;
        if (resurface)
        {
            land = DiveRoute(query, dive, request with { To = hover }, false, cancel, overhead: true) ?? [];
            var surface = land.FindIndex(static w => w.Type == WaypointKind.Surface);
            if (surface < 0 || !GroundRoutes.HasWaterTravel(land[surface].Position, roof)) return null;
            landInfo = $"surface and fly {land.Count} points";
        }
        else if (flying)
        {
            land = down ? query.PathfindVolume(from, hover, UseRaycasts, cancel)
                : query.PathfindVolume(hover, to, UseRaycasts, cancel, null, 0, GroundLanding(), BodySweep());
            landInfo = $"flight {land.Count} points";
        }
        else
        {
            var search = TakeSearch();
            var walk = down
                ? GroundRoutes.FindWalk(snapshot.World, snapshot.Locator, search, from, roof, ChangedColliderAreas(), cancel)
                : GroundRoutes.FindWalk(snapshot.World, snapshot.Locator, search, roof, to, ChangedColliderAreas(), cancel);
            ReturnSearch(search);
            var route = GroundRoute.FromWalk(walk, snapshot, volume.Count + 1);
            route.Snapshot = snapshot;
            var crosses = walk.Found && query.PathCrossesExitRange(route, down ? roof : to);
            (land, landInfo) = (walk.Found && !crosses ? route : [],
                crosses ? "walk through an exit range" : walk.Found ? $"walk {walk.Points.Length} points, {walk.Length:F2} m" : $"walk {walk.Reason}");
        }
        LogInfo($"Dive route: {(down ? "dive" : "surface")} at {roof}, volume {volume.Count} points, {landInfo}");
        if (land.Count == 0)
            return RetryOverhead();
        if (down)
        {
            if (flying)
                land.Add(new(roof, WaypointKind.Dive));
            else
                land[^1] = land[^1] with { Type = WaypointKind.Dive };
            land.AddRange(volume);
            return land;
        }
        volume.Add(new(roof, WaypointKind.Surface));
        land.InsertRange(0, volume);
        return land;
    }
}
