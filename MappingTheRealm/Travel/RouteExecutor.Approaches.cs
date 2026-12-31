using System;
using MappingTheRealm.WorldTravel.GameInterop;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private bool RideAround(uint movementMode) =>
        movementMode == 1 && (uint)CurrentRouteStepIndex < (uint)CurrentRouteSteps.Length &&
        CurrentRouteSteps[CurrentRouteStepIndex].RideAround;

    private bool TrySubmitMove(Vector3 destination, uint movementMode, bool fallback = false, bool rangeCorrection = false,
        List<Vector3>? path = null, bool retryPath = true)
    {
        commandLastAttempt = DateTime.UtcNow;
        if (!(path is null
            ? localNavigation.PathfindAndMoveTo(destination, movementMode == 2, RideAround(movementMode))
            : localNavigation.MoveTo(path, movementMode == 2, retryPath)))
            return false;

        moveObserved = false;
        moveUsedFallback = fallback;
        moveCorrectedRange = rangeCorrection;
        moveDestination = destination;
        moveProgressPosition = Svc.Objects.LocalPlayer?.Position ?? destination;
        moveProgressAt = commandLastAttempt;
        interactionLandingHandoff = default;
        interactionDescentAttemptAt = default;
        Svc.Log.Information("MappingTheRealm submitted {MovementMode} move from {Start} to {Position}, fallback={Fallback}, range correction={RangeCorrection}",
            movementMode, Svc.Objects.LocalPlayer?.Position, destination, fallback, rangeCorrection);
        if (ActiveReport is { } report)
        {
            var movement = Svc.Condition[ConditionFlag.Mounted] && movementMode != 2
                ? GroundMovementMode.GroundMount : (GroundMovementMode)movementMode;
            var mode = movementMode == 2 && (Svc.Condition[ConditionFlag.Diving] || diveExitApproach)
                ? "Diving" : TravelReport.MovementLabel(movement);
            report.Record(mode, $"From {Svc.Objects.LocalPlayer?.Position} to {destination}" +
                (fallback ? ". Using an alternate endpoint." : "") +
                (rangeCorrection ? ". Adjusting interaction range." : ""));
        }
        return true;
    }

    private async Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?> FindFlightMoveAsync(
        Vector3 start, Vector3 destination, Vector3? fallback, uint exitRangeId, bool exitOnly)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(routeFlightToken, queryLifetime.Token);
        var planned = CurrentRouteStepIndex == 0 ? initialFlight : null;
        initialFlight = null;
        try
        {
            var (territory, volumes) = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                var current = Svc.ClientState.TerritoryType;
                return (current, MountAccess.ReadActiveRestrictionVolumes(current));
            }).WaitAsync(linked.Token).ConfigureAwait(false);
            if (exitRangeId != 0)
            {
                var exitPath = await localNavigation.Pathfind(start, destination, fly: true, linked.Token, exitRangeId).ConfigureAwait(false);
                if (exitPath.Count != 0 && MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Flight, start, exitPath) is null)
                    return (start, exitPath[^1], exitPath);
                if (exitOnly) return null;
            }
            if (planned is { } cached &&
                cached.Leg == new FlightLeg(territory, start, destination) && localNavigation.IsCurrent(cached.Path) &&
                ReferenceEquals(cached.Areas, localNavigation.AvoidanceAreas) &&
                ReferenceEquals(cached.Ground, localNavigation.Ground?.Current) &&
                MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Flight, start, cached.Path) is null)
            {
                Svc.Log.Debug("MappingTheRealm reused the verified first flight to {Destination}", destination);
                return (start, destination, cached.Path);
            }
            var path = await localNavigation.Pathfind(start, destination, fly: true, linked.Token).ConfigureAwait(false);
            if (WalkingPathValidation.FlightReachesDestination(path, destination) &&
                MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Flight, start, path) is null)
                return (start, destination, path);
            if (fallback is { } alternate && alternate != destination)
            {
                path = await localNavigation.Pathfind(start, alternate, fly: true, linked.Token).ConfigureAwait(false);
                if (WalkingPathValidation.FlightReachesDestination(path, alternate) &&
                    MovementRestrictionVolume.FindFirst(volumes, MovementRestriction.Flight, start, path) is null)
                    return (start, alternate, path);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            Svc.Log.Debug(exception, "MappingTheRealm could not verify flight to {Position}", destination);
        }
        return null;
    }

    private (Vector3 Start, Vector3 Destination, MeasuredPath Path)? plannedWalk;

    private bool TrySubmitPlannedApproach(Vector3 destination, uint movementMode)
    {
        if (triedPlannedApproach) return false;
        var walked = movementMode != 2 && plannedWalk is { } walk && destination == walk.Destination &&
            Svc.Objects.LocalPlayer?.Position == walk.Start && TrySubmitMove(destination, movementMode, path: walk.Path);
        if (!walked && !TrySubmitMove(destination, movementMode)) return false;

        triedPlannedApproach = true;
        return true;
    }

    private Vector3? FindShardFloor(Vector3 position) =>
        localNavigation.FindLandableFloor(position, 1.5f) is { } floor &&
        Vector3.DistanceSquared(position, floor) <= 16f ? floor : null;

    private bool TrySubmitLiveApproach(MappingCommand command, uint baseId, uint movementMode)
    {
        if (movementMode == 2 && IsTerminalInteractable(command.TargetTerritoryId, command.Position))
            return GetTerminalInteractionTarget() is { } liveTarget && TrySubmitNearbyApproach(liveTarget, movementMode);

        if (triedLiveApproach || FindLiveInteractionTargetForMove(command, baseId) is not { } target)
            return false;

        var position = target.Position;
        var destination = movementMode != 2 && Svc.Objects.LocalPlayer is { } player
            ? FindNpcWalkPoint(target, player.Position, GetCustomInteractionRange(command)) : null;
        destination ??= localNavigation.FindNearbyGround(position, 5f, 3f);
        if (destination is not { } ground ||
            (triedPlannedApproach && Vector3.DistanceSquared(ground, command.Position) <= 0.25f * 0.25f) ||
            !TrySubmitMove(ground, movementMode))
            return false;

        triedLiveApproach = true;
        triedPlannedApproach |= Vector3.DistanceSquared(ground, command.Position) <= 0.25f * 0.25f;
        Svc.Log.Information("MappingTheRealm approaching live object {BaseId} (object ID {ObjectId}) at {Position}, planned waypoint {Waypoint}",
            target.BaseId, target.GameObjectId, position, command.Position);
        return true;
    }

    private Vector3? FindNpcWalkPoint(IGameObject target, Vector3 start, float range)
    {
        if (target.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc ||
            localNavigation.FindWalkableInteractionPoint(start, target.Position) is not { } point)
            return null;
        var delta = target.Position - point;
        return WalkingPathValidation.IsMeasuredInteractionApproach(delta, range, IsInsideInteractionRange(target, delta, false))
            ? point : null;
    }

    private bool TrySubmitNearbyApproach(IGameObject target, uint movementMode, Vector3? playerPosition = null)
    {
        ReadOnlySpan<Vector2> offsets =
        [new(0, 0), new(1.5f, 0), new(-1.5f, 0), new(0, 1.5f), new(0, -1.5f),
         new(2, 2), new(2, -2), new(-2, 2), new(-2, -2)];
        var position = target.Position;
        var approachRange = terminalInteractableRange > 0 ? terminalInteractableRange : 3f + target.HitboxRadius;
        foreach (var offset in offsets)
        {
            var probe = position + new Vector3(offset.X, 2f, offset.Y);
            if (localNavigation.FindLandableFloor(probe, 0.25f) is not { } floor ||
                MathF.Abs(floor.Y - position.Y) > 2f ||
                Vector3.DistanceSquared(floor, position) > approachRange * approachRange ||
                (playerPosition is { } player && Vector3.DistanceSquared(player, floor) < 0.5f * 0.5f) ||
                attemptedApproachPoints.Any(previous => Vector3.DistanceSquared(previous, floor) < 0.5f * 0.5f))
                continue;

            var destination = movementMode == 2 ? floor with { Y = floor.Y + WalkingPathValidation.InteractionHoverHeight } : floor;
            if (!TrySubmitMove(destination, movementMode))
                return false;

            attemptedApproachPoints.Add(floor);
            Svc.Log.Information("MappingTheRealm approaching landable ground {Floor} near live object {BaseId} at {Position}",
                floor, target.BaseId, position);
            return true;
        }

        return false;
    }

    private IEnumerable<Vector3> GetInteractionApproachFloors(Vector3 position, float radius, Vector3 preferred,
        float groundHeight, float? aetheryteCombinedRadius, float? eventObjectRange = null)
    {
        var seen = new HashSet<Vector3>();
        if (TryAddFloor(preferred, out var preferredFloor))
            yield return preferredFloor;
        var sampleRadius = MathF.Min(radius, 7f);
        for (var distance = MathF.Min(1.5f, sampleRadius); distance > 0f && distance <= sampleRadius; distance += 1.5f)
        {
            for (var index = 0; index < 8; index++)
            {
                var angle = index * MathF.Tau / 8f;
                var probe = position + new Vector3(MathF.Cos(angle) * distance, 0f, MathF.Sin(angle) * distance);
                if (TryAddFloor(probe, out var floor))
                    yield return floor;
            }
        }
        if (aetheryteCombinedRadius is { } combinedRadius)
        {
            var distance = WalkingPathValidation.AetheryteProbeRadius(combinedRadius);
            for (var index = 0; index < 8; index++)
            {
                var angle = index * MathF.Tau / 8f;
                var probe = position + new Vector3(MathF.Cos(angle) * distance, 0f, MathF.Sin(angle) * distance);
                if (TryAddFloor(probe, out var floor))
                    yield return floor;
            }
        }

        bool TryAddFloor(Vector3 probe, out Vector3 floor)
        {
            var result = localNavigation.FindLandableFloor(probe with { Y = groundHeight + 2f }, 0.5f);
            floor = result.GetValueOrDefault();
            return result.HasValue &&
                   (eventObjectRange is { } range
                       ? WalkingPathValidation.CanApproachEventObject(position - floor, range)
                       : WalkingPathValidation.IsInteractionApproachFloor(floor, position, radius, groundHeight, aetheryteCombinedRadius)) &&
                   seen.Add(floor);
        }
    }

    private (Vector3 Floor, bool CanDescend)? GetInteractionLandingFloor(MappingCommand command, uint baseId)
    {
        return FindLiveInteractionTargetForMove(command, baseId) is { } target
            ? GetInteractionLandingFloor(target, GetCustomInteractionRange(command),
                IsTerminalInteractable(command.TargetTerritoryId, command.Position) ? localInteractionApproach?.Y : null)
            : null;
    }

    private bool TryRecheckInteractionLandingFloor(MappingCommand command, uint baseId, Vector3 position)
    {
        if (!WalkingPathValidation.CanRecheckInteractionLandingFloor(position, interactionLandingOrigin) ||
            GetInteractionLandingFloor(command, baseId) is not { CanDescend: true } landing ||
            MathF.Abs(landing.Floor.Y - interactionLandingOrigin.Y) > 0.5f)
            return false;

        interactionLandingFloor = landing.Floor;
        return true;
    }

    private (Vector3 Floor, bool CanDescend)? GetInteractionLandingFloor(IGameObject target, float range, float? approachHeight)
    {
        if (!Svc.Condition[ConditionFlag.InFlight] || !Svc.Condition[ConditionFlag.Mounted] ||
            !IsReadyForMovement() || Svc.Objects.LocalPlayer is not { } player)
            return null;

        var probe = player.Position with { Y = player.Position.Y + 0.25f };
        if ((FindFloorUnder(probe) ?? localNavigation.FindNearbyGround(player.Position, 0.25f, 2f)) is not { } floor)
            return null;

        if (range <= 0)
            range = GetDefaultLandingRange(target, player.HitboxRadius);
        var npc = target.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc;
        if (npc)
        {
            floor = WalkingPathValidation.NpcLandingFloor(floor, target.Position,
                () => localNavigation.FindNearbyGround(player.Position, 0.25f, 2f), () => FindInteractionCollisionFloor(probe));
            if (!WalkingPathValidation.IsNpcLandingFloor(floor - target.Position))
                return null;
            if (npcLandingPath is { IsCompletedSuccessfully: true } && npcLandingPath.Result is { } planned &&
                planned.Destination == moveDestination && Vector3.DistanceSquared(floor,
                    planned.Destination - Vector3.UnitY * WalkingPathValidation.NpcLandingHoverHeight) <= 0.75f * 0.75f)
                range = MathF.Max(range, Vector3.Distance(floor, target.Position) + 0.25f);
        }
        var groundHeight = target.ObjectKind is Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Aetheryte
            or Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventObj ? approachHeight : null;
        if (player.Position.Y - floor.Y <= WalkingPathValidation.InteractionDescentHeight &&
            WalkingPathValidation.IsAboveInteractionFloor(player.Position, floor, target.Position, range, groundHeight) &&
            FindInteractionCollisionFloor(probe) is { } collisionFloor &&
            WalkingPathValidation.IsMatchingLandingSurface(floor, collisionFloor) &&
            (!npc || WalkingPathValidation.IsNpcLandingFloor(collisionFloor - target.Position)) &&
            WalkingPathValidation.IsInteractionLandingPoint(player.Position, collisionFloor, target.Position, range, groundHeight))
            floor = collisionFloor;

        if (WalkingPathValidation.IsInteractionLandingPoint(player.Position, floor, target.Position, range, groundHeight))
            return (floor, true);
        return WalkingPathValidation.IsAboveInteractionFloor(player.Position, floor, target.Position, range, groundHeight)
            ? (floor, false) : null;
    }

    private static float GetDefaultLandingRange(IGameObject target, float playerRadius) =>
        (target.ObjectKind switch
        {
            Dalamud.Game.ClientState.Objects.Enums.ObjectKind.Aetheryte => 8.5f,
            Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc => 6f,
            _ => 3f,
        }) + target.HitboxRadius + playerRadius;

    private static unsafe Vector3? FindInteractionCollisionFloor(Vector3 probe)
    {
        var framework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework.Instance();
        if (framework == null || framework->BGCollisionModule == null)
            return null;

        var hit = default(RaycastHit);
        var down = -Vector3.UnitY;
        var filter = new RaycastMaterialFilter { Mask = 0x2800, Value = 0x2000 };
        return framework->BGCollisionModule->RaycastMaterialFilter(&hit, &probe, &down, 3f, 1, (int*)&filter) &&
               Navigation.Debug.DestinationSurface.FromHit(hit.Point, hit.Normal, hit.V1, hit.V2, hit.V3, down).Normal.Y >= 0.7f ? hit.Point : null;
    }

    private Vector3? FindFloorUnder(Vector3 probe)
    {
        if (localNavigation.FindLandableFloor(probe, 0.25f) is not { } floor)
            return null;

        var offset = new Vector2(floor.X - probe.X, floor.Z - probe.Z);
        return offset.LengthSquared() <= 0.25f * 0.25f ? floor : null;
    }
}
