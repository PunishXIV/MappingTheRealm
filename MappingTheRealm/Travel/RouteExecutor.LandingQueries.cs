using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Models;
using TravelCost = MappingTheRealm.WorldTravel.MappingNavigator.TravelCostModel;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private async Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?>
        PlanNpcLandingAsync(uint territory, Vector3 start, CancellationToken token, BenchmarkCase? probe = null)
    {
        if (!await localNavigation.WaitForLandingMeshAsync(territory, token).ConfigureAwait(false))
            return null;
        return await Svc.Framework.Run(() => FindNpcLandingPathAsync(start, token, probe), token)
            .WaitAsync(token).ConfigureAwait(false);
    }

    private async Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?>
        FindNpcLandingPathAsync(Vector3 start, CancellationToken token = default, BenchmarkCase? probe = null,
            (Vector3 Position, float Radius)? intermediate = null)
    {
        (Vector3 Start, Vector3 Destination, List<Vector3> Path)? best = null;
        float bestSeconds = float.PositiveInfinity;
        try
        {
            var target = probe == null && intermediate == null ? GetTerminalInteractionTarget() : null;
            var position = probe?.Goal ?? intermediate?.Position ?? target?.Position ?? terminalInteractablePosition;
            var anchor = localNavigation.FindNearbyGround(position, 0.25f, 0.5f);

            var direction = new Vector2(start.X - position.X, start.Z - position.Z);
            direction = direction.LengthSquared() > 0.25f ? Vector2.Normalize(direction) : Vector2.UnitX;
            var side = new Vector2(-direction.Y, direction.X);
            var left = Vector2.Normalize(direction + side);
            var right = Vector2.Normalize(direction - side);
            Vector2[] approaches = [direction, left, right, side, -side, -left, -right, -direction];
            var combinedRadius = (probe?.Radius ?? intermediate?.Radius ?? target?.HitboxRadius ?? 0f) + (Svc.Objects.LocalPlayer?.HitboxRadius ?? 0f);
            var requestedRange = probe == null && intermediate == null ? terminalInteractableRange : 0f;
            float[] distances = [3.5f, 5f, 1.75f, 8f, 12f];
            var floors = distances.SelectMany(distance => approaches.Select(side => position +
                    new Vector3(side.X * distance, 2f, side.Y * distance)))
                .Select(FindFloorUnder)
                .OfType<Vector3>()
                .Where(floor => WalkingPathValidation.IsNpcLandingFloor(floor - position))
                .Select(floor => (floor, inRange: WalkingPathValidation.CanInteractFromNpcLanding(
                    position - floor, requestedRange, combinedRadius)))
                .ToArray();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(queryLifetime.Token, routeFlightToken, token);
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            var targets = floors.Where(f => f.inRange)
                .Select(f => f.floor + Vector3.UnitY * WalkingPathValidation.NpcLandingHoverHeight).Distinct().ToArray();
            if (targets.Length == 0 && intermediate == null && probe == null && anchor is { } surface &&
                localNavigation.IsSwimSurface(surface))
            {
                targets = approaches.Select(offset => surface + new Vector3(offset.X, 0, offset.Y) * 1.75f)
                    .Where(point => WalkingPathValidation.CanInteractFromNpcLanding(position - point, requestedRange, combinedRadius) &&
                        localNavigation.IsSwimSurface(point))
                    .Select(point => point + Vector3.UnitY * WalkingPathValidation.NpcLandingHoverHeight).ToArray();
            }
            if (targets.Length != 0 &&
                await FindLandingFlightAsync(start, targets, WalkingPathValidation.NpcLandingHoverHeight, timeout.Token).ConfigureAwait(false) is { } direct)
            {
                best = (start, direct[^1], direct);
                bestSeconds = RouteLength.Measure(direct, start, direct[^1]) / TravelCost.FlySpeed;
                timeout.CancelAfter(60);
            }

            if (anchor is not { } endPoint || Vector3.DistanceSquared(endPoint, position) > 0.5f * 0.5f)
                return best;
            float Estimate(Vector3 floor) =>
                Vector3.Distance(start, floor + Vector3.UnitY * WalkingPathValidation.NpcLandingHoverHeight) / TravelCost.FlySpeed
                + Vector3.Distance(floor, endPoint) / TravelCost.WalkSpeed;
            foreach (var floor in floors.Where(f => !f.inRange).Select(f => f.floor).Distinct().OrderBy(Estimate))
            {
                if (Estimate(floor) >= bestSeconds) break;
                if (best != null && !IsGentle(floor)) continue;
                var walk = await localNavigation.Pathfind(floor, endPoint, fly: false, timeout.Token, walkOnly: !PlanningOptions.UseJumps,
                    jumpsRequested: PlanningOptions.JumpsRequested).ConfigureAwait(false);
                float walkLength = RouteLength.Measure(walk, floor, endPoint);
                if (!WalkingPathValidation.ReachesDestination(walk, floor, endPoint, snapTolerance: 0.35f) ||
                    walkLength > 13f)
                    continue;

                var destination = floor with { Y = floor.Y + WalkingPathValidation.NpcLandingHoverHeight };
                using var flightTimeout = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
                flightTimeout.CancelAfter(TimeSpan.FromSeconds(2.5));
                try
                {
                    var flight = await localNavigation.Pathfind(start, destination, fly: true, flightTimeout.Token).ConfigureAwait(false);
                    var end = WalkingPathValidation.LastMeasuredIndex(flight, destination);
                    if (end >= 0 && Vector3.DistanceSquared(flight[end], destination) <= 0.5f * 0.5f)
                    {
                        float seconds = RouteLength.Measure(flight, start, destination) / TravelCost.FlySpeed + walkLength / TravelCost.WalkSpeed;
                        if (seconds >= bestSeconds) continue;
                        if (best == null) timeout.CancelAfter(60);
                        best = (start, destination, flight);
                        bestSeconds = seconds;
                    }
                }
                catch (OperationCanceledException) when (!timeout.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException) when (best != null && !token.IsCancellationRequested &&
            !routeFlightToken.IsCancellationRequested && !queryLifetime.IsCancellationRequested) { return best; }
        catch (Exception) when (probe != null) { throw; }
        catch (OperationCanceledException) { return null; }
        catch (Exception exception)
        {
            Svc.Log.Debug(exception, "MappingTheRealm could not verify a landing spot beside the NPC");
        }

        return best;
    }

    internal async Task<bool> PreviewLandingAsync(Vector3 start, BenchmarkCase probe, CancellationToken token) =>
        await PlanNpcLandingAsync(probe.Territory, start, token, probe).ConfigureAwait(false) != null;

    private bool IsTerminalNpc(IGameObject? target) =>
        IsNpc(target, terminalInteractableBaseIds is [var id] ? id : 0);

    private static bool IsNpc(IGameObject? target, uint baseId) => target is not null
        ? target.ObjectKind == ObjectKind.EventNpc
        : baseId != 0 && Svc.Data.GetExcelSheet<ENpcBase>().GetRowOrDefault(baseId).HasValue;

    private bool IsGentle(Vector3 floor) => WalkingPathValidation.IsGentleLandingFloor(floor,
        point => localNavigation.FindLandableFloor(point + Vector3.UnitY, .1f));

    private async Task<MeasuredPath?> FindLandingFlightAsync(Vector3 start, Vector3[] targets, float hover, CancellationToken token)
    {
        bool HasRoom(Vector3 target)
        {
            var floor = target - Vector3.UnitY * hover;
            if (!IsGentle(floor)) return false;
            var direction = (floor - start) with { Y = 0 };
            if (direction.LengthSquared() < .25f) return true;
            var ahead = floor + Vector3.Normalize(direction) * .5f;
            return localNavigation.FindLandableFloor(ahead + Vector3.UnitY, .1f) is { } next &&
                WalkingPathValidation.IsMatchingLandingSurface(ahead, next) &&
                WalkingPathValidation.StaysOverInteractionFloor(next, ahead);
        }

        var preferred = targets.Where(HasRoom).ToArray();
        if (preferred.Length == 0 || preferred.Length == targets.Length)
            return await localNavigation.FirstFlightAsync(start, targets, token).ConfigureAwait(false);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(500);
        try
        {
            if (await localNavigation.FirstFlightAsync(start, preferred, budget.Token).ConfigureAwait(false) is { } path)
                return path;
            targets = targets.Except(preferred).ToArray();
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !token.IsCancellationRequested) { }
        return await localNavigation.FirstFlightAsync(start, targets, token).ConfigureAwait(false);
    }

    private async Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?> FindAlternateLandingPathAsync(
        MappingCommand command, IGameObject target, Vector3 start)
    {
        var position = target.Position;
        var range = GetCustomInteractionRange(command);
        if (range <= 0)
            range = GetDefaultLandingRange(target, Svc.Objects.LocalPlayer?.HitboxRadius ?? 0f);
        var heading = MathF.Atan2(start.Z - position.Z, start.X - position.X);
        var candidates = new List<Vector3>();
        var npc = target.ObjectKind == ObjectKind.EventNpc;
        float hover = npc ? WalkingPathValidation.NpcLandingHoverHeight : WalkingPathValidation.InteractionHoverHeight;
        foreach (var radius in npc ? new[] { 1f, 2.5f } : new[] { 1f })
        foreach (var side in new[] { 0, 1, -1, 2, -2, 3, -3, 4 })
        {
            var angle = heading + side * MathF.Tau / 8;
            var probe = start + new Vector3(MathF.Cos(angle) * radius, 2f, MathF.Sin(angle) * radius);
            if (FindFloorUnder(probe) is not { } floor ||
                !WalkingPathValidation.IsInteractionApproachFloor(floor, position, range, position.Y) ||
                npc && !WalkingPathValidation.IsNpcLandingFloor(floor - position)) continue;
            if (FindInteractionCollisionFloor(floor + Vector3.UnitY * 2) is { } collision &&
                (!WalkingPathValidation.IsMatchingLandingSurface(floor, collision) ||
                 !WalkingPathValidation.StaysOverInteractionFloor(collision, floor))) continue;
            candidates.Add(floor + Vector3.UnitY * hover);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(queryLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            if (candidates.Count != 0 &&
                await FindLandingFlightAsync(start, candidates.ToArray(), hover, timeout.Token).ConfigureAwait(false) is { } path)
                return (start, path[^1], path);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            Svc.Log.Debug(exception, "MappingTheRealm could not verify an alternate landing spot");
        }
        return null;
    }

    private async Task<bool> TryBeginDryInteractionApproachAsync(uint territory, Vector3 start, Vector3 goal, CancellationToken token)
    {
        var path = await localNavigation.Pathfind(start, goal, fly: false, token, walkOnly: !PlanningOptions.UseJumps,
            jumpsRequested: PlanningOptions.JumpsRequested).ConfigureAwait(false);
        var last = WalkingPathValidation.LastMeasuredIndex(path, goal);
        if (last < 0 || Vector3.DistanceSquared(path[last], goal) > 49f ||
            Vector3.DistanceSquared(path[last], start) < 0.25f)
            return false;

        var approach = path[last];
        var length = RouteLength.Measure(path, start, approach, last + 1);
        var started = await RunSnapshotQueryAsync(territory, start,
            snapshot => core.BeginLocalExecution(snapshot, territory, start, approach, length), token,
            (result, cancellation) => ValidateExecutionStartAsync(territory, result, cancellation)).ConfigureAwait(false);
        if (!started) return false;
        localInteractionApproach = approach;
        await ResetExecutionStateAsync(true, token).ConfigureAwait(false);
        return true;
    }

    private bool optionalCloseApproach;

    private async Task FinishCloseInteractionAsync(CancellationToken token)
    {
        var (territory, start) = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            var current = Svc.ClientState.TerritoryType;
            var position = Svc.Objects.LocalPlayer?.Position;
            if (position is { } here && IsReadyForMovement() && IsGroundedForInteraction() && !Svc.Condition[ConditionFlag.Swimming] &&
                !Svc.Condition[ConditionFlag.Diving] && GetTerminalInteractionTarget() is { } target &&
                WalkingPathValidation.PrefersCloseInteraction(
                    (FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind)target.ObjectKind, target.Position - here))
                return (current, position);
            return (current, (Vector3?)null);
        }).WaitAsync(token).ConfigureAwait(false);
        if (start is not { } origin)
            return;

        var stopVersion = Volatile.Read(ref routeStopVersion);
        using var search = CancellationTokenSource.CreateLinkedTokenSource(token, queryLifetime.Token);
        search.CancelAfter(TimeSpan.FromSeconds(2));
        (Vector3 Position, float Length, bool Flying, bool UsesPlacement)? approach;
        try
        {
            approach = await FindLocalInteractionApproachAsync(origin, null, null, search.Token,
                preferredRange: WalkingPathValidation.CloseInteractionRange - 0.25f).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && !queryLifetime.IsCancellationRequested)
        {
            return;
        }
        if (approach is not { Flying: false, UsesPlacement: false, Length: <= 12f } close)
            return;
        if (stopVersion != Volatile.Read(ref routeStopVersion))
            throw new OperationCanceledException("MappingTheRealm route was stopped.", token);

        optionalCloseApproach = true;
        terminalInteractableRange = WalkingPathValidation.CloseInteractionRange;
        try
        {
            await ExecuteWithWarpRetryAsync(territory, origin, async (source, current, _) =>
            {
                var started = await RunSnapshotQueryAsync(source, current,
                    snapshot => core.BeginLocalExecution(snapshot, source, current, close.Position, close.Length), token,
                    (result, cancellation) => ValidateExecutionStartAsync(source, result, cancellation)).ConfigureAwait(false);
                if (started)
                    localInteractionApproach = close.Position;
                await ResetExecutionStateAsync(started, token).ConfigureAwait(false);
                return started;
            }, $"close interaction range of object {terminalInteractableBaseId}", token).ConfigureAwait(false);
        }
        catch (InvalidOperationException failure) when (failure is RouteStepFailedException or RouteNotFoundException)
        {
            terminalInteractableRange = 0;
            if (!await Svc.Framework.RunOnFrameworkThread(() => Svc.Objects.LocalPlayer is { } player &&
                    IsTerminalInteractionReady(player.Position, "close approach fallback"))
                    .WaitAsync(token).ConfigureAwait(false))
                throw;
        }
        finally
        {
            optionalCloseApproach = false;
            terminalInteractableRange = 0;
        }
    }

    private async Task<(Vector3 Position, float Length, bool Flying, bool UsesPlacement)?> TryNpcLandingAsync(
        Vector3 start, CancellationToken token)
    {
        if (routeFlightChecks is not { } checks) return null;
        var landing = await PlanNpcLandingAsync(terminalInteractableTerritoryId, start, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (landing is not { } direct ||
            MovementRestrictionVolume.FindFirst(checks.Restrictions, MovementRestriction.Flight, start, direct.Path) != null)
            return null;
        var length = RouteLength.Measure(direct.Path, start, direct.Destination);
        if (!float.IsFinite(length)) return null;
        plannedNpcLanding = direct;
        return (direct.Destination - Vector3.UnitY * WalkingPathValidation.NpcLandingHoverHeight, length, true, false);
    }

    private async Task<(Vector3 Position, float Length, bool Flying, bool UsesPlacement)?> FindLocalInteractionApproachAsync(
        Vector3 start, Vector3? partialEnd, Vector3? crystalApproach, CancellationToken token, bool retryCrystal = false,
        float? preferredRange = null, bool landingChecked = false, bool walkToDoor = false)
    {
        if (walkToDoor)
        {
            var meshWait = default(DateTime);
            while (!await Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (Svc.ClientState.TerritoryType != terminalInteractableTerritoryId || disposed)
                    throw new InvalidOperationException("The residential entrance is no longer available.");
                if (localNavigation.CanSampleArea(terminalInteractableTerritoryId)) return true;
                localNavigation.CheckMeshWait(ref meshWait, "the residential entrance");
                return false;
            }).WaitAsync(token).ConfigureAwait(false))
                await Task.Delay(100, token).ConfigureAwait(false);
        }
        else if (await Svc.Framework.RunOnFrameworkThread(() => Svc.Condition[ConditionFlag.InFlight]).WaitAsync(token).ConfigureAwait(false) &&
                 !await localNavigation.WaitForLandingMeshAsync(terminalInteractableTerritoryId, token).ConfigureAwait(false))
            return null;
        var (positions, flying, usesPlacement, npc) = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            if (disposed || !localNavigation.IsReady)
                return (Array.Empty<Vector3>(), false, false, false);

            var target = GetTerminalInteractionTarget();
            var position = target?.Position ?? terminalInteractablePosition;
            var radius = preferredRange ?? (terminalInteractableRange > 0 ? terminalInteractableRange :
                crystalApproach.HasValue ? 8.5f :
                target is null ? WalkingPathValidation.UnloadedApproachRadius(terminalInteractableRange) :
                (target.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc ? 6f : 3f) +
                target.HitboxRadius + (Svc.Objects.LocalPlayer?.HitboxRadius ?? 0f));
            var preferred = crystalApproach ?? WalkingPathValidation.PreferredApproach(position, radius, partialEnd);
            float? crystalCombinedRadius = null;
            if (crystalApproach.HasValue && terminalInteractableRange <= 0 &&
                target is { ObjectKind: Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Aetheryte } &&
                ReadInteractionGeometry(target).Radius is { } crystalRadius &&
                ReadInteractionGeometry(Svc.Objects.LocalPlayer).Radius is { } playerRadius)
                crystalCombinedRadius = crystalRadius + playerRadius;
            var floors = GetInteractionApproachFloors(position, radius, preferred, crystalApproach?.Y ?? position.Y,
                crystalCombinedRadius);
            if (walkToDoor && target is { BaseId: EstateEntrance })
            {
                floors = floors.Where(point => IsInsideInteractionRange(target, position - point, diving: false));
                preferred = start;
            }
            var points = crystalApproach.HasValue
                ? floors.Where(point => Vector3.DistanceSquared(start, point) >= 0.25f * 0.25f)
                    .Skip(retryCrystal ? 4 : 0)
                    .OrderBy(point => retryCrystal ? Vector3.DistanceSquared(point, partialEnd ?? start) : 0f)
                    .Take(retryCrystal ? 8 : 4).ToArray()
                : floors.OrderBy(point => Vector3.DistanceSquared(point, preferredRange.HasValue ? start : preferred)).ToArray();
            var flying = Svc.Condition[ConditionFlag.InFlight];
            if (!flying && target != null && FindNpcWalkPoint(target, start, terminalInteractableRange) is { } walk)
                points = [walk, .. points.Where(point => point != walk)];
            return (points, flying, target is null, target?.ObjectKind == ObjectKind.EventNpc);
        }).WaitAsync(token).ConfigureAwait(false);

        try
        {
            if (!landingChecked && flying && npc && crystalApproach is null && preferredRange is null &&
                await TryNpcLandingAsync(start, token).ConfigureAwait(false) is { } approach)
                return approach;

            foreach (var point in positions)
            {
                token.ThrowIfCancellationRequested();
                if (Vector3.DistanceSquared(start, point) < 0.25f * 0.25f)
                    continue;

                var destination = flying ? point with { Y = point.Y + WalkingPathValidation.InteractionHoverHeight } : point;
                var path = await localNavigation.Pathfind(start, destination, flying, token, walkOnly: walkToDoor || !flying && !PlanningOptions.UseJumps,
                    jumpsRequested: PlanningOptions.JumpsRequested).ConfigureAwait(false);
                var last = WalkingPathValidation.LastMeasuredIndex(path, destination);
                var reachable = flying
                    ? last >= 0 && Vector3.DistanceSquared(path[last], destination) <= 1f
                    : WalkingPathValidation.ReachesDestination(path, start, destination, snapTolerance: 0.5f);
                if (reachable)
                {
                    if (walkToDoor && !flying && !usesPlacement && path is MeasuredPath measured)
                        plannedWalk = (start, destination, measured);
                    return (point, RouteLength.Measure(path, start, destination), flying, usesPlacement);
                }
            }

            if (usesPlacement && crystalApproach is null && preferredRange is null && !walkToDoor)
            {
                var candidates = await Svc.Framework.RunOnFrameworkThread(() =>
                {
                    if (!IsTerminalNpc(null) || !localNavigation.CanSampleArea(terminalInteractableTerritoryId))
                        return Array.Empty<Vector3>();
                    var radius = WalkingPathValidation.InteractionSearchRadius(terminalInteractableRange, true, false);
                    return AreaGroundSearch.FindCandidates(start, terminalInteractablePosition, radius, true,
                        localNavigation.FindNearbyGround, localNavigation.FindMapFlagFloor);
                }).WaitAsync(token).ConfigureAwait(false);
                foreach (var point in candidates.Except(positions))
                {
                    var walk = await FindDirectPath(start, point, token).ConfigureAwait(false);
                    if (walk.Length is { } length)
                        return (point, length, false, true);
                }
            }

            if (!flying && !usesPlacement && crystalApproach is null && preferredRange is null && !walkToDoor)
            {
                var target = await Svc.Framework.RunOnFrameworkThread(() => GetTerminalInteractionTarget() is
                    { ObjectKind: ObjectKind.EventNpc or ObjectKind.EventObj } live ? (Vector3?)live.Position : null)
                    .WaitAsync(token).ConfigureAwait(false);
                if (target is { } position)
                {
                    var path = await FindInteractionWalkAsync(start, position, token).ConfigureAwait(false);
                    if (path.Count != 0 && Vector3.DistanceSquared(start, path[^1]) >= 0.25f * 0.25f &&
                        await Svc.Framework.RunOnFrameworkThread(() => IsWalkableInteractionApproach(path[^1]))
                            .WaitAsync(token).ConfigureAwait(false))
                        return (path[^1], RouteLength.Measure(path, start, path[^1]), false, false);
                }
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Svc.Log.Warning(exception, "MappingTheRealm could not check approach points near interactable {BaseId}",
                terminalInteractableBaseId);
        }

        return null;
    }

    private async Task<(Vector3 Floor, float Length)?> FindObjectFlightApproachAsync(Vector3 start, Vector3 goal, CancellationToken token)
    {
        if (!await localNavigation.WaitForLandingMeshAsync(terminalInteractableTerritoryId, token).ConfigureAwait(false))
            return null;
        var hover = Vector3.UnitY * WalkingPathValidation.InteractionHoverHeight;
        var targets = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            if (!TravelPlayer.CanFly || !CanMountHere() || !localNavigation.IsReady ||
                terminalInteractableBaseIds is not [var id] || !Svc.Data.GetExcelSheet<EObj>().GetRowOrDefault(id).HasValue)
                return Array.Empty<Vector3>();
            var radius = WalkingPathValidation.UnloadedApproachRadius(terminalInteractableRange);
            return GetInteractionApproachFloors(goal, radius, goal, goal.Y, null, terminalInteractableRange)
                .Select(floor => floor + hover).ToArray();
        }).WaitAsync(token).ConfigureAwait(false);
        if (targets.Length == 0 ||
            await FindLandingFlightAsync(start, targets, hover.Y, token).ConfigureAwait(false) is not { Count: > 0 } path)
            return null;
        var length = await FindDirectFlightLengthAsync(terminalInteractableTerritoryId, start, path[^1], token, path)
            .ConfigureAwait(false);
        return length.HasValue ? (path[^1] - hover, length.Value) : null;
    }

    private bool IsWalkableCrystalApproach(Vector3 floor, float? approachHeight)
    {
        if (GetTerminalInteractionTarget() is not { ObjectKind: ObjectKind.Aetheryte } target ||
            ReadInteractionGeometry(target).Radius is not { } targetRadius ||
            ReadInteractionGeometry(Svc.Objects.LocalPlayer).Radius is not { } playerRadius)
            return false;

        var position = target.Position;
        var requested = terminalInteractableRange;
        return requested > 0
            ? WalkingPathValidation.IsInteractionApproachFloor(floor, position, requested, approachHeight ?? position.Y)
            : WalkingPathValidation.IsInteractionApproachFloor(floor, position, 0, approachHeight ?? position.Y,
                targetRadius + playerRadius);
    }

    private async Task<List<Vector3>> FindInteractionWalkAsync(Vector3 start, Vector3 target, CancellationToken token)
    {
        var level = await localNavigation.Pathfind(start, target, fly: false, token, toInteraction: true).ConfigureAwait(false);
        return level.Count > 0 ? level : await localNavigation.Pathfind(start, target, fly: false, token, toInteraction: true,
            interactionHeight: WalkingPathValidation.RaisedObjectHeight).ConfigureAwait(false);
    }

    private bool IsWalkableInteractionApproach(Vector3 floor, float? crystalHeight = null)
    {
        if (GetTerminalInteractionTarget() is not { ObjectKind: ObjectKind.EventNpc or ObjectKind.EventObj } target)
            return IsWalkableCrystalApproach(floor, crystalHeight);

        var delta = target.Position - floor;
        return WalkingPathValidation.IsMeasuredInteractionApproach(delta, terminalInteractableRange,
            terminalInteractableRange == 0 && IsInsideInteractionRange(target, delta, diving: false),
            target.ObjectKind == ObjectKind.EventObj);
    }
}
