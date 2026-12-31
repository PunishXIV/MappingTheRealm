using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private RuntimeQueryContext CaptureRouteOrigin(uint territory, Vector3 start, uint destination, bool report)
    {
        var state = core.CaptureRuntimeSnapshot(territory, start);
        var options = PlanningOptions;
        if (territory == destination || !options.UseAetherytes || options.StayInZone ||
            !TravelData.GetTerritories().TryGetValue(destination, out var zone))
            return state;

        var refresh = options.NeedsTeleportRefresh(state, zone.Aetherytes) && Navigation.NavigationSession.RefreshTeleportListIfReady(territory);
        if (refresh)
            state = core.CaptureRuntimeSnapshot(territory, start);

        if (report && ActiveReport is { } route)
            foreach (var crystal in zone.Aetherytes)
            {
                if (!crystal.IsAetheryte) continue;
                var id = crystal.Id;
                var status = !state.AttunedAetheryteIds.Contains(id) ? "unattuned" :
                    !state.AetheryteCosts.TryGetValue(id, out var cost) ? "fare unavailable" :
                    cost > state.Gil - options.MinimumGilReserve ? "insufficient gil after reserve" : $"{cost} gil";
                route.Record("Destination teleport", $"Aetheryte {id}, {status}, refresh attempted {refresh}", updateStatus: false);
            }
        return state;
    }

    private async Task<(bool HasResult, bool Reachable, bool Stale)> RunReachabilityQueryAsync(
        uint goalTerritoryId,
        Vector3 goal,
        CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, queryLifetime.Token);
        await coreQueryGate.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            linked.Token.ThrowIfCancellationRequested();
            var captured = await Svc.Framework.RunOnFrameworkThread(RouteMetrics.Timed(() =>
            {
                linked.Token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed, this);
                var player = Svc.Objects.LocalPlayer;
                if (player is null)
                    return ((uint Territory, Vector3 Position, RuntimeQueryContext Snapshot, Navigation.RemoteWalkSettings Remote)?)null;
                var territory = Svc.ClientState.TerritoryType;
                var position = player.Position;
                return (territory, position, CaptureRouteOrigin(territory, position, goalTerritoryId, false),
                    Navigation.NavigationPreferences.Current.Ground.CaptureRemoteWalks(PlanningOptions.UseJumps, PlanningOptions.JumpsRequested));
            })).ConfigureAwait(false);
            if (captured is not { } state)
                return (false, false, false);

            if (PlanningOptions.StayInZone && state.Territory != goalTerritoryId)
                return (true, false, false);
            var snapshot = await ConfirmTeleportAvailabilityAsync(state.Snapshot, linked.Token).ConfigureAwait(false);
            var reachable = state.Territory == goalTerritoryId &&
                            Vector3.DistanceSquared(state.Position, goal) < 1f ||
                            await RunFlightCheckedQueryAsync(snapshot, state.Territory, state.Remote, new FlightRouteChecks(), current => core.FindPath(
                                    current, state.Territory, state.Position, goalTerritoryId, goal).Length > 0,
                                linked.Token).ConfigureAwait(false);
            var stale = await Svc.Framework.RunOnFrameworkThread(() =>
                    disposed || Svc.ClientState.TerritoryType != state.Territory)
                .WaitAsync(linked.Token).ConfigureAwait(false);
            return (true, reachable, stale);
        }
        finally
        {
            coreQueryGate.Release();
        }
    }

    private async Task<bool> BeginRouteWithLiveChecksAsync(
        uint startTerritory, Vector3 start, uint goalTerritory, Vector3? goal, bool? directReachable,
        Func<RuntimeQueryContext, int[]?, int[]?, bool?, bool> begin,
        CancellationToken token, FlightRouteChecks? previewChecks = null, Func<int[]>? previewDependencies = null)
    {
        var checks = previewChecks ?? routeFlightChecks;
        var preview = previewDependencies != null;
        Task<bool> BeginAsync(int[]? starts, int[]? goals, bool? direct, PlanningSnapshot? captured = null) =>
            RunSnapshotQueryAsync(startTerritory, start, snapshot => begin(snapshot, starts, goals, direct), token,
                preview ? null : (result, cancellation) => ValidateExecutionStartAsync(startTerritory, result, cancellation), checks, captured);

        var (probes, initial) = await Svc.Framework.RunOnFrameworkThread(RouteMetrics.Timed(() =>
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            var captured = CapturePlanningSnapshot(startTerritory, start, checks, goalTerritory, report: !preview);
            return (ReadReachabilityProbes(startTerritory, token, captured.Runtime), captured);
        }, "PlanningSnapshot")).ConfigureAwait(false);
        if (probes is null)
            return await BeginAsync(null, null, directReachable, initial).ConfigureAwait(false);

        PlanningSnapshot? reusable = initial;
        Vector3? localGoal = startTerritory == goalTerritory ? goal : null;
        if (checks != null)
            checks.StartWalkLengths = localGoal.HasValue && directReachable.HasValue ? checks.StartWalkLengths ?? [] : null;
        if (localGoal is { } destination && !directReachable.HasValue)
        {
            reusable = null;
            directReachable = await CanReach(start, destination, token).ConfigureAwait(false);
            if (!directReachable.HasValue)
                return await BeginAsync(null, null, null).ConfigureAwait(false);
        }

        var starts = probes.Where(static p => p.IsPlayerDestination)
            .ToLookup(static p => p.NodeId);
        var goals = localGoal.HasValue
            ? probes.Where(static p => p.IsGoalSource).ToLookup(static p => p.NodeId) : null;
        var allowedStarts = starts.Select(static group => group.Key).ToHashSet();
        var allowedGoals = goals?.Select(static group => group.Key).ToHashSet();
        var confirmed = new HashSet<int>();
        var probeResults = new Dictionary<(Vector3 Origin, Vector3 Anchor, bool Reverse, bool ScriptedShard, int MeasuredNode), bool>();
        (Vector3, Vector3, bool, bool, int) ProbeKey(Vector3 origin, ReachabilityProbe probe, bool reverse) =>
            (origin, probe.Position, reverse, probe.IsScriptedShard,
                reverse ? probe.NodeId : -1);
        async Task<bool> CheckProbeAsync(Vector3 origin, ReachabilityProbe probe, bool reverse)
        {
            var key = ProbeKey(origin, probe, reverse);
            if (!probeResults.TryGetValue(key, out var reachable))
            {
                reachable = await IsReachableProbeAsync(origin, probe, reverse, token, checks).ConfigureAwait(false);
                probeResults.Add(key, reachable);
            }
            return reachable;
        }
        var checkedCandidates = 0;
        var reusedForReprice = false;
        var keepPlan = false;
        try
        {
            for (var pass = 0; ; pass++)
            {
                var usedInitial = false;
                var dependencies = await RunSnapshotQueryAsync(startTerritory, start, snapshot =>
                {
                    usedInitial = ReferenceEquals(snapshot, initial.Runtime);
                    if (!begin(snapshot, allowedStarts.ToArray(), allowedGoals?.ToArray(), directReachable))
                        return null;
                    return previewDependencies?.Invoke() ?? core.GetExecutionProbeDependencies();
                }, token, flightChecks: checks, captured: reusable).ConfigureAwait(false);
                reusedForReprice |= pass > 0 && usedInitial;
                reusable = null;
                if (dependencies is null)
                {
                    Svc.Log.Information("MappingTheRealm no-route reachability after {Passes} graph searches and {Checks} distinct probes: possible start anchors {RemainingStarts}/{Starts}, possible goal anchors {RemainingGoals}/{Goals}, direct={Direct}",
                        pass + 1, probeResults.Count, allowedStarts.Count, starts.Count, allowedGoals?.Count, goals?.Count, directReachable);
                    return false;
                }

                var replan = false;
                var arrivalFirst = directReachable == true && checks != null && dependencies is [>= 0, < 0];
                if (arrivalFirst)
                    Array.Reverse(dependencies);
                else if (pass == 0 && useAethernet && localGoal is { } target && goals != null &&
                    ReachabilityProbe.AethernetPair(dependencies, starts, goals) is { } pair)
                {
                    var before = checks?.MeasuredWalks;
                    var startsBefore = checks?.StartWalkLengths?.Count;
                    var batch = await Svc.Framework.RunOnFrameworkThread<Task<bool[]>>(RouteMetrics.Timed(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (disposed || Svc.ClientState.TerritoryType != startTerritory)
                            throw new OperationCanceledException("Territory changed during the shard check.", token);
                        return Task.WhenAll(
                            IsReachableProbeAsync(start, pair.Departure, false, token, checks),
                            IsReachableProbeAsync(target, pair.Arrival, true, token, checks));
                    }, "ShardPair")).ConfigureAwait(false);
                    var connectedPair = await batch.ConfigureAwait(false);
                    probeResults[ProbeKey(start, pair.Departure, false)] = connectedPair[0];
                    probeResults[ProbeKey(target, pair.Arrival, true)] = connectedPair[1];
                    replan = checks?.MeasuredWalks != before;
                    if (usedInitial && replan && connectedPair[0] && connectedPair[1])
                    {
                        if (checks!.StartWalkLengths?.Count == startsBefore &&
                            checks.TryKeepMeasuredShard(initial.Runtime, pair.Arrival.NodeId, target))
                            replan = false;
                        else
                            reusable = initial;
                    }
                }
                foreach (var dependency in dependencies.Distinct())
                {
                    token.ThrowIfCancellationRequested();
                    if (confirmed.Contains(dependency)) continue;
                    var reverse = dependency < 0;
                    var id = reverse ? ~dependency : dependency;
                    var candidates = reverse ? goals : starts;
                    var allowed = reverse ? allowedGoals : allowedStarts;
                    if (candidates is null || !candidates.Contains(id) || allowed?.Contains(id) != true)
                        throw new InvalidOperationException("The planned route referenced an unknown live connection.");

                    checkedCandidates++;
                    var connected = false;
                    foreach (var probe in candidates[id])
                    {
                        var measuredCount = checks?.MeasuredWalks;
                        if (!await CheckProbeAsync(reverse ? localGoal!.Value : start, probe, reverse)
                                .ConfigureAwait(false))
                            continue;
                        replan |= checks?.MeasuredWalks != measuredCount;
                        connected = true;
                        break;
                    }

                    if (connected)
                        confirmed.Add(dependency);
                    else
                    {
                        allowed.Remove(id);
                        replan = true;
                    }

                    if (arrivalFirst && reverse && replan)
                    {
                        if (!connected || !usedInitial || !checks!.TryKeepMeasuredShard(initial.Runtime, id, localGoal!.Value))
                            break;
                        replan = false;
                    }
                }

                if (replan) continue;

                token.ThrowIfCancellationRequested();
                keepPlan = preview || await ValidateExecutionStartAsync(startTerritory, true, token).ConfigureAwait(false);
                if (keepPlan)
                    Svc.Log.Debug("MappingTheRealm verified route after {Passes} graph searches and {Checks} live connection checks, reused snapshot for shard pricing: {Reused}",
                        pass + 1, checkedCandidates, reusedForReprice);
                return keepPlan;
            }
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Svc.Log.Debug(error, "MappingTheRealm could not verify the candidate route incrementally.");
        }
        finally
        {
            if (!preview && !keepPlan && !disposed) core.CancelExecution();
        }

        var (eagerStarts, eagerGoals, eagerDirect) = await FindRouteReachabilityAsync(
            startTerritory, start, goalTerritory, goal, directReachable, token, CheckProbeAsync).ConfigureAwait(false);
        var started = await BeginAsync(eagerStarts, eagerGoals, eagerDirect).ConfigureAwait(false);
        if (!started)
            Svc.Log.Information("MappingTheRealm no-route reachability: {Checks} distinct probes, start anchors {ReachableStarts}/{Starts}, goal anchors {ReachableGoals}/{Goals}, direct={Direct}",
                probeResults.Count, eagerStarts?.Length, starts.Count, eagerGoals?.Length, goals?.Count, eagerDirect);
        return started;
    }

    private async Task<(int[]? Start, int[]? Goal, bool? Direct)> FindRouteReachabilityAsync(
        uint startTerritory, Vector3 start, uint goalTerritory, Vector3? goal, bool? directReachable,
        CancellationToken token, Func<Vector3, ReachabilityProbe, bool, Task<bool>>? checkProbe = null)
    {
        var probes = await Svc.Framework.RunOnFrameworkThread(RouteMetrics.Timed(() =>
            ReadReachabilityProbes(startTerritory, token))).ConfigureAwait(false);
        if (probes is null)
            return (null, null, directReachable);

        var startReachable = await FindReachableNodes(
            start, probes.Where(static probe => probe.IsPlayerDestination), reverse: false, token, checkProbe).ConfigureAwait(false);
        if (goal is not { } position || goalTerritory != startTerritory)
            return (startReachable, null, directReachable);

        if (startReachable is null)
            return (null, null, directReachable);
        directReachable ??= await CanReach(start, position, token).ConfigureAwait(false);
        if (!directReachable.HasValue)
            return (null, null, null);
        var goalReachable = await FindReachableNodes(
            position, probes.Where(static probe => probe.IsGoalSource), reverse: true, token, checkProbe).ConfigureAwait(false);
        return goalReachable is null ? (null, null, directReachable) : (startReachable, goalReachable, directReachable);
    }

    private async Task<int[]?> FindReachableNodes(
        Vector3 origin,
        System.Collections.Generic.IEnumerable<ReachabilityProbe> probes,
        bool reverse,
        CancellationToken cancellationToken,
        Func<Vector3, ReachabilityProbe, bool, Task<bool>>? checkProbe)
    {
        var reachable = new System.Collections.Generic.List<int>();
        try
        {
            foreach (var node in probes.GroupBy(static probe => probe.NodeId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var probe in node)
                {
                    if (await (checkProbe?.Invoke(origin, probe, reverse) ??
                               IsReachableProbeAsync(origin, probe, reverse, cancellationToken)).ConfigureAwait(false))
                    {
                        reachable.Add(node.Key);
                        break;
                    }
                }
            }
            return reachable.ToArray();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Svc.Log.Warning(exception, "local navigation live reachability failed; using native static reachability");
            return null;
        }
    }

    private ReachabilityProbe[]? ReadReachabilityProbes(uint territory, CancellationToken token, RuntimeQueryContext? snapshot = null)
    {
        token.ThrowIfCancellationRequested();
        return !disposed && Svc.ClientState.TerritoryType == territory && localNavigation.IsReady &&
            core.NeedsLiveReachability(territory, snapshot) ? core.GetReachabilityProbes(territory) : null;
    }

    private async Task<bool> IsReachableProbeAsync(
        Vector3 origin, ReachabilityProbe probe, bool reverse, CancellationToken token, FlightRouteChecks? checks = null)
    {
        if (!reverse && probe.IsGroundExitCandidate)
        {
            await localNavigation.WaitForLandingMeshAsync(Svc.ClientState.TerritoryType, token).ConfigureAwait(false);
            return await FindGroundExitPathAsync(origin, [probe.Position], token, probe.IsGroundExitCenter)
                .ConfigureAwait(false) is not null;
        }

        var from = reverse ? probe.Position : origin;
        var to = reverse ? origin : probe.Position;
        var lengths = reverse ? checks?.GoalWalkLengths : checks?.StartWalkLengths;
        if (Vector3.DistanceSquared(from, to) < 0.01f)
        {
            lengths?.TryAdd((probe.NodeId, origin), Vector3.Distance(from, to));
            return true;
        }

        var leg = new FlightLeg(Svc.ClientState.TerritoryType, from, to);
        if (!reverse && checks != null && !ReferenceEquals(checks, routeFlightChecks) &&
            checks.WarpCrossings.GetValueOrDefault(leg).HasValue) return true;
        if (checks != null && ReferenceEquals(checks, routeFlightChecks) && MeasuredConnection(leg) is { } cached)
        {
            token.ThrowIfCancellationRequested();
            lengths?.TryAdd((probe.NodeId, origin), RouteLength.Measure(cached, from, to));
            return true;
        }

        Vector3? partialEnd = null;
        float? partialLength = null;
        var path = await FindCompleteWalkingPathAsync(from, to, token, (partialPath, last) =>
        {
            partialEnd = partialPath[last];
            if (lengths is not null)
                partialLength = RouteLength.Measure(partialPath, from, to, last + 1);
        }).ConfigureAwait(false);
        if (path.Count > 0)
        {
            lengths?.TryAdd((probe.NodeId, origin), RouteLength.Measure(path, from, to));
            return true;
        }

        if (reverse && await Svc.Framework.RunOnFrameworkThread(() => IsTerminalInteractable(Svc.ClientState.TerritoryType, origin))
                .WaitAsync(token).ConfigureAwait(false))
        {
            if (partialEnd is null &&
                await FindInteractionWalkAsync(from, to, token).ConfigureAwait(false) is { Count: > 0 } approach)
            {
                partialEnd = approach[^1];
                partialLength = RouteLength.Measure(approach, from, approach[^1]);
            }
            if (partialEnd is { } floorEnd &&
                await Svc.Framework.RunOnFrameworkThread(() => GetTerminalInteractionTarget() is null
                        ? WalkingPathValidation.IsInteractionApproachFloor(floorEnd, origin,
                            WalkingPathValidation.UnloadedApproachRadius(terminalInteractableRange), origin.Y)
                        : IsWalkableInteractionApproach(floorEnd))
                    .WaitAsync(token).ConfigureAwait(false))
            {
                if (partialLength is { } length)
                    lengths?.TryAdd((probe.NodeId, origin), length);
                return true;
            }
        }

        if (!probe.IsScriptedShard ||
            await Svc.Framework.RunOnFrameworkThread(() => FindShardFloor(probe.Position))
                .WaitAsync(token).ConfigureAwait(false) is not { } floor)
            return false;
        path = await FindCompleteWalkingPathAsync(reverse ? floor : origin, reverse ? origin : floor, token)
            .ConfigureAwait(false);
        if (path.Count == 0)
            return false;
        lengths?.TryAdd((probe.NodeId, origin), RouteLength.Measure(path, reverse ? floor : from, reverse ? to : floor));
        return true;
    }

    private async Task<(Vector3 Destination, List<Vector3> Path, Vector3? Trigger)?> FindGroundExitPathAsync(
        Vector3 start, IEnumerable<Vector3> candidates, CancellationToken token, bool tryCenterApproaches = true, bool walkOnly = false)
    {
        Vector3? center = null;
        foreach (var candidate in candidates)
        {
            var isCenter = tryCenterApproaches;
            if (isCenter) center = candidate;
            tryCenterApproaches = false;
            var floor = await FindExitFloorAsync(candidate).ConfigureAwait(false);
            if (floor is not { } destination)
                continue;

            if (Vector3.DistanceSquared(start, destination) < 0.01f)
                return (destination, [destination], null);
            var path = await localNavigation.Pathfind(start, destination, fly: false, token, walkOnly: walkOnly || !PlanningOptions.UseJumps,
                jumpsRequested: PlanningOptions.JumpsRequested).ConfigureAwait(false);
            if (WalkingPathValidation.ReachesDestination(path, start, destination))
                return (destination, path, null);

            if (isCenter)
            {
                foreach (var point in WalkingPathValidation.CenteredExitApproaches(start, destination))
                {
                    if (await FindExitFloorAsync(point).ConfigureAwait(false) is not { } stagingFloor ||
                        !WalkingPathValidation.CanStepIntoExit(stagingFloor, destination))
                        continue;

                    var approachPath = Vector3.DistanceSquared(start, stagingFloor) < 0.01f
                        ? [stagingFloor]
                        : await FindCompleteWalkingPathAsync(start, stagingFloor, token, walkOnly: walkOnly).ConfigureAwait(false);
                    if (approachPath.Count > 0)
                        return (stagingFloor, approachPath, destination);
                }
            }

            if (WalkingPathValidation.TryGetExitApproach(path, destination, out var approach))
            {
                path.RemoveAt(path.Count - 1);
                return (approach, path, destination);
            }
        }
        if (walkOnly || center is not { } missed || await FindExitEntranceAsync(missed).ConfigureAwait(false) is not { } entrance)
            return null;
        var walk = await FindCompleteWalkingPathAsync(start, entrance, token).ConfigureAwait(false);
        return walk.Count > 0 ? (entrance, walk, null) : null;

        Task<Vector3?> FindExitEntranceAsync(Vector3 point) => Svc.Framework.RunOnFrameworkThread(() =>
        {
            if (localNavigation.IsDivePosition(point)) return null;
            var boxes = localNavigation.ExitBoxes;
            foreach (var box in boxes)
                if (TravelData.GetExitRanges().TryGetValue(box.Id, out var exit) && exit.Position == point &&
                    exit.Arrival?.Location is { } arrival)
                    return Navigation.ExitBox.Entrance(boxes, box.Id, arrival.Position3D, spot => localNavigation.FindNearbyGround(spot, 0.5f, 48f));
            return null;
        }).WaitAsync(token);

        Task<Vector3?> FindExitFloorAsync(Vector3 point) => Svc.Framework.RunOnFrameworkThread(() =>
            localNavigation.FindNearbyGround(point, 0.5f, 48f) ??
            localNavigation.FindLandableFloor(point + Vector3.UnitY, 0.5f)).WaitAsync(token);
    }

    private async Task<bool?> CanReach(
        Vector3 from,
        Vector3 to,
        CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Vector3.DistanceSquared(from, to) < 0.01f ||
                   (await FindCompleteWalkingPathAsync(from, to, cancellationToken)
                       .ConfigureAwait(false)).Count > 0;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            Svc.Log.Warning(exception, "local navigation direct-goal reachability failed; using native static reachability");
            return null;
        }
    }

    private async Task<System.Collections.Generic.List<Vector3>> FindCompleteWalkingPathAsync(
        Vector3 from, Vector3 to, CancellationToken cancellationToken, Action<List<Vector3>, int>? recordPartialEnd = null, bool walkOnly = false)
    {
        var reservations = sprintReservations;
        var territory = Svc.ClientState.TerritoryType;
        var path = await localNavigation.Pathfind(from, to, fly: false, cancellationToken, walkOnly: walkOnly || !PlanningOptions.UseJumps,
            jumpsRequested: PlanningOptions.JumpsRequested).ConfigureAwait(false);
        if (path.Count == 0) return path;
        if (WalkingPathValidation.ReachesDestination(path, from, to))
        {
            if (reservations != null && path is MeasuredPath measured &&
                measured.Route.Exists(static point => point.Transfer is { Plan.Sprint: true } or { Plan.Kind: MappingTheRealm.Ground.TransferKind.Drop }))
                reservations.Require(territory, to);
            return path;
        }

        var last = WalkingPathValidation.LastMeasuredIndex(path, to);
        if (last >= 0)
            recordPartialEnd?.Invoke(path, last);
        Svc.Log.Debug("MappingTheRealm rejected incomplete walking path from {Start} to {Goal}, " +
                      "{Waypoints} waypoints, final two {Previous} and {Last}",
            from, to, path.Count, path.Count > 1 ? path[^2] : from, path[^1]);
        return [];
    }
}
