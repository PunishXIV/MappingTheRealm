using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using MappingTheRealm.Navigation;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Terrain;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private sealed record DiveApproach(Vector3 Goal, Vector3 Surface, List<Vector3>? ShorePath,
        Vector3? UnderwaterStart = null, List<Vector3>? UnderwaterPath = null);
    private readonly DiveMovement diveMovement = new();
    private DiveApproach? localDiveApproach;
    private Task<List<Vector3>>? divePath;
    private DateTime diveEntryReachedAt;
    private DateTime diveDismountStartedAt;

    private async Task<MeasuredPath?> FindDiveCrossingAsync(Vector3 start, Vector3 goal, CancellationToken cancellation, bool disconnectedOnly = false)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        budget.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return await MeasureDiveCrossingAsync(start, goal, disconnectedOnly, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<MeasuredPath?> MeasureDiveCrossingAsync(Vector3 start, Vector3 goal, bool disconnectedOnly, CancellationToken token)
    {
        var scene = await Svc.Framework.RunOnFrameworkThread(() =>
            !disposed && localNavigation.DiveScene() is { } current &&
            !Svc.Condition[ConditionFlag.Diving] && !Svc.Condition[ConditionFlag.InFlight] &&
            !current.Water.Divable(start) && !current.Water.Divable(goal) &&
            !current.Water.IsSubmergedLand(start) && !current.Water.IsSubmergedLand(goal) && DiveMovement.IsUnlocked()
                ? current : default).WaitAsync(token).ConfigureAwait(false);
        if (scene.Mesh == null) return null;

        var jumps = PlanningOptions.PlansJumps;
        var shores = await Task.Run(() => GroundRoutes.CrossingShores(scene.Mesh.World, scene.Mesh.Locator, scene.Water, start, goal, jumps, token, disconnectedOnly), token)
            .ConfigureAwait(false);
        if (shores.Entries.Length == 0 || shores.Exits.Length == 0) return null;
        var candidates = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            List<(Vector3 Surface, Vector3 Underwater)> Verify(Vector3[] points)
            {
                var verified = new List<(Vector3, Vector3)>();
                if (!ReferenceEquals(localNavigation.DiveScene()?.Mesh, scene.Mesh)) return verified;
                foreach (var point in points)
                {
                    if (DiveMovement.FindEntry(point) is not { } entry || !scene.Water.Divable(entry.Underwater)) continue;
                    verified.Add(entry);
                    if (verified.Count == 3) break;
                }
                return verified;
            }
            return (entries: Verify(shores.Entries), exits: Verify(shores.Exits));
        }).WaitAsync(token).ConfigureAwait(false);

        if (candidates.exits.Count == 0) return null;
        foreach (var entry in candidates.entries)
        {
            if (await FindCompleteWalkingPathAsync(start, entry.Surface, token).ConfigureAwait(false)
                is not MeasuredPath { Route: GroundRoute approach } first || approach.Count == 0) continue;
            foreach (var (exit, below) in candidates.exits)
            {
                if (!GroundRoutes.HasWaterTravel(entry.Surface, exit)) continue;
                if (await localNavigation.Pathfind(entry.Underwater, below, true, token).ConfigureAwait(false)
                    is not MeasuredPath swim || !GroundRoutes.StaysInWater(scene.Water, entry.Underwater, swim.Route) ||
                    Vector3.DistanceSquared(swim[^1], below) > 1) continue;
                if (await FindCompleteWalkingPathAsync(exit, goal, token, walkOnly: true).ConfigureAwait(false)
                    is not MeasuredPath last || !localNavigation.IsCurrent(last) || !localNavigation.IsCurrent(first) ||
                    !localNavigation.IsCurrent(swim)) continue;
                if (approach[^1].Transfer != null || approach[^1].Type is WaypointKind.Surface or WaypointKind.Dive) continue;
                approach.Add(new(entry.Surface, WaypointKind.Dive));
                approach.AddRange(swim.Route);
                approach.Add(new(exit, WaypointKind.Surface));
                approach.AddRange(last.Route);
                return new MeasuredPath(approach, first.Scene);
            }
        }
        return null;
    }

    private async Task<bool> TryBeginDiveApproachAsync(uint territory, Vector3 start, Vector3 goal, CancellationToken token,
        Action<List<Vector3>> recordDirectFlightPath)
    {
        var (surface, swimming, diving, blocked) = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            if (disposed || !localNavigation.IsReady)
                return ((Vector3?)null, false, false, "the navmesh is unavailable");
            if (!DiveMovement.IsUnlocked())
                return ((Vector3?)null, false, false, "diving is locked");
            if (localNavigation.IsSubmergedLand(start) || localNavigation.IsSubmergedLand(goal))
                return ((Vector3?)null, false, false, "the route includes a dry underwater area");
            if (Svc.Condition[ConditionFlag.InFlight] && !Svc.Condition[ConditionFlag.Diving])
                return ((Vector3?)null, false, false, "the character is in flight");
            return (DiveMovement.FindSurfaceAbove(goal), Svc.Condition[ConditionFlag.Swimming],
                Svc.Condition[ConditionFlag.Diving], (string?)null);
        }).WaitAsync(token).ConfigureAwait(false);
        if (surface is not { } water || water.Y - goal.Y < 2f)
        {
            Svc.Log.Verbose("MappingTheRealm skipped a dive approach to {Goal}: {Reason:l}", goal,
                blocked ?? "no verified water surface at least 2 yalms above the goal");
            return false;
        }

        List<Vector3>? shorePath = null;
        if (!diving && (!swimming || !AtWaterEntry(start, water)))
            shorePath = await FindCompleteWalkingPathAsync(start, water, token).ConfigureAwait(false);

        var approach = new DiveApproach(goal, water, null);
        var length = water.Y - goal.Y;
        if (diving)
        {
            var underwater = await FindVerifiedDivePathAsync(start, approach, token, recordDirectFlightPath).ConfigureAwait(false);
            if (underwater.Count == 0)
                return false;
            approach = approach with { UnderwaterStart = start, UnderwaterPath = underwater };
            length = RouteLength.Measure(underwater, start, goal);
        }
        else
        {
            var verified = await FindDiveApproachAsync(start, goal, water, swimming, shorePath, token).ConfigureAwait(false);
            if (verified is not { } plan)
                return false;
            (approach, length) = plan;
        }

        var started = await RunSnapshotQueryAsync(territory, start,
            snapshot => core.BeginLocalExecution(snapshot, territory, start, goal, length), token,
            (result, cancellation) => ValidateExecutionStartAsync(territory, result, cancellation)).ConfigureAwait(false);
        if (!started)
            return false;

        localDiveApproach = approach;
        await ResetExecutionStateAsync(true, token).ConfigureAwait(false);
        Svc.Log.Information("MappingTheRealm planned a dive via water surface {Surface} to {Goal}", approach.Surface, goal);
        return true;
    }

    private async Task<(DiveApproach Approach, float Length)?> FindDiveApproachAsync(Vector3 start, Vector3 goal,
        Vector3 water, bool swimming, List<Vector3>? shorePath, CancellationToken token)
    {
        var entries = await Svc.Framework.RunOnFrameworkThread(() =>
            DiveEntries.Find(start, goal, water, shorePath, DiveMovement.FindEntry, token))
            .WaitAsync(token).ConfigureAwait(false);

        foreach (var entry in entries)
        {
            var walk = swimming && Vector2.DistanceSquared(new(start.X, start.Z), new(entry.Surface.X, entry.Surface.Z)) <= 0.75f * 0.75f
                ? null
                : await FindCompleteWalkingPathAsync(start, entry.Surface, token).ConfigureAwait(false);
            if (walk is { Count: 0 })
                continue;
            var approach = new DiveApproach(goal, entry.Surface, walk);
            var underwater = await FindVerifiedDivePathAsync(entry.Underwater, approach, token).ConfigureAwait(false);
            if (underwater.Count != 0)
                return (approach, entry.Surface.Y - entry.Underwater.Y + RouteLength.Measure(underwater, entry.Underwater, goal) +
                    (walk is null ? 0f : RouteLength.Measure(walk, start, entry.Surface)));
        }
        Svc.Log.Debug("MappingTheRealm found no connected dive entry for {Goal} after checking {Count} candidates", goal, entries.Length);
        return null;
    }

    private bool ReadyForDiveMove(MappingCommand command, Vector3 position)
    {
        if (mountDenied || Svc.Condition[ConditionFlag.InCombat] ||
            !movementConfiguration.ShouldMountForDive(Vector3.Distance(position, command.Position), command.DismountBeforeMove))
            return true;
        if (TryFinishMounting(out var reason)) return true;
        if (reason == null) return false;

        mountDenied = true;
        RecordRouteActivity("Continuing underwater without a mount", reason);
        return true;
    }

    private bool AdvanceDiveApproach(MappingCommand command, DiveApproach dive, out string? failure)
    {
        failure = null;
        if (Svc.Objects.LocalPlayer is not { } player || !IsReadyForMovement())
            return false;

        var now = DateTime.UtcNow;
        var diving = Svc.Condition[ConditionFlag.Diving];
        if (commandPhase == 0)
        {
            if (diving)
            {
                commandPhase = 2;
                commandStarted = now;
                return false;
            }

            if (Svc.Condition[ConditionFlag.Mounted])
            {
                if (diveDismountStartedAt == default)
                {
                    diveDismountStartedAt = now;
                    commandLastAttempt = default;
                }
                moveProgressAt = now;
                if (now - diveDismountStartedAt > TimeSpan.FromSeconds(10))
                    failure = "The character did not dismount before the water entry.";
                else if (commandLastAttempt == default || now - commandLastAttempt >= TimeSpan.FromSeconds(1))
                {
                    commandLastAttempt = now;
                    Dismount();
                }
                return false;
            }
            diveDismountStartedAt = default;

            if (Svc.Condition[ConditionFlag.Swimming] && AtWaterEntry(player.Position, dive.Surface))
            {
                if (localNavigation.IsPathRunning && !HasMoveStalled(player.Position, groundMove: true))
                    return false;
                if (diveEntryReachedAt == default)
                    diveEntryReachedAt = now;
                if (localNavigation.IsPathRunning)
                {
                    localNavigation.StopMovement();
                    return false;
                }
                if (commandLastAttempt != default && now - commandLastAttempt < TimeSpan.FromMilliseconds(500))
                    return false;
                commandLastAttempt = now;
                if (diveMovement.TryStart())
                {
                    commandPhase = 1;
                    commandStarted = now;
                    Svc.Log.Information("MappingTheRealm started diving at {Position}", player.Position);
                    return false;
                }
                if (now - diveEntryReachedAt > TimeSpan.FromSeconds(30))
                    failure = $"The client did not allow a dive at the water entry: {diveMovement.DescribeStartFailure()}.";
                return false;
            }

            diveEntryReachedAt = default;
            if (!commandIssued && dive.ShorePath is { } path)
            {
                commandIssued = TrySubmitMove(dive.Surface, 0, path: path);
                if (!commandIssued && now - commandStarted >= TimeSpan.FromSeconds(10))
                    failure = "local navigation did not accept movement to the verified water entry.";
            }
            else if (commandIssued && now - commandLastAttempt >= MoveStartupGrace &&
                     !localNavigation.IsSimplePathfindInProgress)
            {
                var shorePathRunning = localNavigation.IsPathRunning;
                moveObserved |= shorePathRunning;
                var stalled = shorePathRunning && HasMoveStalled(player.Position, groundMove: true);
                if (stalled && !Svc.Condition[ConditionFlag.Swimming] && TryJumpAfterGroundStall(player.Position))
                    return false;
                if (!shorePathRunning || stalled)
                {
                    if (shorePathRunning) localNavigation.StopMovement();
                    failure = $"Movement stopped before reaching the verified water entry {dive.Surface}. " +
                              DescribeMoveEnd(command, player.Position, null);
                }
            }
            return false;
        }

        if (commandPhase == 1)
        {
            if (diving)
            {
                commandIssued = false;
                commandLastAttempt = default;
                commandPhase = 2;
                commandStarted = now;
            }
            else if (now - commandStarted > TimeSpan.FromSeconds(12))
                failure = "The dive did not enter underwater movement.";
            return false;
        }

        if (!diving)
        {
            failure = "The character left underwater movement before reaching the destination.";
            return false;
        }

        var terminal = IsTerminalInteractable(command.TargetTerritoryId, command.Position);
        var reached = terminal
            ? IsTerminalInteractionReady(player.Position, "dive", allowDiving: true)
            : Vector3.DistanceSquared(player.Position, dive.Goal) <= 1.5f * 1.5f;
        if (reached)
        {
            if (localNavigation.IsPathRunning)
                localNavigation.StopMovement();
            return true;
        }

        if (commandPhase == 2)
        {
            if (!ReadyForDiveMove(command, player.Position)) return false;
            divePath ??= dive.UnderwaterStart is { } plannedStart && dive.UnderwaterPath is { } plannedPath &&
                         Vector3.DistanceSquared(player.Position, plannedStart) <= 1f
                ? Task.FromResult(plannedPath)
                : FindVerifiedDivePathAsync(player.Position, dive);
            if (!divePath.IsCompleted)
                return false;
            var path = divePath.GetAwaiter().GetResult();
            if (path.Count == 0 || !TrySubmitMove(path[^1], 2, path: path))
                failure = "local navigation did not provide a complete underwater path.";
            else
                commandPhase = 3;
            return false;
        }

        var running = localNavigation.IsPathRunning;
        moveObserved |= running;
        if (!running && now - commandLastAttempt < MoveStartupGrace)
            return false;
        if (!running || HasMoveStalled(player.Position, groundMove: false))
        {
            localNavigation.StopMovement();
            failure = DescribeMoveEnd(command, player.Position, terminal ? terminalInteractableBaseId : null);
        }
        return false;
    }

    private async Task<List<Vector3>> FindVerifiedDivePathAsync(Vector3 start, DiveApproach dive, CancellationToken token = default,
        Action<List<Vector3>>? recordDirectFlightPath = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(queryLifetime.Token, token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var path = await localNavigation.Pathfind(start, dive.Goal, fly: true, timeout.Token).ConfigureAwait(false);
            recordDirectFlightPath?.Invoke(path);
            var last = WalkingPathValidation.LastMeasuredIndex(path, dive.Goal);
            if (last < 0 || Vector3.DistanceSquared(path[last], dive.Goal) > 1f)
                return [];

            for (var index = 0; index <= last; index++)
                if (path[index].Y > dive.Surface.Y + 0.5f)
                    return [];

            if (last < path.Count - 1)
                path.RemoveAt(path.Count - 1);
            return path;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Svc.Log.Debug(exception, "MappingTheRealm underwater path query failed");
        }
        return [];
    }

    private static bool AtWaterEntry(Vector3 player, Vector3 surface) =>
        new Vector2(player.X - surface.X, player.Z - surface.Z).LengthSquared() <= 9f &&
        MathF.Abs(player.Y - surface.Y) <= 3f;
}
