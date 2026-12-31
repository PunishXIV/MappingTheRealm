using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor : IDisposable
{
    internal Task<WorldTravel.Connection[]> NetworkAsync(uint territory, CancellationToken token) =>
        RunSnapshotQueryAsync(territory, Vector3.Zero, TravelData.Network, token);

    internal Task<uint[]> GetTravelDestinationsAsync(uint territory, CancellationToken token) =>
        RunSnapshotQueryAsync(territory, Vector3.Zero, core.GetTravelDestinations, token);

    public async Task<CoreTravelStep[]> PreviewRouteAsync(
        uint goalTerritoryId, Vector3? goal, CancellationToken cancellationToken = default, Vector3? origin = null)
    {
        var start = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var player = Svc.Objects.LocalPlayer ?? throw new InvalidOperationException("The local player is not available.");
            LogRouteSnapshot("preview");
            return (Territory: Svc.ClientState.TerritoryType, Position: origin ?? player.Position);
        }).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (start.Territory == goalTerritoryId &&
            (goal is null || Vector3.DistanceSquared(start.Position, goal.Value) < 1f))
            return [];

        CoreTravelStep[] preview = [];
        await SprintWaitFilter.PlanAsync(null, async () =>
            (preview = await PreviewFromAsync(start, goalTerritoryId, goal, cancellationToken).ConfigureAwait(false)).Length != 0)
            .ConfigureAwait(false);
        return preview;
    }

    private async Task<CoreTravelStep[]> PreviewFromAsync(
        (uint Territory, Vector3 Position) start, uint goalTerritoryId, Vector3? goal, CancellationToken cancellationToken)
    {
        float? directFlightLength = null;
        var flightChecks = new FlightRouteChecks { Restrictions = await ReadRestrictionVolumesAsync(start.Territory, cancellationToken).ConfigureAwait(false) };
        float? directWalkLength = null;
        bool? directWalkReachable = null;
        MeasuredPath? directPath = null;
        var collision = localNavigation.Ground?.CollisionVersion();
        var areas = localNavigation.AvoidanceAreas;
        if (goal is { } flightGoal && start.Territory == goalTerritoryId && (useFlight || localNavigation.DiveScene() != null))
        {
            var directWalk = await FindDirectPath(start.Position, flightGoal, cancellationToken).ConfigureAwait(false);
            directWalkReachable = directWalk.Reachable;
            directWalkLength = directWalk.Length;
            directPath = directWalk.Path;
            if (useFlight)
                directFlightLength = await FindDirectFlightLengthAsync(start.Territory, start.Position, flightGoal, cancellationToken,
                    checks: flightChecks, recordFailure: directWalkReachable.HasValue, walkLength: directWalkLength)
                    .ConfigureAwait(false);
            if (directFlightLength.HasValue)
                flightChecks.Confirmed.Add(new(start.Territory, start.Position, flightGoal));
            else if (directWalkReachable == false &&
                await FindDiveCrossingAsync(start.Position, flightGoal, cancellationToken).ConfigureAwait(false) is { } crossing)
            {
                directPath = crossing;
                directWalkReachable = true;
                directWalkLength = PriceCrossing(flightChecks, new(start.Territory, start.Position, flightGoal), crossing);
            }
        }
        List<PathStep> steps = [];
        int[] dependencies = [];
        var found = await BeginRouteWithLiveChecksAsync(start.Territory, start.Position, goalTerritoryId, goal,
            directWalkReachable, (snapshot, starts, goals, direct) =>
            {
                (steps, dependencies) = core.PreviewCandidate(snapshot, start.Territory, start.Position, goalTerritoryId,
                    goal, starts, goals, direct, directFlightLength, directWalkLength);
                return steps.Count != 0;
            }, cancellationToken, flightChecks, () => dependencies).ConfigureAwait(false);
        var stale = await Svc.Framework.RunOnFrameworkThread(RouteMetrics.Timed(() =>
            disposed || Svc.ClientState.TerritoryType != start.Territory, "PreviewTerritoryCheck")).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (stale) throw new InvalidOperationException("The starting territory changed during the route preview.");
        if (found && goal is { } previewGoal)
            Svc.Log.Information("Preview T{Territory} {Goal} via {Legs}, measured remote walks {Measured}/{Total}",
                goalTerritoryId, previewGoal, string.Join(", ",steps.Select(s => $"{s.Mode} {s.MetadataId} {s.Cost:F1}s")),
                flightChecks.RemoteWalks.Count(p => p.Value.HasValue), flightChecks.RemoteWalks.Count);
        if (!found) return [];
        var result = MappingTheRealmCore.ConvertSteps(steps);
        if (result is [var leg] && goal is { } point && leg.IsDirectWalk(start.Position, point) && collision != null &&
            directPath is { Route: Navigation.Movement.GroundRoute { Snapshot: { } mesh } route, HasMeasuredGroundEnd: true } &&
            Vector3.DistanceSquared(directPath[^1], leg.PreviewDestination) <= 9 && localNavigation.IsCurrent(directPath))
        {
            var length = RouteLength.Measure(directPath, leg.From, directPath[^1]);
            result[0] = leg with { WalkPreview = new(leg.PreviewDestination, directPath.Prepend(leg.From).ToArray(),
                length, new(mesh), collision, areas, route.FurnitureVersion) };
        }
        return result;
    }

    private async Task<bool> BeginPathToTerritoryAsync(
        uint startTerritoryId,
        Vector3 start,
        uint targetTerritoryId,
        CancellationToken cancellationToken,
        ulong excludedWarp,
        TerritoryApproach? approachArea)
    {
        if (routeFlightChecks is { } checks)
            checks.Restrictions = await ReadRestrictionVolumesAsync(startTerritoryId, cancellationToken).ConfigureAwait(false);
        var started = await BeginRouteWithLiveChecksAsync(
            startTerritoryId, start, targetTerritoryId, null, null,
            (snapshot, reachable, _, _) => core.BeginExecutionToTerritory(
                snapshot, startTerritoryId, start, targetTerritoryId, reachable, excludedWarp, approachArea),
            cancellationToken).ConfigureAwait(false);
        await ResetExecutionStateAsync(started, cancellationToken).ConfigureAwait(false);
        return started;
    }

    private static float PriceCrossing(FlightRouteChecks? checks, FlightLeg leg, MeasuredPath crossing)
    {
        var length = RouteLength.Measure(crossing, leg.From, leg.To);
        if (checks == null) return length;
        if (checks.FailedDirect?.Leg == leg) checks.FailedDirect = (leg, length);
        checks.CheckedMounted.Add(leg);
        if (MovementRestrictionVolume.FindFirst(checks.Restrictions, MovementRestriction.Mount, leg.From, crossing) != null)
            checks.FootAlternatives[leg] = length;
        return length;
    }

    private bool CheckFlightFirst(Vector3 start, Vector3 goal) =>
        !requireGroundTravel && useFlight &&
        Vector3.Distance(start, goal) > Math.Max(localWalkThreshold, minMountDistance) &&
        !localNavigation.IsDivePosition(start) && !localNavigation.IsDivePosition(goal);

    private sealed record VistaWalk(Vector3 Floor, MeasuredPath Path, object Areas, object Collision);

    private async Task<bool> BeginPathAsync(
        uint startTerritoryId,
        Vector3 start,
        uint goalTerritoryId,
        Vector3 goal,
        CancellationToken cancellationToken,
        ulong excludedWarp,
        Predicate<Vector3>? areaContains, bool transportOnly, VistaWalk? vistaWalk)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var queryCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lock (reachabilityLock)
        {
            reachabilityCancellation?.Cancel();
            reachabilityCancellation = queryCancellation;
        }

        try
        {
            localDiveApproach = null;
            if (routeFlightChecks is { } checks)
                checks.Restrictions = await ReadRestrictionVolumesAsync(startTerritoryId, queryCancellation.Token).ConfigureAwait(false);
            bool? directGoalReachable = transportOnly ? false : null;
            Vector3? directWalkPartialEnd = null;
            float? directFlightLength = null;
            List<Vector3>? diveFlightPath = null;
            var diveFlightGoal = goal;
            float? directWalkLength = null;
            if (!transportOnly && goalTerritoryId == startTerritoryId &&
                startTerritoryId == Svc.ClientState.TerritoryType)
            {
                var alreadyComplete = await Svc.Framework.RunOnFrameworkThread(() =>
                    areaContains?.Invoke(Svc.Objects.LocalPlayer?.Position ?? start) ??
                    IsLocalGoalComplete(startTerritoryId, start, goal));
                if (alreadyComplete)
                {
                    var completed = await RunSnapshotQueryAsync(
                        startTerritoryId,
                        start,
                        _ =>
                        {
                            core.BeginCompletedExecution();
                            return true;
                        },
                        queryCancellation.Token,
                        (result, token) => ValidateExecutionStartAsync(
                            startTerritoryId, result, token)).ConfigureAwait(false);
                    await ResetExecutionStateAsync(completed, queryCancellation.Token).ConfigureAwait(false);
                    return completed;
                }

                var terminal = IsTerminalInteractable(goalTerritoryId, goal);
                bool airborneNpc = false;
                if (terminal && areaContains is null && !requireGroundTravel &&
                    await Svc.Framework.RunOnFrameworkThread(() =>
                    {
                        if (Svc.Condition[ConditionFlag.Diving] || Svc.Condition[ConditionFlag.Swimming] ||
                            !Svc.Condition[ConditionFlag.InFlight] || Svc.Objects.LocalPlayer is not { } player ||
                            GetTerminalInteractionTarget() is not { } target) return false;
                        airborneNpc = useFlight && target.ObjectKind == ObjectKind.EventNpc;
                        return GetInteractionLandingFloor(target, terminalInteractableRange, null) is { CanDescend: true } landing &&
                            IsTerminalInteractionReady(player.Position, null, allowFlying: true) &&
                            (terminalInteractableRange <= 0 ||
                             Vector3.DistanceSquared(target.Position, landing.Floor) <= terminalInteractableRange * terminalInteractableRange);
                    })
                        .WaitAsync(queryCancellation.Token).ConfigureAwait(false))
                {
                    var startedLanding = await RunSnapshotQueryAsync(startTerritoryId, start,
                        snapshot => core.BeginLocalExecution(snapshot, startTerritoryId, start, goal, 0f),
                        queryCancellation.Token,
                        (result, token) => ValidateExecutionStartAsync(startTerritoryId, result, token)).ConfigureAwait(false);
                    await ResetExecutionStateAsync(startedLanding, queryCancellation.Token).ConfigureAwait(false);
                    if (startedLanding)
                        Svc.Log.Information("MappingTheRealm planned to land in place within interaction range of object {BaseId}",
                            terminalInteractableBaseId);
                    return startedLanding;
                }
                if (terminal && excludedWarp != 0 && (uint)excludedWarp == 0 &&
                    await TryBeginDryInteractionApproachAsync(startTerritoryId, start, goal, queryCancellation.Token)
                        .ConfigureAwait(false))
                    return true;
                var crystalApproach = terminal ? core.GetAetheryteApproach(goalTerritoryId, terminalInteractableBaseId) : null;
                var walkToDoor = terminal && terminalInteractableBaseId == EstateEntrance && terminalInteractableRange == 0 &&
                    Vector3.Distance(start, goal) <= localWalkThreshold;
                var interactionApproach = crystalApproach.HasValue || walkToDoor
                    ? await FindLocalInteractionApproachAsync(start, null, crystalApproach, queryCancellation.Token,
                        walkToDoor: walkToDoor).ConfigureAwait(false)
                    : null;
                if (airborneNpc && crystalApproach is null)
                    interactionApproach = await TryNpcLandingAsync(start, queryCancellation.Token).ConfigureAwait(false);
                var checkedFlight = (!terminal || areaContains is null) && interactionApproach is null && crystalApproach is null &&
                    (terminal || localNavigation.IsReady) &&
                    routeFlightChecks != null &&
                    !routeFlightChecks.GroundAlternatives.ContainsKey(new(startTerritoryId, start, goal)) &&
                    CheckFlightFirst(start, goal);
                if (checkedFlight)
                    directFlightLength = await FindDirectFlightLengthAsync(startTerritoryId, start, goal, queryCancellation.Token,
                        checks: routeFlightChecks, recordFailure: !terminal).ConfigureAwait(false);
                if (directFlightLength is { } flight &&
                    routeFlightChecks?.Landings.ContainsKey(new(startTerritoryId, start, goal)) == false &&
                    WalkingPathValidation.FlightBeatsGround(goal - start, terminal ? terminalInteractableRange : null, flight))
                    directGoalReachable = false;
                else if (vistaWalk is { } finish && Vector3.DistanceSquared(start, finish.Floor) <= 0.25f * 0.25f &&
                    ReferenceEquals(finish.Areas, localNavigation.AvoidanceAreas) &&
                    ReferenceEquals(finish.Collision, localNavigation.Ground?.CollisionVersion()) &&
                    localNavigation.IsCurrent(finish.Path))
                {
                    plannedWalk = (start, goal, finish.Path);
                    directWalkLength = RouteLength.Measure(finish.Path, start, goal);
                    directGoalReachable = true;
                }
                else if (interactionApproach is null)
                {
                    var areas = localNavigation.AvoidanceAreas;
                    var collision = localNavigation.Ground?.CollisionVersion();
                    var directPath = await FindDirectPath(start, goal, queryCancellation.Token).ConfigureAwait(false);
                    if (directPath.Path is { HasMeasuredGroundEnd: true } complete)
                        measuredConnections[new(startTerritoryId, start, goal)] = (complete, areas, collision);
                    directGoalReachable = directPath.Reachable;
                    directWalkLength = directPath.Length;
                    if (areaContains != null && requireUnmountedTravel && requireGroundTravel &&
                        directPath.Path is { HasMeasuredGroundEnd: true } measured)
                        plannedWalk = (start, goal, measured);
                    if (checkedFlight && routeFlightChecks?.FailedDirect is { } failed)
                        routeFlightChecks.FailedDirect = directGoalReachable.HasValue ? (failed.Leg, directWalkLength) : null;
                    directWalkPartialEnd = directPath.PartialEnd;
                    if (directGoalReachable != true &&
                        await TryBeginDiveApproachAsync(startTerritoryId, start, goal, queryCancellation.Token,
                                path => diveFlightPath = path)
                            .ConfigureAwait(false))
                        return true;
                    if (terminal && directPath.Reachable == false)
                    {
                        if (directPath.PartialEnd is { } end && directPath.PartialLength is { } partialLength &&
                            await Svc.Framework.RunOnFrameworkThread(() => IsWalkableInteractionApproach(end, crystalApproach?.Y))
                                .WaitAsync(queryCancellation.Token).ConfigureAwait(false))
                            interactionApproach = (end, partialLength, false, false);
                        else
                            interactionApproach = await FindLocalInteractionApproachAsync(start, directPath.PartialEnd, crystalApproach,
                                    queryCancellation.Token, retryCrystal: crystalApproach.HasValue, landingChecked: airborneNpc)
                                .ConfigureAwait(false);
                    }
                }

                if (interactionApproach is { } approach)
                {
                    if (approach.UsesPlacement || crystalApproach.HasValue)
                    {
                        localInteractionApproach = approach.Position;
                        Svc.Log.Information("MappingTheRealm planning to reachable ground {Approach} near interactable {BaseId} at {Goal}",
                            approach.Position, terminalInteractableBaseId, goal);
                        goal = approach.Position;
                        checkedFlight = checkedFlight && !approach.Flying && directFlightLength is null &&
                            await Svc.Framework.RunOnFrameworkThread(() => IsTerminalNpc(GetTerminalInteractionTarget()))
                                .WaitAsync(queryCancellation.Token).ConfigureAwait(false);
                        if (checkedFlight && routeFlightChecks != null)
                            routeFlightChecks.FailedDirect = (new(startTerritoryId, start, goal), approach.Length);
                        directFlightLength = null;
                        directGoalReachable = approach.Flying ? null : true;
                        directWalkLength = approach.Flying ? null : approach.Length;
                        if (approach.Flying && useFlight)
                            directFlightLength = approach.Length;
                    }
                    else
                    {
                        var startedApproach = await RunSnapshotQueryAsync(
                            startTerritoryId, start,
                            snapshot => core.BeginLocalExecution(snapshot, startTerritoryId, start, approach.Position, approach.Length),
                            queryCancellation.Token,
                            (result, token) => ValidateExecutionStartAsync(startTerritoryId, result, token)).ConfigureAwait(false);
                        if (startedApproach)
                        {
                            localInteractionApproach = approach.Position;
                            Svc.Log.Information("MappingTheRealm selected reachable ground {Approach} near interactable {BaseId} at {Goal}",
                                approach.Position, terminalInteractableBaseId, goal);
                        }
                        await ResetExecutionStateAsync(startedApproach, queryCancellation.Token).ConfigureAwait(false);
                        return startedApproach;
                    }
                }

                if (!checkedFlight || diveFlightPath != null)
                    directFlightLength ??= await FindDirectFlightLengthAsync(startTerritoryId, start, goal, queryCancellation.Token,
                        goal == diveFlightGoal ? diveFlightPath : null, checks: routeFlightChecks,
                        recordFailure: directGoalReachable.HasValue, walkLength: directWalkLength)
                    .ConfigureAwait(false);
                if (terminal && directFlightLength is null && directGoalReachable == false && interactionApproach is null &&
                    !walkToDoor && crystalApproach is null && useFlight && !requireGroundTravel &&
                    await FindObjectFlightApproachAsync(start, goal, queryCancellation.Token).ConfigureAwait(false) is { } landing)
                {
                    goal = landing.Floor;
                    localInteractionApproach = goal;
                    directFlightLength = landing.Length;
                    directWalkPartialEnd = null;
                }
                if (directFlightLength.HasValue)
                    routeFlightChecks?.Confirmed.Add(new(startTerritoryId, start, goal));
                if (directGoalReachable == false && directFlightLength == null && !terminal &&
                    interactionApproach == null && vistaWalk == null &&
                    await FindDiveCrossingAsync(start, goal, queryCancellation.Token).ConfigureAwait(false) is { } crossing)
                {
                    directGoalReachable = true;
                    directWalkLength = PriceCrossing(routeFlightChecks, new(startTerritoryId, start, goal), crossing);
                    plannedWalk = (start, goal, crossing);
                    ActiveReport?.Record("Measured dive crossing", $"Combined distance {directWalkLength:F1} m", updateStatus: false);
                }
                var endpointDistance = Vector3.Distance(start, goal);
                if (directFlightLength is null && directWalkLength is { } length &&
                    (endpointDistance <= localWalkThreshold && length <= localWalkThreshold ||
                     requireGroundTravel && requireUnmountedTravel && vistaWalk != null && plannedWalk != null))
                {
                    var startedLocal = await RunSnapshotQueryAsync(
                        startTerritoryId,
                        start,
                        snapshot => core.BeginLocalExecution(
                            snapshot, startTerritoryId, start, goal, length),
                        queryCancellation.Token,
                        (result, token) => ValidateExecutionStartAsync(
                            startTerritoryId, result, token)).ConfigureAwait(false);
                    if (startedLocal)
                    {
                        RecordRouteActivity("Selected direct local route",
                            $"Walking path is {length:F1} m.");
                        Svc.Log.Information(
                            "MappingTheRealm selected direct local route: {Length:F1} m", length);
                    }
                    await ResetExecutionStateAsync(startedLocal, queryCancellation.Token).ConfigureAwait(false);
                    return startedLocal;
                }

            }

            var wksDiagnostics = await Svc.Framework.RunOnFrameworkThread(() =>
                disposed ? string.Empty : core.GetWksRuntimeDiagnostics(startTerritoryId));
            if (!string.IsNullOrEmpty(wksDiagnostics))
                Svc.Log.Information("MappingTheRealm WKS runtime: {Diagnostics}", wksDiagnostics);

            var started = await BeginRouteWithLiveChecksAsync(
                startTerritoryId, start, goalTerritoryId, goal, directGoalReachable,
                (snapshot, reachable, goalReachable, directReachable) => core.BeginExecution(
                    snapshot, startTerritoryId, start, goalTerritoryId, goal,
                    reachable, goalReachable, directReachable, directFlightLength, directWalkLength, excludedWarp),
                queryCancellation.Token).ConfigureAwait(false);
            if (!started)
                Svc.Log.Information("MappingTheRealm no-route checks: direct walk={Walk}, partial endpoint={PartialEnd}, direct flight length={FlightLength}, flight enabled={FlightEnabled}, interactable={BaseId}, local approach={Approach}",
                    directGoalReachable, directWalkPartialEnd, directFlightLength, useFlight, terminalInteractableBaseId, localInteractionApproach);
            await ResetExecutionStateAsync(started, queryCancellation.Token).ConfigureAwait(false);
            return started;
        }
        finally
        {
            lock (reachabilityLock)
            {
                if (ReferenceEquals(reachabilityCancellation, queryCancellation))
                    reachabilityCancellation = null;
            }
            queryCancellation.Dispose();
        }
    }

    private bool IsLocalGoalComplete(uint territoryId, Vector3 start, Vector3 goal)
    {
        if (IsTerminalInteractable(territoryId, goal))
            return IsTerminalInteractionReady(Svc.Objects.LocalPlayer?.Position ?? start, "local precheck",
                logRejected: true, allowDiving: localNavigation.IsDivePosition(goal));
        return Vector3.DistanceSquared(start, goal) <= 1.5f * 1.5f;
    }

    private async Task<bool> ValidateExecutionStartAsync(
        uint startTerritoryId,
        bool result,
        CancellationToken token)
    {
        if (!result)
            return false;
        var stale = await Svc.Framework.RunOnFrameworkThread(() =>
                disposed || Svc.ClientState.TerritoryType != startTerritoryId)
            .WaitAsync(token).ConfigureAwait(false);
        if (!stale)
            return true;
        core.CancelExecution();
        return false;
    }

    private readonly record struct PlanningSnapshot(RuntimeQueryContext Runtime, Navigation.RemoteWalkSettings Remote);

    private PlanningSnapshot CapturePlanningSnapshot(uint territory, Vector3 start, FlightRouteChecks? checks,
        uint? destination = null, bool report = false) =>
        new(destination.HasValue ? CaptureRouteOrigin(territory, start, destination.Value, report) : core.CaptureRuntimeSnapshot(territory, start),
            checks == null ? default : Navigation.NavigationPreferences.Current.Ground.CaptureRemoteWalks(PlanningOptions.UseJumps, PlanningOptions.JumpsRequested));

    private async Task<T> RunSnapshotQueryAsync<T>(
        uint startTerritoryId,
        Vector3 start,
        Func<RuntimeQueryContext, T> query,
        CancellationToken cancellationToken,
        Func<T, CancellationToken, Task<T>>? validate = null,
        FlightRouteChecks? flightChecks = null, PlanningSnapshot? captured = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, queryLifetime.Token);
        var admission = coreQueryGate.WaitAsync(linked.Token);
        if (!admission.IsCompletedSuccessfully) captured = null;
        await admission.ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            var (snapshot, remote) = captured ?? await Svc.Framework.RunOnFrameworkThread(RouteMetrics.Timed(() =>
            {
                linked.Token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed, this);
                return CapturePlanningSnapshot(startTerritoryId, start, flightChecks);
            })).ConfigureAwait(false);
            var confirmedSnapshot = await ConfirmTeleportAvailabilityAsync(snapshot, linked.Token).ConfigureAwait(false);
            var result = await RunFlightCheckedQueryAsync(confirmedSnapshot, startTerritoryId, remote, flightChecks, query,
                linked.Token).ConfigureAwait(false);
            return validate is null
                ? result
                : await validate(result, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            coreQueryGate.Release();
        }
    }

    private async Task<T> RunFlightCheckedQueryAsync<T>(
        RuntimeQueryContext snapshot, uint territory, Navigation.RemoteWalkSettings remote, FlightRouteChecks? checks,
        Func<RuntimeQueryContext, T> query, CancellationToken token)
    {
        if (checks is not null)
        {
            snapshot.FlightChecks = checks;
            checks.TryRemoteWalks = true;
        }
        while (true)
        {
            token.ThrowIfCancellationRequested();
            checks?.ClearPlan();
            var result = await Task.Run(() => query(snapshot), token).ConfigureAwait(false);
            bool rejected = checks != null &&
                (await RejectNearbyLocalTeleportAsync(checks, territory, snapshot.PlayerPosition, token).ConfigureAwait(false) ||
                 await RejectIncompleteFlightAsync(checks, territory, token).ConfigureAwait(false) ||
                 await RepriceWarpCrossingAsync(checks, territory, token).ConfigureAwait(false) ||
                 await RepriceMountedLegAsync(checks, territory, token).ConfigureAwait(false));
            RouteMetrics.Current.Value?.Search(!rejected && result is not (null or false));
            if (rejected)
                continue;
            if (checks == null || !await MeasureRemoteWalksAsync(checks, territory, remote, token).ConfigureAwait(false))
                return result;
        }
    }

    private async Task<RuntimeQueryContext> ConfirmTeleportAvailabilityAsync(
        RuntimeQueryContext snapshot, CancellationToken token)
    {
        if (!PlanningOptions.UseAetherytes || !snapshot.TeleportBlocked)
            return snapshot;

        var territory = snapshot.CurrentTerritory;
        var position = snapshot.PlayerPosition;
        await Task.Delay(TeleportTiming.RestrictionConfirmation, token).ConfigureAwait(false);
        return await Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            return core.CaptureRuntimeSnapshot(territory, position);
        }).ConfigureAwait(false);
    }

}
