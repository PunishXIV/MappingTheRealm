using System;
using System.Runtime.InteropServices;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.WorldTravel.GameInterop;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;
using TravelCost = MappingTheRealm.WorldTravel.MappingNavigator.TravelCostModel;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private async Task<(bool? Reachable, float? Length, Vector3? PartialEnd, float? PartialLength, MeasuredPath? Path)> FindDirectPath(
        Vector3 from,
        Vector3 to,
        CancellationToken cancellationToken)
    {
        try
        {
            Vector3? partialEnd = null;
            float? partialLength = null;
            void RecordPartial(List<Vector3> partialPath, int end)
            {
                partialEnd = partialPath[end];
                if (Vector3.DistanceSquared(from, partialEnd.Value) < 0.25f * 0.25f)
                    return;
                var lengthToEnd = RouteLength.Measure(partialPath, from, partialEnd.Value, end + 1);
                if (float.IsFinite(lengthToEnd))
                    partialLength = lengthToEnd;
            }
            var pending = await Svc.Framework.RunOnFrameworkThread<Task<List<Vector3>>?>(RouteMetrics.Timed(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return !disposed && localNavigation.IsReady
                    ? FindCompleteWalkingPathAsync(from, to, cancellationToken, RecordPartial) : null;
            })).ConfigureAwait(false);
            if (pending == null) return default;
            var path = await pending.ConfigureAwait(false);
            if (path.Count == 0)
                return (false, null, partialEnd, partialLength, null);

            var length = RouteLength.Measure(path, from, to);
            return float.IsFinite(length) ? (true, length, null, null, path as MeasuredPath) : default;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Svc.Log.Warning(exception,
                "local navigation direct local path failed; using full transport search");
            return default;
        }
    }

    private async Task<float?> FindDirectFlightLengthAsync(uint territoryId, Vector3 from, Vector3 to, CancellationToken token,
        List<Vector3>? measuredPath = null, bool respectMinimumMountDistance = true, FlightRouteChecks? checks = null,
        bool recordFailure = false, float? walkLength = null)
    {
        var options = PlanningOptions;
        if (!options.UseFlight || !options.UseMount)
        {
            ActiveReport?.Record("Direct flight skipped", "Flight is disabled in the route settings.", updateStatus: false);
            return null;
        }
        try
        {
            string? FlightBlock()
            {
                if (disposed || Svc.ClientState.TerritoryType != territoryId) return "the requested territory is no longer current";
                if (!localNavigation.IsReady) return "local navigation is still loading";
                if (!TravelPlayer.CanFly) return MountAccess.ReadMapRestrictions().FlightDisabled
                    ? "the game disables flight here" : "flight is unavailable for the character in this territory";
                if (!CanMountHere()) return "mounting is unavailable for the character here";
                if (respectMinimumMountDistance && !TravelPlayer.Mounted && !(Vector3.Distance(from, to) >= options.MinMountDistance))
                    return "the destination is closer than the configured minimum mounting distance";
                return null;
            }

            var (blocked, measurement) = await Svc.Framework.RunOnFrameworkThread(RouteMetrics.Timed(() =>
            {
                token.ThrowIfCancellationRequested();
                var reason = FlightBlock();
                return (reason, reason == null ? MeasureGoalFlightAsync(territoryId, from, to, token, measuredPath, checks) : null);
            })).ConfigureAwait(false);
            if (blocked is not null)
            {
                ActiveReport?.Record("Direct flight skipped", $"{TerritoryLabels.ForLog(territoryId)} to {to}: {blocked}.", updateStatus: false);
                Svc.Log.Debug("MappingTheRealm skipped direct flight in T{Territory}: {Reason:l}", territoryId, blocked);
                return null;
            }

            var length = await measurement!.ConfigureAwait(false);
            if (length is null)
            {
                if (checks != null && recordFailure && measuredPath == null && !IsTerminalInteractable(territoryId, to))
                    checks.FailedDirect = (new(territoryId, from, to), walkLength);
                ActiveReport?.Record("Direct flight rejected", $"No complete flight path to {to} in {TerritoryLabels.ForLog(territoryId)}.", updateStatus: false);
                Svc.Log.Debug("MappingTheRealm rejected incomplete direct flight in T{Territory} to {Goal}", territoryId, to);
            }
            return length;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Svc.Log.Warning(exception, "local navigation direct flight check failed; using full transport search");
            return null;
        }
    }

    private async Task<float?> MeasureGoalFlightAsync(uint territory, Vector3 from, Vector3 to, CancellationToken token,
        List<Vector3>? measuredPath = null, FlightRouteChecks? checks = null)
    {
        var volumes = checks?.Restrictions ?? await ReadRestrictionVolumesAsync(territory, token).ConfigureAwait(false);
        var areas = localNavigation.AvoidanceAreas;
        var ground = localNavigation.Ground?.Current;
        var endpoint = to;
        List<Vector3> path;
        if (IsTerminalInteractable(territory, to) &&
            await Svc.Framework.RunOnFrameworkThread(() => IsTerminalNpc(GetTerminalInteractionTarget()))
                .WaitAsync(token).ConfigureAwait(false))
        {
            var landing = await PlanNpcLandingAsync(territory, from, token).ConfigureAwait(false);
            if (landing is not { } approach)
                return null;
            endpoint = approach.Destination;
            path = approach.Path;
            if (MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Flight, from, path) is null)
                plannedNpcLanding = approach;
        }
        else
        {
            path = measuredPath ?? await localNavigation.Pathfind(from, to, fly: true, token).ConfigureAwait(false);
            if (!WalkingPathValidation.FlightReachesDestination(path, to))
                return null;
        }

        if (volumes.Length != 0 &&
            MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Flight, from, path) is { } crossing)
        {
            Svc.Log.Information("MappingTheRealm flight in T{Territory} crosses a restricted subarea {SubAreaId} at {Position}",
                territory, crossing.SubAreaId, crossing.Entry);
            if (checks is null || await FindRestrictedFlightLandingAsync(territory, from, to, crossing.From, crossing.Entry, volumes, token)
                    .ConfigureAwait(false) is not { } landing)
                return null;
            checks.Landings[new(territory, from, to)] = landing;
            return landing.FlightLength;
        }
        var length = RouteLength.Measure(path, from, endpoint);
        if (checks != null && ReferenceEquals(checks, routeFlightChecks) && initialFlight == null &&
            endpoint == to && measuredPath == null && path is MeasuredPath flight && float.IsFinite(length))
            initialFlight = (new(territory, from, to), flight, areas, ground);
        return float.IsFinite(length) ? length : null;
    }

    private static Task<MovementRestrictionVolume[]> ReadRestrictionVolumesAsync(uint territory, CancellationToken token) =>
        Svc.Framework.RunOnFrameworkThread(() => MountAccess.ReadActiveRestrictionVolumes(territory)).WaitAsync(token);

    private async Task<RestrictedFlightLanding?> FindRestrictedFlightLandingAsync(uint territory, Vector3 start, Vector3 goal,
        Vector3 segmentStart, Vector3 entry, MovementRestrictionVolume[] volumes, CancellationToken token)
    {
        var segment = entry - segmentStart;
        var length = segment.Length();
        if (length < 0.1f || !await localNavigation.WaitForLandingMeshAsync(territory, token).ConfigureAwait(false))
            return null;

        RestrictedFlightLanding? best = null;
        float bestCost = float.PositiveInfinity;
        foreach (var offset in new[] { 3f, 10f })
        {
            var probe = entry - segment * (MathF.Min(offset, length) / length) + Vector3.UnitY * 2f;
            var floor = await Svc.Framework.RunOnFrameworkThread(() => FindFloorUnder(probe)).WaitAsync(token).ConfigureAwait(false);
            if (floor is not { } ground || Vector3.DistanceSquared(start, ground) < 100f)
                continue;
            var hover = ground + Vector3.UnitY * WalkingPathValidation.NpcLandingHoverHeight;
            if (MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Flight, ground, [hover]) is not null)
                continue;
            var walk = await FindCompleteWalkingPathAsync(ground, goal, token).ConfigureAwait(false);
            if (walk.Count == 0)
                continue;
            var flight = await localNavigation.Pathfind(start, hover, fly: true, token).ConfigureAwait(false);
            var last = WalkingPathValidation.LastMeasuredIndex(flight, hover);
            if (last < 0 || Vector3.DistanceSquared(flight[last], hover) > 0.5f * 0.5f ||
                MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Flight, start, flight) is not null)
                continue;
            var canMount = PlanningOptions.UseMount &&
                           MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Mount, ground, walk) is null;
            var candidate = new RestrictedFlightLanding(hover, ground, RouteLength.Measure(flight, start, hover),
                RouteLength.Measure(walk, ground, goal), canMount);
            float cost = candidate.FlightLength / TravelCost.FlySpeed + candidate.GroundTravel(territory).Cost;
            if (cost >= bestCost) continue;
            bestCost = cost;
            best = candidate;
        }
        return best;
    }

    private async Task<bool> MeasureRemoteWalksAsync(FlightRouteChecks checks, uint current, Navigation.RemoteWalkSettings remote, CancellationToken token)
    {
        if (checks.PlannedWalks.Count == 0) return false;
        var pending = checks.PendingRemoteWalks(current);
        if (pending.Length == 0) return false;
        var results = new MappingTheRealm.Ground.Search.RemoteWalkResult[pending.Length];
        var flights = new float?[pending.Length];
        var exitFloors = new Vector3[pending.Length][];
        var requested = checks.Planned.ToHashSet();
        token.ThrowIfCancellationRequested();
        var groups = Enumerable.Range(0, pending.Length)
            .Where(i => !remote.Disabled.Contains(pending[i].Leg.TerritoryId) || requested.Contains(pending[i].Leg))
            .GroupBy(i => pending[i].Leg.TerritoryId).ToArray();

        if (groups.Length > 0 && localNavigation.Ground is { } ground)
            await Task.Run(() => Parallel.For(0, groups.Length, new ParallelOptions
            {
                CancellationToken = token, MaxDegreeOfParallelism = remote.Workers
            }, group =>
            {
                var territory = groups[group].Key;
                try
                {
                    if (!remote.Disabled.Contains(territory) && ground.RemoteCache(territory, token) is { } cache)
                    {
                        var mesh = group == 0 ? ground.RemoteWindow : new MappingTheRealm.Ground.Search.RemoteGround();
                        foreach (var index in groups[group])
                        {
                            var (leg, _, resolveFloor) = pending[index];
                            var radius = pending[index].ApproachRadius ??
                                (pending[index].ExactEndpoints ? 0 : Navigation.Terrain.GroundRoutes.InteractionRadius);
                            results[index] = mesh.Measure(cache.Path, cache.Header, cache.SeamTolerance,
                                leg.From, leg.To, resolveFloor, token, radius);
                            if (checks.PlannedZoneExits.TryGetValue(leg, out var exitId) &&
                                TravelData.GetExitRanges().TryGetValue(exitId, out var exit))
                                exitFloors[index] = MappingTheRealm.Ground.Search.RemoteGround.FloorsInside(cache.Path, cache.Header,
                                    cache.SeamTolerance, exit.Position, MathF.Min(exit.Scale.X, exit.Scale.Z), exit.Scale.Y, token);
                        }
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Svc.Log.Warning(exception, "Remote ground unavailable for territory {Territory}", territory);
                }

                bool NeedsFlight(int i) => requested.Contains(pending[i].Leg) &&
                    (!pending[i].ResolveFloor || results[i].ResolvedFloor.HasValue);
                if (!groups[group].Any(NeedsFlight)) return;
                try
                {
                    using var volume = ground.OpenRemoteFlight(territory, token);
                    if (volume == null) return;
                    foreach (int i in groups[group].Where(NeedsFlight))
                    {
                        var leg = pending[i].Leg;
                        bool unfinished;
                        flights[i] = exitFloors[i] is { Length: > 0 } floors
                            ? volume.MeasureToAny(leg.From, floors, out unfinished, token)
                            : volume.Measure(leg.From, results[i].ResolvedFloor ?? leg.To, out unfinished, token);
                        if (!unfinished) continue;
                        if (pending[i].ResolveFloor && results[i].ResolvedFloor is { } floor)
                            flights[i] = Vector3.Distance(leg.From, floor);
                        Svc.Log.Information("Remote flight T{Territory} {From} to {To}: stopped at the step limit, straight distance {Length:F2}",
                            territory, leg.From, leg.To, flights[i]);
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    Svc.Log.Debug(exception, "Remote flight unavailable for territory {Territory}", territory);
                }
            }), token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        for (int i = 0; i < pending.Length; i++)
        {
            var planned = pending[i];
            var leg = planned.Leg;
            var result = results[i];
            var distance = result.Disconnected && !remote.Jumps ? float.PositiveInfinity : result.Length;
            if (result.ReachedApproach && planned.ApproachRadius is { } radius) distance += radius;
            if (result.LowerBound is { } bound) checks.RemoteWalkBounds[planned] = bound;
            if (result.CoveredStart) checks.CoveredStarts.Add(planned);
            RouteMetrics.Current.Value?.Search(distance is >= 0 and < float.PositiveInfinity);
            checks.RemoteWalks.Add(planned, distance);
            if (flights[i] is { } length)
            {
                checks.RemoteFlights.Add(planned, length);
                Svc.Log.Debug("Remote flight T{Territory} {From} to {To}: {Length:F2}", leg.TerritoryId, leg.From,
                    result.ResolvedFloor ?? leg.To, length);
            }
            Svc.Log.Information("Remote walk T{Territory} {From} to {To}: direct {Direct:F2}, mesh {Distance}",
                leg.TerritoryId, leg.From, leg.To, Vector3.Distance(leg.From,leg.To), distance?.ToString("F2") ?? (result.LowerBound is { } min ? $">= {min:F2}" : "unavailable"));
        }
        return true;
    }

    private async Task<bool> RejectNearbyLocalTeleportAsync(
        FlightRouteChecks checks, uint territory, Vector3 origin, CancellationToken token)
    {
        if (checks.PlannedLocalTeleport is not { } teleport || teleport.From.TerritoryId != territory)
            return false;
        var minimumDistance = PlanningOptions.MinimumTeleportDistance;
        var straightLine = Vector3.Distance(origin, teleport.To.Position);
        var canBeBelowMinimum = TeleportTiming.IsBelowMinimumDistance(straightLine, minimumDistance);
        if (!canBeBelowMinimum && !WorldTravel.MappingNavigator.TravelCostModel.WalkingBeatsTeleport(straightLine))
            return false;

        var key = (teleport.MetadataId, territory, origin);
        if (checks.LocalTeleportChecks.ContainsKey(key) ||
            !await Svc.Framework.RunOnFrameworkThread(() => !disposed && Svc.ClientState.TerritoryType == territory)
                .WaitAsync(token).ConfigureAwait(false))
            return false;

        var walk = await FindDirectPath(origin, teleport.To.Position, token).ConfigureAwait(false);
        var walkingIsFaster = walk.Length is { } length && WorldTravel.MappingNavigator.TravelCostModel.WalkingBeatsTeleport(length);
        var tooClose = TeleportTiming.IsBelowMinimumDistance(walk.Length, minimumDistance);
        float? flightLength = null;
        if (canBeBelowMinimum && !tooClose && !walkingIsFaster)
        {
            flightLength = await FindDirectFlightLengthAsync(territory, origin, teleport.To.Position, token,
                respectMinimumMountDistance: false).ConfigureAwait(false);
            tooClose = TeleportTiming.IsBelowMinimumDistance(flightLength, minimumDistance);
        }
        var skipTeleport = walkingIsFaster || tooClose;
        checks.LocalTeleportChecks.Add(key, skipTeleport);
        if (skipTeleport)
        {
            var reason = walkingIsFaster ? "Walking is faster than teleporting." : "The approach is shorter than the minimum teleport distance.";
            if (QueryOptions.Value == null) ActiveReport?.Record("Nearby teleport skipped",
                $"{teleport.Mode} {teleport.MetadataId}. {reason} Walk {walk.Length:F1} m, flight {flightLength:F1} m, minimum {minimumDistance} m.",
                updateStatus: false);
            Svc.Log.Debug("MappingTheRealm skipped nearby teleport to aetheryte {AetheryteId}; walk {Walk:F1}, flight {Flight:F1}, minimum {Minimum}",
                teleport.MetadataId, walk.Length, flightLength, minimumDistance);
        }
        return skipTeleport;
    }

    private async Task<bool> RejectIncompleteFlightAsync(FlightRouteChecks checks, uint territory, CancellationToken token)
    {
        if (checks.RejectDomeCrossing(territory, localNavigation.IsDivePosition))
            return true;
        foreach (var leg in checks.Planned)
        {
            if (leg.TerritoryId != territory || checks.Confirmed.Contains(leg))
                continue;
            if (!await Svc.Framework.RunOnFrameworkThread(() => !disposed && Svc.ClientState.TerritoryType == territory)
                .WaitAsync(token).ConfigureAwait(false))
                return false;
            var diving = localNavigation.IsDivePosition(leg.From);
            float? length = null;
            if (diving && checks.PlannedSameZoneExits.TryGetValue(leg, out var exitId) && exitId != 0)
                length = await MeasureExitFlightAsync(exitId).ConfigureAwait(false);
            else if (!checks.IsDryArrival(leg, localNavigation.IsDivePosition))
            {
                if (!diving && checks.PlannedZoneExits.TryGetValue(leg, out var zoneExit))
                    length = await MeasureExitFlightAsync(zoneExit).ConfigureAwait(false);
                length ??= await MeasureGoalFlightAsync(territory, leg.From, leg.To, token, checks: checks).ConfigureAwait(false);
            }

            async Task<float?> MeasureExitFlightAsync(uint exit)
            {
                var path = await localNavigation.Pathfind(leg.From, leg.To, fly: true, token, exit).ConfigureAwait(false);
                return path.Count != 0 && MovementRestrictionVolume.FindFirst(
                    checks.Restrictions, MovementRestriction.Flight, leg.From, path) is null
                    ? RouteLength.Measure(path, leg.From, diving ? leg.To : path[^1]) : null;
            }
            if (length is { } distance && float.IsFinite(distance))
            {
                if (checks.Landings.ContainsKey(leg))
                    return true;
                checks.Confirmed.Add(leg);
                if (diving || checks.HasLocalWarp)
                {
                    checks.FlightLengths[leg] = distance;
                    return true;
                }
                continue;
            }

            var ground = await FindDirectPath(leg.From, leg.To, token).ConfigureAwait(false);
            checks.GroundAlternatives.Add(leg, ground.Length);
            ActiveReport?.Record("Planned flight rejected",
                $"No complete eligible flight from {leg.From} to {leg.To}. Walking alternative length {ground.Length:F1} m.",
                updateStatus: false);
            Svc.Log.Debug("MappingTheRealm rejected incomplete flight in T{Territory} from {Start} to {Goal}",
                territory, leg.From, leg.To);
            return true;
        }
        return false;
    }

    private readonly Dictionary<FlightLeg, (MeasuredPath Path, object Areas, object? Collision)> measuredConnections = [];

    private MeasuredPath? MeasuredConnection(FlightLeg leg) =>
        measuredConnections.TryGetValue(leg, out var cached) &&
        ReferenceEquals(cached.Areas, localNavigation.AvoidanceAreas) &&
        ReferenceEquals(cached.Collision, localNavigation.Ground?.CollisionVersion()) &&
        localNavigation.IsCurrent(cached.Path) ? cached.Path : null;

    private async Task<bool> RepriceWarpCrossingAsync(FlightRouteChecks checks, uint territory, CancellationToken token)
    {
        if (checks.WarpApproach is not { } leg || leg.TerritoryId != territory ||
            !checks.WarpCrossings.TryAdd(leg, null)) return false;

        var areas = localNavigation.AvoidanceAreas;
        var collision = localNavigation.Ground?.CollisionVersion();
        var crossing = await FindDiveCrossingAsync(leg.From, leg.To, token, disconnectedOnly: true).ConfigureAwait(false);
        if (crossing == null) return false;

        var length = PriceCrossing(checks, leg, crossing);
        checks.WarpCrossings[leg] = length;
        if (ReferenceEquals(checks, routeFlightChecks))
        {
            measuredConnections[leg] = (crossing, areas, collision);
            ActiveReport?.Record("Measured dive to warp", $"{leg.From} to {leg.To}, {length:F1} m", updateStatus: false);
        }
        return true;
    }

    private async Task<bool> RepriceMountedLegAsync(FlightRouteChecks checks, uint territory, CancellationToken token)
    {
        if (!PlanningOptions.PlansJumps &&
            !checks.Restrictions.Any(volume => (volume.Restrictions & MovementRestriction.Mount) != 0))
            return false;
        foreach (var leg in checks.PlannedMounted)
        {
            if (leg.TerritoryId != territory || !checks.CheckedMounted.Add(leg))
                continue;
            var areas = localNavigation.AvoidanceAreas;
            var collision = localNavigation.Ground?.CollisionVersion();
            var began = System.Diagnostics.Stopwatch.GetTimestamp();
            var cached = ReferenceEquals(checks, routeFlightChecks) ? MeasuredConnection(leg) : null;
            var path = cached ?? await FindCompleteWalkingPathAsync(leg.From, leg.To, token).ConfigureAwait(false);
            if (path.Count == 0) continue;
            if (ReferenceEquals(checks, routeFlightChecks) && path is MeasuredPath { HasMeasuredGroundEnd: true } complete)
            {
                measuredConnections[leg] = (complete, areas, collision);
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(began);
                if (elapsed.TotalSeconds >= 1)
                    ActiveReport?.Record("Measured ground connection", $"{leg.From} to {leg.To} in {elapsed.TotalSeconds:F2}s", updateStatus: false);
            }
            var length = RouteLength.Measure(path, leg.From, leg.To);
            bool Restricted(List<Vector3> points) =>
                MovementRestrictionVolume.FindFirst(checks.Restrictions, MovementRestriction.Mount, leg.From, points) != null;
            if (!Restricted(path))
            {
                if (path is not MeasuredPath measured || measured.Route is GroundRoute { Ride: true }) continue;
                var takeoff = RouteCursor.DistanceToTransfer(leg.From, CollectionsMarshal.AsSpan(measured.Route));
                if (!float.IsFinite(takeoff)) continue;
                var walk = await FindCompleteWalkingPathAsync(leg.From, leg.To, token, walkOnly: true).ConfigureAwait(false);
                float? detour = walk.Count > 0 && !Restricted(walk)
                    ? RouteLength.Measure(walk, leg.From, leg.To) : null;
                var approach = Math.Clamp(takeoff - RouteCursor.PreparationDistance, 0, length);
                checks.Transfers[leg] = new(length, approach, detour);
                Svc.Log.Debug("Ground alternatives from {Start} to {End}: {Length} m via transfer, {Approach} m rideable, {Detour} m without transfers",
                    leg.From, leg.To, length, approach, detour);
                return true;
            }
            checks.FootAlternatives[leg] = length;
            ActiveReport?.Record("Planned mounted leg crosses a restricted subarea",
                $"From {leg.From} to {leg.To}. Checking a route on foot.", updateStatus: false);
            return true;
        }
        return false;
    }
}
