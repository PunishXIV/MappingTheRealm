using System;
using MappingTheRealm.WorldTravel.GameInterop;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm;

internal enum ActorSearch { Enpc, Eobj, Interactable }

internal sealed partial class RouteExecutor : IDisposable
{
    private readonly MappingTheRealmCore core;
    internal static readonly AsyncLocal<MappingConfiguration?> QueryOptions = new();
    private MappingConfiguration PlanningOptions => QueryOptions.Value ?? movementConfiguration;

    private void CheckTerritory(uint current, uint target)
    {
        if (movementConfiguration.StayInZone && current != target)
            throw new RouteFailure("ZoneChange", "The requested route would leave the current territory.");
    }

    internal MappingTheRealm.WorldTravel.MappingNavigator TravelData => core.TravelData;
    private readonly LocalNavigation localNavigation;
    private readonly HashSet<FlightLeg> rejectedFlights = [];
    private FlightRouteChecks? routeFlightChecks;
    private (FlightLeg Leg, MeasuredPath Path, object Areas, object? Ground)? initialFlight;
    private SprintReservations? sprintReservations;
    private int reserveSprintThrough = -1;
    private bool reportedSprintWait;
    private CancellationToken routeFlightToken;
    private uint mountId;
    private bool useMountRoulette;
    private bool useFlight;
    private bool requireGroundTravel;
    private bool requireUnmountedTravel;
    private bool useAethernet;
    private bool useAetherytes;
    private uint minMountDistance;
    private readonly float localWalkThreshold;
    private MappingCommand? activeCommand;
    private bool commandIssued;
    private DateTime commandStarted;
    private DateTime commandLastAttempt;
    private DateTime exitMoveStoppedAt;
    private int commandPhase;
    private volatile bool observedTransition;
    private volatile bool observedWksAttunement;
    private readonly object reachabilityLock = new();
    private CancellationTokenSource? reachabilityCancellation;
    private readonly SemaphoreSlim coreQueryGate = new(1, 1);
    private readonly CancellationTokenSource queryLifetime = new();
    private uint terminalInteractableBaseId;
    private uint[]? terminalInteractableBaseIds;
    private uint terminalInteractableTerritoryId;
    private Vector3 terminalInteractablePosition;
    private Vector3? localInteractionApproach;
    private float terminalInteractableRange;
    private volatile bool disposed;
    private TaskCompletionSource<uint>? routeCompletion;
    private int routeStopVersion;

    public bool IsExecuting { get; private set; }
    internal MappingCommand? CurrentCommand => activeCommand;
    internal CoreTravelStep[] CurrentRouteSteps { get; private set; } = [];
    internal int CurrentRouteStepIndex { get; private set; }
    public bool ClientStructsResolved => core.ClientStructsResolved;

    public RouteExecutor(LocalNavigation navigation, string gameDataPath, MappingConfiguration? configuration = null)
    {
        var effectiveConfiguration = configuration ?? new MappingConfiguration();
        localNavigation = navigation;
        localWalkThreshold = Math.Max(0, effectiveConfiguration.LocalWalkThreshold);
        core = new MappingTheRealmCore(gameDataPath, effectiveConfiguration);
        SetMovementConfiguration(effectiveConfiguration);
        Svc.Condition.ConditionChange += OnConditionChange;
        Svc.Toasts.ErrorToast += OnRouteErrorToast;
        Svc.Framework.Update += OnFrameworkUpdate;
    }

    internal void UpdateConfiguration(MappingConfiguration configuration)
    {
        rejectedFlights.Clear();
        teleportArrival = 0;
        SetMovementConfiguration(configuration);
    }

    private void SetMovementConfiguration(MappingConfiguration configuration)
    {
        MappingTheRealmCore.Configure(configuration);
        movementConfiguration = configuration;
        localNavigation.UseJumps = configuration.UseJumps;
        localNavigation.JumpsRequested = configuration.JumpsRequested;
        mountId = configuration.MountId;
        useMountRoulette = configuration.UseMountRoulette;
        useFlight = configuration.UseMount && configuration.UseFlight;
        requireGroundTravel = configuration.RequireGroundTravel;
        requireUnmountedTravel = configuration.RequireUnmountedTravel;
        useAethernet = configuration.UseAethernet;
        useAetherytes = configuration.UseAetherytes;
        minMountDistance = configuration.MinMountDistance;
    }

    public async Task PathToAsync(
        uint territoryId,
        Vector3 position,
        CancellationToken cancellationToken = default,
        float maxGroundSnapDistance = 0)
    {
        AreaGroundSearch.ValidateSnapDistance(maxGroundSnapDistance);
        if (maxGroundSnapDistance > 0)
        {
            ArgumentOutOfRangeException.ThrowIfZero(territoryId);
            await PathToAreaAsync(territoryId, position, maxGroundSnapDistance, true, cancellationToken,
                groundSnap: true).ConfigureAwait(false);
            return;
        }
        if (TryGetHousingDistrict(territoryId, out _))
            await EnsureDefaultHousingWardAsync(territoryId, cancellationToken)
                .ConfigureAwait(false);
        await PathToAsync(territoryId, position, 0, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<(bool ReachedDestination, uint TerritoryId, Vector3 Position)> PathToAllowPartialAsync(
        uint territoryId, Vector3 position, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfZero(territoryId);
        if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
            throw new ArgumentOutOfRangeException(nameof(position), position, "Position must be finite.");

        var (from, _) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
        if (!TerritoryAccess.AreEquivalent(from, territoryId))
        {
            try
            {
                await PathToAsync(territoryId, position, token).ConfigureAwait(false);
                return await ReadResultAsync().ConfigureAwait(false);
            }
            catch (RouteNotFoundException)
            {
                await PathToTerritoryAsync(territoryId, token, new TerritoryApproach(position, 0)).ConfigureAwait(false);
            }
        }

        try
        {
            await PathToAsync(territoryId, position, token).ConfigureAwait(false);
        }
        catch (RouteNotFoundException)
        {
            var (territory, origin) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
            if (!TerritoryAccess.AreEquivalent(territory, territoryId) || origin is not { } start)
                throw new RouteNotFoundException($"The live position in {TerritoryLabels.ForLog(territoryId)} is unavailable.");
            var path = await FindDirectPath(start, position, token).ConfigureAwait(false);
            if (path.PartialEnd is not { } endpoint || path.PartialLength is null ||
                !WalkingPathValidation.MakesPartialProgress(start, endpoint, position))
                throw new RouteNotFoundException($"No partial walking route makes progress toward {TerritoryLabels.ForLog(territoryId)} {position}.");

            await PathToAsync(territory, endpoint, 0, token).ConfigureAwait(false);
        }
        return await ReadResultAsync().ConfigureAwait(false);

        async Task<(bool ReachedDestination, uint TerritoryId, Vector3 Position)> ReadResultAsync()
        {
            var (territory, stop) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
            if (!TerritoryAccess.AreEquivalent(territory, territoryId) || stop is not { } actual)
                throw new InvalidOperationException("The player's stopping position in the destination territory is unavailable.");
            return (Vector3.DistanceSquared(actual, position) <= 1.5f * 1.5f, territory, actual);
        }
    }

    private sealed class RouteStepFailedException(string message, ulong unavailableWarp = 0, MappingCommandType? replanAfter = null,
        bool rejectedFlight = false, bool restrictionCleared = false, string code = "Failed")
        : RouteFailure(code, message)
    {
        internal ulong UnavailableWarp { get; } = unavailableWarp;
        internal MappingCommandType? ReplanAfter { get; } = replanAfter;
        internal bool RejectedFlight { get; } = rejectedFlight;
        internal bool RestrictionCleared { get; } = restrictionCleared;
    }

    private sealed class RouteNotFoundException(string message) : RouteFailure("NoRoute", message);
    internal sealed class AreaRouteNotFoundException(string message) : RouteFailure("NoRoute", message);

    internal async Task<bool> PathToVistaAsync(uint territory, Vector3 position, float radius, CancellationToken token, bool landForEmote = false)
    {
        try
        {
            await PathToAreaAsync(territory, position, radius, includeHeight: true, token, vista: true, landForEmote: landForEmote).ConfigureAwait(false);
            return true;
        }
        catch (AreaRouteNotFoundException)
        {
            RecordRouteActivity("Looking for a partial approach to the vista",
                "The route could not reach ground inside the vista.");
            var result = await PathToAllowPartialAsync(territory, position, token).ConfigureAwait(false);
            return AreaGroundSearch.InRange(result.Position, position, radius, includeHeight: true);
        }
        finally
        {
            localNavigation.SetVistaCrossing(null);
            localNavigation.SetVistaTargets(null);
        }
    }

    internal async Task PathToAreaAsync(uint territoryId, Vector3 center, float radius, bool includeHeight, CancellationToken token,
        bool vista = false, bool landForEmote = false, bool landAndDismount = false, ExploreBox? discovery = null,
        bool interactionApproach = false, bool groundSnap = false, bool retried = false)
    {
        if (!float.IsFinite(radius) || radius <= 0)
            throw new ArgumentOutOfRangeException(nameof(radius), radius, "Radius must be finite and positive.");
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(center.Z))
            throw new ArgumentOutOfRangeException(nameof(center), center, "Center must be finite.");

        if (!interactionApproach && !groundSnap) ActiveReport?.RecordArea(territoryId, center, radius, includeHeight);
        bool InRange(Vector3 point) => discovery?.Contains(point) ?? AreaGroundSearch.InRange(point, center, radius, includeHeight);
        bool AtApproach(Vector3 position, Vector3 target)
        {
            if (!InRange(position)) return false;
            if (landAndDismount)
                return IsGroundedForInteraction() || WalkingPathValidation.StaysOverInteractionFloor(position, target);
            return !vista || IsGroundedForInteraction() || AreaGroundSearch.InRange(position, target, 0.25f, includeHeight: false);
        }

        await PathToTerritoryAsync(territoryId, token, new TerritoryApproach(center, groundSnap ? 0 : radius, ResolveFloor: !includeHeight)).ConfigureAwait(false);
        var (start, arrived) = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            var position = Svc.Objects.LocalPlayer?.Position ??
                throw new InvalidOperationException("The local player is not available.");
            var ready = landAndDismount ? IsGroundedForInteraction() :
                !vista || Svc.Condition[ConditionFlag.Diving] || IsGroundedForInteraction();
            return (position, InRange(position) && ready);
        }).WaitAsync(token).ConfigureAwait(false);
        if (!groundSnap && arrived && (!landAndDismount || await FinishAreaAsync().ConfigureAwait(false))) return;

        async Task<bool> FinishAreaAsync()
        {
            await LandAndDismountAsync(territoryId, "the target area", token).ConfigureAwait(false);
            var (territory, position) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
            if (territory != territoryId || position is not { } current)
                throw new InvalidOperationException("The player left the destination territory while landing.");
            start = current;
            return InRange(current);
        }

        var stopVersion = Volatile.Read(ref routeStopVersion);
        var updates = await localNavigation.RefreshCollision("route start", token).ConfigureAwait(false);
        DateTime meshWait = default;
        Vector3? diveGoal = null;
        Vector3[]? candidates;
        while (true)
        {
            candidates = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested();
                if (Svc.ClientState.TerritoryType != territoryId)
                    throw new InvalidOperationException("The player left the destination territory before area ground could be resolved.");
                if (vista && localNavigation.DiveVistaGoal(center, radius) is { } water)
                {
                    diveGoal = water;
                    return Array.Empty<Vector3>();
                }
                if (!localNavigation.CanSampleArea(territoryId))
                {
                    localNavigation.CheckMeshWait(ref meshWait, $"area in {TerritoryLabels.ForLog(territoryId)}");
                    return null;
                }
                if (groundSnap)
                    return AreaGroundSearch.GroundSnapCandidates(start, center, radius, localNavigation.FindNearbyGround);
                return AreaGroundSearch.FindCandidates(start, center, radius, includeHeight, localNavigation.FindNearbyGround,
                    localNavigation.FindMapFlagFloor, preferCenter: vista,
                    findHeightMatchedFloor: vista ? point => localNavigation.FindLandableFloor(point + Vector3.UnitY * radius, 0.5f) : null);
            }).WaitAsync(token).ConfigureAwait(false);
            if (candidates is not null) break;
            await Task.Delay(250, token).ConfigureAwait(false);
        }

        if (groundSnap)
        {
            RecordRouteActivity("Ground snap", $"Requested {center}, maximum {radius} yalms, {candidates.Length} candidates");
            if (candidates.Length <= 1)
            {
                await PathToAsync(territoryId, candidates.Length == 0 ? center : candidates[0], 0, token).ConfigureAwait(false);
                return;
            }
        }

        if (diveGoal is { } destination)
        {
            RecordRouteActivity("Diving to the vista", $"Open water at {destination}");
            bool AtDive(Vector3 p) => AreaGroundSearch.AtDiveVista(p, center, radius, Svc.Condition[ConditionFlag.Diving]);
            await PathToAsync(territoryId, destination, [], token, areaContains: AtDive).ConfigureAwait(false);
            if (!await Svc.Framework.RunOnFrameworkThread(() => Svc.ClientState.TerritoryType == territoryId &&
                Svc.Objects.LocalPlayer is { } player && AtDive(player.Position)).WaitAsync(token).ConfigureAwait(false))
                throw new AreaRouteNotFoundException("The dive ended outside the vista.");
            return;
        }

        async Task<bool?> HasApproachFlightAsync(Vector3 point)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2.5));
            try
            {
                return await FindDirectFlightLengthAsync(territoryId, start, point, timeout.Token).ConfigureAwait(false) is not null;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !token.IsCancellationRequested)
            {
                Svc.Log.Debug("MappingTheRealm timed out checking an area flight to {Point}", point);
                return null;
            }
        }

        var attempts = 0;
        if (vista) localNavigation.SetVistaTargets(candidates);
        if (vista && useFlight && candidates.Length > 0 &&
            await Svc.Framework.RunOnFrameworkThread(() => TravelPlayer.CanFly).WaitAsync(token) &&
            await localNavigation.VistaLandings(candidates, new(center, radius), PlanningOptions.JumpsRequested, token).ConfigureAwait(false) is { } landings)
        {
            var crossingRoute = landings.FirstOrDefault().Crossing;
            localNavigation.SetVistaCrossing(crossingRoute);
            var primary = crossingRoute?.Goal ?? candidates[0];
            var goal = primary;
            VistaWalk? finish = null;
            var grounded = await Svc.Framework.RunOnFrameworkThread(IsGroundedForInteraction).WaitAsync(token);
            var walk = grounded ? await FindDirectPath(start, goal, token).ConfigureAwait(false) : default;
            if (WalkingPathValidation.CheckVistaLandings(walk.Reachable, walk.Length, localWalkThreshold, minMountDistance))
            {
                var landed = false;
                LandingFailedException? failedLanding = null;
                foreach (var option in landings)
                {
                    token.ThrowIfCancellationRequested();
                    var floor = option.Floor;
                    MeasuredPath? approach = null;
                    var areas = localNavigation.AvoidanceAreas;
                    var collision = localNavigation.Ground?.CollisionVersion();
                    if (!InRange(floor))
                    {
                        var reachable = await AreaGroundSearch.FindVistaWalkAsync(candidates,
                            async p =>
                            {
                                var path = await FindDirectPath(floor, p, token).ConfigureAwait(false);
                                approach = path.Path;
                                return path.Reachable == true;
                            },
                            option.Crossing?.Goal).ConfigureAwait(false);
                        if (reachable is null) continue;
                        goal = reachable.Value;
                        if (option.Crossing == null && floor.Y < goal.Y && approach != null)
                        {
                            foreach (var higher in AreaGroundSearch.VistaLandingsAlongPath(approach, floor, localNavigation.HasLandingRoom))
                            {
                                if (await HasApproachFlightAsync(higher).ConfigureAwait(false) != true) continue;
                                var shorter = await FindDirectPath(higher, goal, token).ConfigureAwait(false);
                                if (shorter.Reachable != true || shorter.Length >= RouteLength.Measure(approach, floor, goal)) continue;
                                approach = shorter.Path;
                                floor = higher;
                                break;
                            }
                        }
                    }
                    if (floor == option.Floor && await HasApproachFlightAsync(floor).ConfigureAwait(false) != true) continue;
                    var inside = InRange(floor);
                    RecordRouteActivity(inside ? "Landing inside the vista" : "Landing outside the vista", $"Approach from {floor}");
                    await PathToAsync(territoryId, floor, [], token,
                        areaContains: p => Vector3.DistanceSquared(p, floor) <= 0.25f * 0.25f).ConfigureAwait(false);
                    if (inside && !landForEmote) return;
                    try
                    {
                        await LandAndDismountAsync(territoryId, "the vista approach", token).ConfigureAwait(false);
                    }
                    catch (LandingFailedException error) when (failedLanding == null)
                    {
                        failedLanding = error;
                        var (current, position) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
                        if (current != territoryId || position == null) throw;
                        start = position.Value;
                        Svc.Log.Warning("MappingTheRealm could not land at {Floor}, checking alternate vista approaches: {Reason}", floor, error.Message);
                        continue;
                    }
                    if (inside) return;
                    if (approach is { HasMeasuredGroundEnd: true, Route: Navigation.Movement.GroundRoute { Ride: false } } && collision != null)
                        finish = new(floor, approach, areas, collision);
                    landed = true;
                    break;
                }
                if (!landed && failedLanding != null) throw failedLanding;
                if (!landed && walk.Reachable == true) goal = primary;
                else if (!landed && grounded && await AreaGroundSearch.FindVistaWalkAsync(candidates,
                    async p => (await FindDirectPath(start, p, token).ConfigureAwait(false)).Reachable == true,
                    alreadyChecked: primary).ConfigureAwait(false) is { } alternate)
                    goal = alternate;
                else if (!landed)
                {
                    const string reason = "Mounts cannot land at this vista. ";
                    throw new InvalidOperationException(reason + (landings.Length == 0
                        ? "No nearby landing connects to the vista on the ground mesh."
                        : "MTR could not verify both the flight to a nearby landing and the ground route from there.") +
                        (PlanningOptions.PlansJumps ? "" : " Jumps are disabled."));
                }
            }

            var previous = movementConfiguration;
            try
            {
                SetMovementConfiguration(previous with
                {
                    StayInZone = true, UseAetherytes = false, UseAethernet = false, UseWarps = false, UseChocoboPorter = false,
                    UseFlight = false, UseMount = false, UseSprint = false, RequireGroundTravel = true, RequireUnmountedTravel = true
                });
                try
                {
                    await PathToAsync(territoryId, goal, [], token, areaContains: InRange, vistaWalk: finish).ConfigureAwait(false);
                }
                catch (Exception error) when (crossingRoute == null && error is RouteNotFoundException or RouteStepFailedException)
                {
                    foreach (var point in candidates.Where(p => p != goal).Take(2))
                    {
                        token.ThrowIfCancellationRequested();
                        if (await TryCandidateAsync(point).ConfigureAwait(false)) return;
                    }
                    throw;
                }
            }
            finally
            {
                SetMovementConfiguration(previous);
            }
            return;
        }

        async Task<bool> TryCandidateAsync(Vector3 point, bool transportOnly = false, VistaWalk? walk = null)
        {
            var completed = false;
            try
            {
                if (groundSnap) RecordRouteActivity("Trying ground snap", $"{point}, {Vector3.Distance(point, center)} yalms from request");
                await PathToAsync(territoryId, point, [], token, areaContains: groundSnap ? null : p => AtApproach(p, point),
                    transportOnly: transportOnly, vistaWalk: walk).ConfigureAwait(false);
                attempts++;
                completed = true;
            }
            catch (RouteNotFoundException)
            {
                return false;
            }
            catch (RouteStepFailedException error)
            {
                attempts++;
                Svc.Log.Warning("MappingTheRealm area approach to {Position} failed: {Reason}", point, error.Message);
            }

            if (groundSnap && completed) return true;
            var (currentTerritory, currentPosition) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
            if (currentTerritory != territoryId || currentPosition is not { } position)
                throw new InvalidOperationException("The player left the destination territory during the area route.");
            start = position;
            return completed && InRange(position) && (!landAndDismount || await FinishAreaAsync().ConfigureAwait(false));
        }

        if (!vista && useAethernet && candidates.Length > 0 && TerritoryAccess.IsOccultCrescentTerritory(territoryId) &&
            await Svc.Framework.RunOnFrameworkThread(() => ReachabilityProbe.PreferShardRoute(
                core.GetReachabilityProbes(territoryId), start, candidates[0], localWalkThreshold)).WaitAsync(token).ConfigureAwait(false) &&
            await TryCandidateAsync(candidates[0], transportOnly: true).ConfigureAwait(false))
            return;

        var transportCandidates = new List<Vector3>(3);
        foreach (var point in candidates)
        {
            token.ThrowIfCancellationRequested();
            if (attempts >= 3) break;
            VistaWalk? walk = null;
            async Task<bool> HasApproachWalkAsync(Vector3 target)
            {
                var areas = localNavigation.AvoidanceAreas;
                var collision = localNavigation.Ground?.CollisionVersion();
                var path = await FindDirectPath(start, target, token).ConfigureAwait(false);
                if (vista && collision != null && path.Path is { HasMeasuredGroundEnd: true } measured)
                    walk = new(start, measured, areas, collision);
                return path.Reachable == true;
            }
            var direct = await AreaGroundSearch.HasDirectApproachAsync(point, CheckFlightFirst(start, point),
                HasApproachFlightAsync, HasApproachWalkAsync).ConfigureAwait(false);
            if (direct != true)
            {
                if ((direct == false || groundSnap) && transportCandidates.Count < 3)
                    transportCandidates.Add(point);
                continue;
            }
            if (await TryCandidateAsync(point, walk: walk).ConfigureAwait(false)) return;
        }

        if (discovery != null && useFlight && attempts < 3 &&
            await Svc.Framework.RunOnFrameworkThread(() => TravelPlayer.CanFly).WaitAsync(token))
        {
            foreach (var point in discovery.FlightTargets(start))
            {
                if (await HasApproachFlightAsync(point).ConfigureAwait(false) != true) continue;
                if (await TryCandidateAsync(point).ConfigureAwait(false)) return;
                if (attempts >= 3) break;
            }
        }

        foreach (var point in transportCandidates)
        {
            token.ThrowIfCancellationRequested();
            if (attempts >= 3) break;
            if (await TryCandidateAsync(point).ConfigureAwait(false)) return;
        }

        if (!retried && await localNavigation.RefreshCollision("no route", token).ConfigureAwait(false) != updates &&
            stopVersion == Volatile.Read(ref routeStopVersion))
        {
            RecordRouteActivity("Planning again after a collision change", $"Area at {center}");
            await PathToAreaAsync(territoryId, center, radius, includeHeight, token, vista, landForEmote, landAndDismount, discovery,
                interactionApproach, groundSnap, retried: true).ConfigureAwait(false);
            return;
        }
        throw new AreaRouteNotFoundException($"Could not reach ground within {radius} yalms of {center} after {attempts} route attempt(s) from {candidates.Length} ground candidate(s).");
    }

    public async Task PathToHousingAsync(
        uint territoryId,
        Vector3 position,
        int ward,
        CancellationToken cancellationToken = default,
        uint baseId = 0)
    {
        ValidateHousingWard(territoryId, ward);
        await EnsureHousingWardAsync(territoryId, ward, cancellationToken).ConfigureAwait(false);
        await PathToAsync(territoryId, position, baseId, cancellationToken).ConfigureAwait(false);
    }

    internal async Task PathToMapFlagAsync(
        uint territoryId, Vector3 position, int? ward, CancellationToken cancellationToken)
    {
        if (ward is { } selectedWard)
            await EnsureHousingWardAsync(territoryId, selectedWard, cancellationToken).ConfigureAwait(false);
        else if ((await ReadRouteOriginAsync(cancellationToken).ConfigureAwait(false)).Territory != territoryId)
            await PathToTerritoryAsync(territoryId, cancellationToken, new TerritoryApproach(position, 0f, ResolveFloor: true)).ConfigureAwait(false);

        var floor = await ResolveMapFlagFloorAsync(territoryId, position, cancellationToken).ConfigureAwait(false);
        await PathToAsync(territoryId, floor, [], cancellationToken).ConfigureAwait(false);
    }

    private async Task<Vector3> ResolveMapFlagFloorAsync(uint territoryId, Vector3 position, CancellationToken token)
    {
        DateTime meshWait = default;
        while (true)
        {
            var floor = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested();
                if (Svc.ClientState.TerritoryType != territoryId)
                    throw new InvalidOperationException("The player left the destination territory before the map flag could be resolved.");
                if (!IsReadyForMovement() || !localNavigation.CanSampleArea(territoryId))
                {
                    localNavigation.CheckMeshWait(ref meshWait, $"map flag in {TerritoryLabels.ForLog(territoryId)}");
                    return (Vector3?)null;
                }

                if (localNavigation.FindMapDestinationFloor(position) is { } ground)
                    return ground;

                if (useFlight && TravelPlayer.CanFly && CanMountHere() && !MountAccess.ReadMapRestrictions().FlightDisabled &&
                    MappingTheRealm.Navigation.MapUtils.ReadMapFlag() is { } flag && flag.Territory == territoryId &&
                    flag.Position.X == position.X && flag.Position.Z == position.Z &&
                    localNavigation.FindMapDestinationFloor(position, allowUnreachable: true) is { } flightFloor)
                    return flightFloor;

                throw new InvalidOperationException($"No navigable ground was found near the map flag in {TerritoryLabels.ForLog(territoryId)} at X {position.X:0.###}, Z {position.Z:0.###}.");
            }).WaitAsync(token).ConfigureAwait(false);
            if (floor is { } point)
            {
                Svc.Log.Information("MappingTheRealm resolved map flag in {Territory:l} to {Position}",
                    TerritoryLabels.ForLog(territoryId), point);
                return point;
            }

            await Task.Delay(250, token).ConfigureAwait(false);
        }
    }

    public Task PathToHousingWardAsync(uint territoryId, int ward, CancellationToken cancellationToken = default) =>
        EnsureHousingWardAsync(territoryId, ward, cancellationToken);

    internal async Task PathToTerritoryAsync(
        uint territoryId,
        CancellationToken cancellationToken,
        TerritoryApproach? approachArea = null)
    {
        if (TryGetHousingDistrict(territoryId, out _))
        {
            await EnsureDefaultHousingWardAsync(territoryId, cancellationToken)
                .ConfigureAwait(false);
            return;
        }
        ObjectDisposedException.ThrowIf(disposed, this);
        var (from, origin) = await ReadRouteOriginAsync(cancellationToken).ConfigureAwait(false);
        if (from == territoryId) return;
        if (IsExecuting || routeCompletion is not null)
            throw new InvalidOperationException("MappingTheRealm is already executing a route.");

        Vector3? goal = approachArea?.Center;
        CheckTerritory(from, territoryId);
        (from, origin) = await LeaveOccultCrescentAsync(from, origin, territoryId, goal, cancellationToken).ConfigureAwait(false);
        if (from == territoryId) return;

        var start = origin ?? throw new InvalidOperationException("The local player is not available.");
        Svc.Log.Information("MappingTheRealm planning from {From:l} {Start} to {Destination:l}",
            TerritoryLabels.ForLog(from), start, TerritoryLabels.ForLog(territoryId));
        await ExecuteWithWarpRetryAsync(from, start,
            (source, position, excluded) => BeginPathToTerritoryAsync(source, position, territoryId, cancellationToken, excluded, approachArea),
            TerritoryLabels.ForLog(territoryId), cancellationToken).ConfigureAwait(false);
    }

    public Task PathToInteractableAsync(
        uint territoryId,
        Vector3 position,
        uint baseId,
        CancellationToken cancellationToken = default,
        float range = 0) =>
        PathToSingleInteractableAsync(territoryId, position, baseId, cancellationToken, range);

    private async Task PathToSingleInteractableAsync(
        uint territoryId, Vector3 position, uint baseId, CancellationToken cancellationToken, float range,
        bool followUniqueLiveNpc = false)
    {
        ArgumentOutOfRangeException.ThrowIfZero(baseId);
        if (!float.IsFinite(range) || range < 0)
            throw new ArgumentOutOfRangeException(nameof(range), range, "Range must be finite and nonnegative.");
        if (TryGetHousingDistrict(territoryId, out _))
            await EnsureDefaultHousingWardAsync(territoryId, cancellationToken)
                .ConfigureAwait(false);
        Task Approach() => PathToAsync(territoryId, position, [baseId], cancellationToken, range,
            followUniqueLiveNpc: followUniqueLiveNpc);
        var stopVersion = Volatile.Read(ref routeStopVersion);
        try
        {
            await Approach().ConfigureAwait(false);
        }
        catch (RouteNotFoundException)
        {
            var (radius, diving) = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (Svc.ClientState.TerritoryType != territoryId || !localNavigation.IsReady ||
                    Svc.Objects.LocalPlayer is not { } player ||
                    FindLiveInteractionTarget([baseId], position) is { IsTargetable: false })
                    return (0f, false);
                var dive = localNavigation.IsDivePosition(position);
                var radius = WalkingPathValidation.InteractionSearchRadius(range,
                    Svc.Data.GetExcelSheet<ENpcBase>().GetRowOrDefault(baseId).HasValue,
                    dive && Svc.Data.GetExcelSheet<EObj>().GetRowOrDefault(baseId).HasValue);
                return (Vector3.DistanceSquared(player.Position, position) > radius * radius ? radius : 0f, dive);
            }).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (radius == 0) throw;
            var previous = movementConfiguration;
            try
            {
                if (stopVersion != Volatile.Read(ref routeStopVersion)) throw new OperationCanceledException(cancellationToken);
                RecordRouteActivity("Looking for an interaction approach", $"Object {baseId} near {position}, radius {radius}");
                SetMovementConfiguration(previous with
                {
                    StayInZone = true, UseAetherytes = false, UseAethernet = false, UseWarps = false, UseChocoboPorter = false
                });
                await PathToAreaAsync(territoryId, position, radius, true, cancellationToken,
                    landAndDismount: !diving, interactionApproach: true).ConfigureAwait(false);
                if (stopVersion != Volatile.Read(ref routeStopVersion)) throw new OperationCanceledException(cancellationToken);
                await Approach().ConfigureAwait(false);
            }
            finally
            {
                SetMovementConfiguration(previous);
                if (ActiveReport is { } report) report.Goal = (territoryId, position);
            }
        }
    }

    public async Task PathToInteractableAsync(uint territoryId, uint baseId, CancellationToken cancellationToken = default, float range = 0)
    {
        ArgumentOutOfRangeException.ThrowIfZero(territoryId);
        ArgumentOutOfRangeException.ThrowIfZero(baseId);
        cancellationToken.ThrowIfCancellationRequested();

        if (core.GetAetheryteLocation(baseId) is { } aetheryte && aetheryte.TerritoryId == territoryId)
        {
            await PathToInteractableAsync(territoryId, aetheryte.Position, baseId, cancellationToken, range).ConfigureAwait(false);
            return;
        }

        var locations = core.GetEnpcLocations(baseId).Concat(core.GetEobjLocations(baseId))
            .Where(candidate => candidate.TerritoryId == territoryId).DistinctBy(candidate => candidate.Position)
            .Take(2).ToArray();
        var location = locations.FirstOrDefault();
        Vector3? position = location == default ? await Svc.Framework.RunOnFrameworkThread(() =>
            Svc.ClientState.TerritoryType == territoryId &&
            FindLiveInteractionTarget([baseId], Svc.Objects.LocalPlayer?.Position) is { IsTargetable: true } live
                ? (Vector3?)live.Position : null).WaitAsync(cancellationToken).ConfigureAwait(false) : location.Position;
        if (position is null)
            throw new RouteFailure("UnknownLocation", $"MappingTheRealm has no indexed location for base ID {baseId} in {TerritoryLabels.ForLog(territoryId)}.");

        await PathToSingleInteractableAsync(territoryId, position.Value, baseId, cancellationToken, range,
            followUniqueLiveNpc: locations.Length == 1).ConfigureAwait(false);
    }

    public async Task PathToAnyInteractableAsync(
        uint territoryId,
        Vector3 position,
        uint[] baseIds,
        CancellationToken cancellationToken = default, float range = 0)
    {
        ArgumentNullException.ThrowIfNull(baseIds);
        if (baseIds.Length == 0 || Array.Exists(baseIds, id => id == 0))
            throw new ArgumentException("At least one nonzero interactable base ID is required.", nameof(baseIds));
        if (TryGetHousingDistrict(territoryId, out _))
            await EnsureDefaultHousingWardAsync(territoryId, cancellationToken)
                .ConfigureAwait(false);
        await PathToAsync(territoryId, position, baseIds, cancellationToken, range).ConfigureAwait(false);
    }

    public async Task PathToHousingInteractableAsync(
        uint territoryId,
        Vector3 position,
        uint baseId,
        int ward,
        CancellationToken cancellationToken = default, float range = 0)
    {
        ArgumentOutOfRangeException.ThrowIfZero(baseId);
        ValidateHousingWard(territoryId, ward);
        await EnsureHousingWardAsync(territoryId, ward, cancellationToken).ConfigureAwait(false);
        await PathToAsync(territoryId, position, [baseId], cancellationToken, range).ConfigureAwait(false);
    }

    private async Task PathToAsync(
        uint territoryId,
        Vector3 position,
        uint interactableBaseId,
        CancellationToken cancellationToken) =>
        await PathToAsync(territoryId, position,
            interactableBaseId == 0 ? [] : [interactableBaseId], cancellationToken).ConfigureAwait(false);

    private async Task PathToAsync(
        uint territoryId,
        Vector3 position,
        uint[] interactableBaseIds,
        CancellationToken cancellationToken,
        float interactableRange = 0,
        bool followUniqueLiveNpc = false,
        Predicate<Vector3>? areaContains = null,
        bool preferCloseInteraction = true,
        bool transportOnly = false, VistaWalk? vistaWalk = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (ActiveReport is { } report) report.Goal=(territoryId,position);
        var (from, origin) = await ReadRouteOriginAsync(cancellationToken).ConfigureAwait(false);
        if (IsExecuting || routeCompletion is not null)
            throw new InvalidOperationException("MappingTheRealm is already executing a route.");

        CheckTerritory(from, territoryId);
        (from, origin) = await LeaveOccultCrescentAsync(from, origin, territoryId, position, cancellationToken).ConfigureAwait(false);
        if (from != territoryId && useAethernet &&
            Svc.Data.GetExcelSheet<WKSTerritoryInfo>().Any(row => row.TerritoryType.RowId == territoryId && row.Unknown4 != 0))
        {
            await PathToTerritoryAsync(territoryId, cancellationToken, new TerritoryApproach(position, 0)).ConfigureAwait(false);
            (from, origin) = await ReadRouteOriginAsync(cancellationToken).ConfigureAwait(false);
            if (from != territoryId)
                throw new InvalidOperationException($"The player left {TerritoryLabels.ForLog(territoryId)} before local planning could start.");
            Svc.Log.Information("MappingTheRealm planning the remaining route in {Territory:l} with live Cosmic Exploration state",
                TerritoryLabels.ForLog(territoryId));
        }

        var start = origin ?? throw new InvalidOperationException("The local player is not available.");
        terminalInteractableBaseId = interactableBaseIds.FirstOrDefault();
        terminalInteractableBaseIds = interactableBaseIds;
        terminalInteractableTerritoryId = territoryId;
        terminalInteractablePosition = position;
        terminalInteractableRange = interactableRange;
        terminalFollowsUniqueLiveNpc = followUniqueLiveNpc;
        try
        {
            Svc.Log.Information(
                "MappingTheRealm planning from {From:l} {Start} to {Destination:l} {Goal}, base ID={BaseId}, range={Range}",
                TerritoryLabels.ForLog(from), start, TerritoryLabels.ForLog(territoryId), position,
                terminalInteractableBaseId == 0 ? (uint?)null : terminalInteractableBaseId,
                terminalInteractableRange);
            await ExecuteWithWarpRetryAsync(from, start,
                (source, current, excluded) => BeginPathAsync(source, current, territoryId, position, cancellationToken, excluded, areaContains, transportOnly, vistaWalk),
                $"{TerritoryLabels.ForLog(territoryId)} {position}", cancellationToken).ConfigureAwait(false);
            if (preferCloseInteraction && terminalInteractableBaseId != 0 && interactableRange == 0)
                await FinishCloseInteractionAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            terminalInteractableBaseId = 0;
            terminalInteractionObjectId = 0;
            terminalInteractableBaseIds = null;
            terminalInteractableTerritoryId = 0;
            terminalInteractablePosition = default;
            localInteractionApproach = null;
            localDiveApproach = null;
            terminalInteractableRange = 0;
            plannedNpcLanding = null;
            terminalFollowsUniqueLiveNpc = false;
        }
    }

    private async Task ExecuteWithWarpRetryAsync(uint from, Vector3 start, Func<uint, Vector3, ulong, Task<bool>> begin,
        string destination, CancellationToken token)
    {
        RouteStepFailedException? unavailable = null;
        RouteStepFailedException? failedArrival = null;
        var replannedArrivals = new HashSet<MappingCommandType>();
        replannedAfterRestriction = false;
        uint diveArrival = 0;
        var stopVersion = Volatile.Read(ref routeStopVersion);
        TaskCompletionSource<uint>? completion = null;
        FlightRouteChecks NewChecks() => new(rejectedFlights)
        {
            InteractionRadius = terminalInteractableBaseId == 0 ? null : WalkingPathValidation.UnloadedApproachRadius(terminalInteractableRange)
        };
        routeFlightChecks = NewChecks();
        sprintReservations = new SprintReservations();
        routeFlightToken = token;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (stopVersion != Volatile.Read(ref routeStopVersion))
                    throw new OperationCanceledException("MappingTheRealm route was stopped.", token);
                completion = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
                routeCompletion = completion;
                try
                {
                    var excluded = unavailable?.UnavailableWarp ?? ((ulong)diveArrival << 32);
                    var planning = System.Diagnostics.Stopwatch.StartNew();
                    RecordRouteActivity("Planning route", $"From {TerritoryLabels.ForLog(from)} {start} to {destination}");
                    var (source, origin) = (from, start);
                    Task<bool> PlanAsync()
                    {
                        measuredConnections.Clear();
                        routeFlightChecks.WarpCrossings.Clear();
                        initialFlight = null;
                        plannedWalk = null;
                        routeFlightChecks.FailedDirect = null;
                        routeFlightChecks.TeleportArrival = teleportArrival;
                        return SprintWaitFilter.PlanAsync(routeFlightChecks, () => begin(source, origin, excluded));
                    }
                    var collision = await localNavigation.RefreshCollision("route start", token).ConfigureAwait(false);
                    var planned = await PlanAsync().ConfigureAwait(false);
                    if (!planned && await localNavigation.RefreshCollision("no route", token).ConfigureAwait(false) != collision &&
                        stopVersion == Volatile.Read(ref routeStopVersion))
                    {
                        RecordRouteActivity("Planning again after a collision change", destination);
                        routeFlightChecks = NewChecks();
                        planned = await PlanAsync().ConfigureAwait(false);
                    }
                    Svc.Log.Information("MappingTheRealm {Planning:l} took {PlanningMs:F1} ms from {From:l} to {Destination:l}: {Outcome:l}",
                        excluded == 0 && failedArrival is null ? "planning" : "replanning", planning.Elapsed.TotalMilliseconds,
                        TerritoryLabels.ForLog(from), destination, planned ? "route found" : "no route");
                    if (!planned)
                        throw (unavailable ?? failedArrival) is not { } previousFailure
                            ? new RouteNotFoundException($"No MappingTheRealm route was found to {destination}.")
                            : new RouteStepFailedException($"{previousFailure.Message} No alternative route was found to {destination}.");
                    var arrival = await completion.Task.WaitAsync(token).ConfigureAwait(false);
                    if (arrival == 0) return;
                    if (diveArrival != 0)
                        throw new InvalidOperationException("Another underwater exit was reached while replanning the local approach.");
                    diveArrival = arrival;
                    RecordRouteActivity("Replanning after underwater exit", $"Arrival {arrival}");
                    Svc.Log.Information("MappingTheRealm replanning on dry ground after underwater exit arrival {ArrivalId}", arrival);
                }
                catch (RouteStepFailedException error) when (error.ReplanAfter is { } command && !replannedArrivals.Contains(command))
                {
                    replannedArrivals.Add(command);
                    failedArrival = error;
                    RecordRouteActivity("Replanning from the live arrival position", error.Message);
                    Svc.Log.Information("MappingTheRealm replanning from the live arrival position: {Reason}", error.Message);
                }
                catch (RouteStepFailedException error) when (error.RejectedFlight)
                {
                    failedArrival = error;
                    RecordRouteActivity("Replanning around an incomplete flight", error.Message);
                    Svc.Log.Information("MappingTheRealm replanning around an incomplete flight: {Reason}", error.Message);
                }
                catch (RouteStepFailedException error) when (error.RestrictionCleared)
                {
                    replannedAfterRestriction = true;
                    failedArrival = error;
                    RecordRouteActivity("Replanning after leaving a restricted subarea", error.Message);
                    Svc.Log.Information("MappingTheRealm replanning after leaving a restricted subarea");
                }
                catch (RouteStepFailedException error) when (unavailable is null && error.UnavailableWarp != 0)
                {
                    unavailable = error;
                    RecordRouteActivity("Replanning around a failed transition", error.Message);
                    Svc.Log.Information("MappingTheRealm replanning around a failed transition: {Reason}", error.Message);
                }
                var (territory, position) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
                from = territory;
                start = position ?? throw new InvalidOperationException("The local player is not available.");
                localInteractionApproach = null;
                terminalInteractionObjectId = 0;
                await LogRouteSnapshotAsync("replan", token, unavailable?.UnavailableWarp ?? ((ulong)diveArrival << 32))
                    .ConfigureAwait(false);
            }
        }
        finally
        {
            if (ReferenceEquals(routeCompletion, completion)) routeCompletion = null;
            measuredConnections.Clear();
            routeFlightChecks = null;
            initialFlight = null;
            plannedWalk = null;
            sprintReservations = null;
            routeFlightToken = default;
        }
    }

    private static Task<(uint Territory, Vector3? Position)> ReadRouteOriginAsync(CancellationToken token) =>
        Svc.Framework.RunOnFrameworkThread(() => (Svc.ClientState.TerritoryType, Svc.Objects.LocalPlayer?.Position))
            .WaitAsync(token);

    public Task PathToEnpcAsync(uint enpcId, CancellationToken cancellationToken = default, float range = 0)
    {
        var currentTerritory = Svc.ClientState.TerritoryType;
        var locations = core.GetEnpcLocations(enpcId);
        var location = locations.FirstOrDefault(x => x.TerritoryId == currentTerritory);
        if (location == default)
        {
            var territories = Svc.Data.GetExcelSheet<TerritoryType>();
            location = locations.FirstOrDefault(x => IsAutomaticDestination(x.TerritoryId, currentTerritory, territories));
        }
        if (location == default)
            throw new RouteFailure("UnknownLocation", $"MappingTheRealm has no eligible location for ENPC {enpcId}.");
        return PathToInteractableAsync(location.TerritoryId, location.Position, enpcId, cancellationToken, range);
    }

    internal (uint BaseId, string Name, uint TerritoryId, Vector3 Position, Vector3 ApproachPosition)[] GetMenders() =>
        core.GetMenders();

    internal TravelPlace[] GetTravelPlaces() => core.GetTravelPlaces();
    internal (int Nodes, int Edges) GetGraphSummary() => core.GetGraphSummary();

    internal int CurrentHousingWard => core.CurrentHousingWard;

    internal async Task PathToNearestActorAsync(uint[] ids, ActorSearch kind, CancellationToken cancellationToken, float range = 0)
    {
        ArgumentNullException.ThrowIfNull(ids);
        IEnumerable<MappingEnpcLocation> Locations(uint id)
        {
            if (kind is ActorSearch.Enpc or ActorSearch.Interactable)
                foreach (var location in core.GetEnpcLocations(id)) yield return location;
            if (kind is ActorSearch.Eobj or ActorSearch.Interactable)
                foreach (var location in core.GetEobjLocations(id)) yield return location;
        }
        var (territory, origin) = await ReadRouteOriginAsync(cancellationToken).ConfigureAwait(false);
        var start = origin ?? throw new InvalidOperationException("The local player is not available.");
        var territories = Svc.Data.GetExcelSheet<TerritoryType>();
        var candidates = ids.Distinct().SelectMany(id => Locations(id).Select(location => (Id: id, Location: location)))
            .Where(candidate => IsAutomaticDestination(candidate.Location.TerritoryId, territory, territories)).ToArray();
        var destinations = candidates.Select(candidate => (candidate.Location.TerritoryId, candidate.Location.Position)).ToArray();
        var index = await FindClosestDestinationFromOriginAsync(territory, start, destinations, cancellationToken).ConfigureAwait(false);
        if (index < 0)
            throw new RouteFailure("NoRoute", $"No reachable {kind} was found by MappingTheRealm.");

        var destination = candidates[index];
        await PathToInteractableAsync(destination.Location.TerritoryId, destination.Location.Position, destination.Id, cancellationToken, range)
            .ConfigureAwait(false);
    }

    internal async Task PathToNearestMenderAsync(CancellationToken token, float range = 0)
    {
        var (territory, origin) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
        var start = origin ?? throw new InvalidOperationException("The local player is not available.");
        var territories = Svc.Data.GetExcelSheet<TerritoryType>();
        var candidates = GetMenders()
            .Where(mender => IsAutomaticDestination(mender.TerritoryId, territory, territories)).ToArray();
        var destinations = candidates.Select(mender => (mender.TerritoryId, mender.ApproachPosition)).ToArray();
        var index = await FindClosestDestinationFromOriginAsync(territory, start, destinations, token).ConfigureAwait(false);
        if (index < 0)
            throw new RouteFailure("NoRoute", "No reachable mender was found by MappingTheRealm.");

        var destination = candidates[index];
        await PathToInteractableAsync(destination.TerritoryId, destination.Position, destination.BaseId, token, range)
            .ConfigureAwait(false);
    }

    internal async Task<int> FindClosestDestinationAsync(
        (uint TerritoryId, Vector3 Position)[] destinations, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(destinations);
        if (destinations.Length == 0) return -1;

        var (territory, origin) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
        var start = origin ?? throw new InvalidOperationException("The local player is not available.");
        return await FindClosestDestinationFromOriginAsync(territory, start, destinations, token).ConfigureAwait(false);
    }

    private async Task<int> FindClosestDestinationFromOriginAsync(
        uint territory, Vector3 start, (uint TerritoryId, Vector3 Position)[] destinations, CancellationToken token)
    {
        if (destinations.Length == 0) return -1;
        var index = await FindClosestDestinationAsync(territory, start, destinations, token).ConfigureAwait(false);
        var (currentTerritory, currentPosition) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
        if (currentTerritory != territory || currentPosition is null)
            throw new InvalidOperationException("The starting territory changed during destination selection.");
        return index;
    }

    private async Task<int> FindClosestDestinationAsync(
        uint territory, Vector3 start, (uint TerritoryId, Vector3 Position)[] destinations, CancellationToken token)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var checks = new FlightRouteChecks();
        var rejected = new HashSet<int>();
        var winner = -1;
        var reachTime = TimeSpan.Zero;
        try
        {
            while (true)
            {
                var index = await RunSnapshotQueryAsync(territory, start, Cheapest, token, flightChecks: checks).ConfigureAwait(false);
                if (index < 0) return -1;

                var (targetTerritory, position) = destinations[index];
                var before = System.Diagnostics.Stopwatch.GetTimestamp();
                var reachable = await CanReachAsync(targetTerritory, position, token).ConfigureAwait(false);
                reachTime += System.Diagnostics.Stopwatch.GetElapsedTime(before);
                if (reachable)
                {
                    winner = index;
                    return index;
                }
                rejected.Add(index);
            }
        }
        finally
        {
            Svc.Log.Debug("MappingTheRealm closest destination: {Candidates} candidates, {Checked} checked, result {Winner}, " +
                "scoring {ScoreMs:F1} ms, reachability {ReachMs:F1} ms",
                destinations.Length, rejected.Count + (winner >= 0 ? 1 : 0), winner,
                (System.Diagnostics.Stopwatch.GetElapsedTime(started) - reachTime).TotalMilliseconds, reachTime.TotalMilliseconds);
        }

        int Cheapest(RuntimeQueryContext snapshot)
        {
            var best = -1;
            var bestCost = double.PositiveInfinity;
            var last = -1;
            for (int index = 0; index < destinations.Length; index++)
            {
                token.ThrowIfCancellationRequested();
                var (targetTerritory, position) = destinations[index];
                if (PlanningOptions.StayInZone && targetTerritory != territory || rejected.Contains(index) || targetTerritory == 0 || !float.IsFinite(position.X) ||
                    !float.IsFinite(position.Y) || !float.IsFinite(position.Z))
                    continue;

                checks.ClearPlan();
                last = index;
                var steps = core.FindPath(snapshot, territory, start, targetTerritory, position);
                var cost = steps.Length == 0
                    ? targetTerritory == territory && Vector3.DistanceSquared(start, position) < 1f
                        ? 0d : double.PositiveInfinity
                    : steps.Sum(step => (double)step.Cost);
                if (cost < bestCost)
                    (best, bestCost) = (index, cost);
            }

            if (best != last)
            {
                checks.ClearPlan();
                if (best >= 0)
                    core.FindPath(snapshot, territory, start, destinations[best].TerritoryId, destinations[best].Position);
            }
            return best;
        }
    }

    private static bool IsAutomaticDestination(uint territory, uint currentTerritory, ExcelSheet<TerritoryType>? territories) =>
        territory == currentTerritory ||
        (territories is not null && territories.TryGetRow(territory, out var row) && !TerritoryAccess.IsRestricted(row));

    private void OnFrameworkUpdate(IFramework _) => UpdateExecution();

    private void OnConditionChange(ConditionFlag flag, bool value)
    {
        if (value && IsExecuting &&
            flag is ConditionFlag.BetweenAreas or ConditionFlag.BetweenAreas51)
        {
            observedTransition = true;
            StopInteractionLanding();
        }

        if (value && flag == ConditionFlag.OccupiedInEvent && IsExecuting &&
            activeCommand is { } command &&
            command.Type == MappingCommandType.UseAethernet &&
            (command.Flags & 2) != 0)
            observedWksAttunement = true;
    }

    public async Task<bool> CanReachAsync(
        uint goalTerritoryId,
        Vector3 goal,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellationToken.ThrowIfCancellationRequested();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var result = await RunReachabilityQueryAsync(
                goalTerritoryId, goal, cancellationToken).ConfigureAwait(false);
            if (!result.HasResult)
                return false;
            if (!result.Stale)
                return result.Reachable;
        }
        return false;
    }

    public uint? FindClosestAetheryte(uint territoryId, Vector3 position) =>
        core.FindClosestAetheryte(territoryId, position);


    public bool Mount(uint mountId, bool useRoulette = false) => core.Mount(mountId, useRoulette);

    public bool Dismount() => core.Dismount();

    public bool IsLocalPlayerGrounded() => core.IsLocalPlayerGrounded();

    public bool TargetNearestByBaseId(uint baseId) => core.TargetNearestByBaseId(baseId);

    public bool InteractWithTarget(bool checkLineOfSight = false) => core.InteractWithTarget(checkLineOfSight);
}
