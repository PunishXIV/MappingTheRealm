using System;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel;
using NodeType = MappingTheRealm.WorldTravel.Enums.NodeType;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;
using NativeObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private bool TryCorrectInteractionRange(MappingCommand command, uint baseId, Vector3 playerPosition)
        => FindLiveInteractionTargetForMove(command, baseId) is { } target &&
           TryCorrectInteractionRange(target, playerPosition, GetCustomInteractionRange(command));

    private bool TryCorrectInteractionRange(IGameObject target, Vector3 playerPosition, float range)
    {
        var targetPosition = target.Position;
        var delta = targetPosition - playerPosition;
        var distance = delta.Length();
        if (distance <= 0.25f || distance > MathF.Max(12f + target.HitboxRadius, range + 2f))
            return false;

        var movementMode = Svc.Condition[ConditionFlag.InFlight] ? 2u : 0u;
        var combinedRadius = movementMode == 0 && range <= 0 && (NativeObjectKind)target.ObjectKind == NativeObjectKind.Aetheryte
            ? ReadInteractionGeometry(Svc.Objects.LocalPlayer).Radius + ReadInteractionGeometry(target).Radius
            : null;
        var probe = playerPosition + delta * (WalkingPathValidation.InteractionCorrectionDistance(distance, combinedRadius) / distance);
        if (localNavigation.FindNearbyGround(probe) is not { } ground ||
            Vector3.DistanceSquared(playerPosition, ground) <= 0.35f * 0.35f ||
            Vector3.DistanceSquared(targetPosition, ground) >= distance * distance)
            return false;

        if (!TrySubmitMove(ground, movementMode, rangeCorrection: true))
            return false;

        Svc.Log.Information("MappingTheRealm correcting interaction approach to live object {BaseId} at {Position}",
            target.BaseId, targetPosition);
        return true;
    }

    private IGameObject? FindLiveInteractionTargetForMove(MappingCommand command, uint baseId)
    {
        if (!TerritoryAccess.AreEquivalent(Svc.ClientState.TerritoryType, command.TargetTerritoryId))
            return null;
        if (IsTerminalInteractable(command.TargetTerritoryId, command.Position))
            return GetTerminalInteractionTarget();

        var ids = GetInteractionTargetIds(command, baseId);
        var target = FindLiveInteractionTarget(ids, command.Position);
        return target is { IsTargetable: true } &&
               Vector3.Distance(target.Position, command.Position) <= 12f + target.HitboxRadius ? target : null;
    }

    private string DescribeMoveEnd(MappingCommand command, Vector3? playerPosition, uint? interactionBaseId)
    {
        var outcome = localNavigation.StoppedByInput
            ? "movement input stopped the path (\"Cancel on manual movement\" is on)"
            : moveObserved
            ? "local navigation stopped following the path"
            : "local navigation became idle before path following was observed";
        var destination = moveDestination;
        var targetLabel = moveCorrectedRange ? "range correction target" : moveUsedFallback ? "fallback move target" : "move target";
        var details = playerPosition is { } player
            ? $"{outcome} at {player}, {Vector3.Distance(player, destination):F2} yalms from the {targetLabel} {destination}."
            : $"{outcome} for the {targetLabel} {destination}. The local player position was unavailable.";
        if (interactionBaseId is not { } baseId)
            return details;

        var customRange = GetCustomInteractionRange(command);
        var ids = GetInteractionTargetIds(command, baseId);
        var target = FindLiveInteractionTargetForMove(command, baseId) ?? FindLiveInteractionTarget(ids, playerPosition);
        if (target is null)
            return $"{details} No matching live object was loaded for base ID(s) {string.Join(", ", ids.Take(16))}{(ids.Length > 16 ? ", ..." : string.Empty)}.";

        var targetDetails = $"Live target {target.BaseId} (object ID {target.GameObjectId}) at {target.Position}";
        if (playerPosition is { } local)
            targetDetails += $" ({Vector3.Distance(local, target.Position):F2} yalms away)";
        if (!target.IsTargetable)
        {
            LogUntargetableMoveTarget(target);
            return $"{details} {targetDetails} was untargetable.";
        }
        if (IsTerminalInteractable(command.TargetTerritoryId, command.Position))
            return $"{details} {targetDetails} did not satisfy the terminal interaction requirements.";
        return customRange > 0
            ? $"{details} {targetDetails} did not meet the requested range of {customRange:F2} yalms."
            : $"{details} {targetDetails} did not pass the game's interaction range check.";
    }

    private static unsafe void LogUntargetableMoveTarget(IGameObject target)
    {
        if (target.Address == 0)
            return;

        var obj = (NativeGameObject*)target.Address;
        Svc.Log.Information(
            "MappingTheRealm untargetable move target: base ID {BaseId}, object ID {ObjectId}, kind {Kind}, " +
            "event ID 0x{EventId:X8}, targetable flags {TargetableFlags} (0x{RawTargetableFlags:X2}), " +
            "current/next target status 0x{CurrentTargetStatus:X2}/0x{NextTargetStatus:X2}, " +
            "render flags {RenderFlags} (0x{RawRenderFlags:X}), visibility 0x{Visibility:X2}, " +
            "has draw object {HasDrawObject}, player conditions [{Conditions}]",
            target.BaseId, target.GameObjectId, target.ObjectKind, obj->EventId.Id,
            obj->TargetableStatus, (byte)obj->TargetableStatus, obj->CurrentTargetStatus, obj->NextTargetStatus,
            obj->RenderFlags, (ulong)obj->RenderFlags, obj->Visibility, obj->DrawObject != null,
            string.Join(", ", Svc.Condition.AsReadOnlySet()));
    }

    private float GetCustomInteractionRange(MappingCommand command) =>
        CurrentRouteStepIndex == CurrentRouteSteps.Length - 1 &&
        IsTerminalInteractable(command.TargetTerritoryId, command.Position) ? terminalInteractableRange : 0;

    private uint[] GetInteractionTargetIds(MappingCommand command, uint baseId) =>
        IsTerminalInteractable(command.TargetTerritoryId, command.Position) &&
        terminalInteractableBaseIds is { Length: > 1 } alternatives ? alternatives : [baseId];

    private static IGameObject? FindLiveInteractionTarget(uint[] ids, Vector3? referencePosition) =>
        Svc.Objects.Where(obj => ids.Contains(obj.BaseId))
            .MinBy(obj => (obj.IsTargetable ? 0 : 1,
                referencePosition is { } position ? Vector3.DistanceSquared(position, obj.Position) : 0f));

    private bool TryGetInteractionRangeBaseId(MappingCommand command, out uint baseId)
    {
        if (command.PrimaryId != 0 &&
            (command.Flags & DestinationTypeMask) is (uint)NodeType.Aetheryte or
                (uint)NodeType.Aethernet or
                (uint)NodeType.WksAethernet or
                (uint)NodeType.OccultAethernet or
                (uint)NodeType.FirmamentAethernet or
                (uint)NodeType.BozjaAethernet or
                (uint)NodeType.EurekaAethernet or
                (uint)NodeType.Warp or
                (uint)NodeType.Portal or
                (uint)NodeType.ChocoboPorter or
                (uint)NodeType.MoonTravel or
                (uint)NodeType.EventPathMove)
        {
            baseId = command.PrimaryId;
            return true;
        }

        if (IsTerminalInteractable(command.TargetTerritoryId, command.Position))
        {
            baseId = terminalInteractableBaseId;
            return true;
        }

        baseId = 0;
        return false;
    }

    private bool IsTerminalInteractable(uint territoryId, Vector3 position) =>
        terminalInteractableBaseId != 0 &&
        TerritoryAccess.AreEquivalent(territoryId, terminalInteractableTerritoryId) &&
        (Vector3.DistanceSquared(position, terminalInteractablePosition) < 0.01f || localInteractionApproach == position);

    private static bool IsScriptedShardApproach(MappingCommand command) =>
        (command.Flags & DestinationTypeMask) is (uint)NodeType.OccultAethernet or (uint)NodeType.FirmamentAethernet;

    private bool IsInInteractionRange(MappingCommand command, uint baseId, string? decision, bool moveFinished = false)
    {
        if (IsTerminalInteractable(command.TargetTerritoryId, command.Position))
            return Svc.Objects.LocalPlayer is { } player && IsTerminalInteractionReady(player.Position, decision);
        return IsGroundedForInteraction() && Svc.Objects.LocalPlayer is { } local &&
               FindLiveInteractionTargetForMove(command, baseId) is { } target &&
               (moveFinished || !IsScriptedShardApproach(command) ||
                WalkingPathValidation.CanSkipShardApproach(target.Position - local.Position)) &&
               CheckInteractionRange(target, target.Position - local.Position,
                   useGameRange: IsScriptedShardApproach(command)).InRange;
    }

    private IGameObject? FindRouteTargetInRange(uint baseId, Vector3? source = null) =>
        IsGroundedForInteraction() && Svc.Objects.LocalPlayer is { } player &&
        FindLiveInteractionTarget([baseId], source ?? player.Position) is { IsTargetable: true } target &&
        CheckInteractionRange(target, target.Position - player.Position).InRange ? target : null;

    internal bool TryInteractWithRouteTarget(uint baseId, Vector3? source = null) =>
        FindRouteTargetInRange(baseId, source) is { } target && SetRouteInteractionTarget(target) && InteractWithTarget();

    private static bool SetRouteInteractionTarget(IGameObject target)
    {
        Svc.Targets.Target = target;
        return Svc.Targets.Target?.GameObjectId == target.GameObjectId;
    }

    private bool IsGroundedForInteraction() => !Svc.Condition[ConditionFlag.InFlight] && IsLocalPlayerGrounded();

    private IGameObject? GetTerminalInteractionTarget()
    {
        if (!TerritoryAccess.AreEquivalent(Svc.ClientState.TerritoryType, terminalInteractableTerritoryId) ||
            terminalInteractableBaseIds is not { } ids)
            return null;
        if (terminalInteractionObjectId != 0 && Svc.Objects.SearchById(terminalInteractionObjectId) is { IsTargetable: true } target)
            return target;

        var live = FindLiveInteractionTarget(ids, terminalInteractablePosition);
        if (live is not { IsTargetable: true })
            return null;
        if (Vector3.Distance(live.Position, terminalInteractablePosition) > TerminalTargetSearchRadius + live.HitboxRadius)
        {
            if (!terminalFollowsUniqueLiveNpc ||
                live.ObjectKind != Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc ||
                Svc.Objects.Any(obj => obj.BaseId == live.BaseId && obj.GameObjectId != live.GameObjectId))
                return null;
            Svc.Log.Information("MappingTheRealm found the only live NPC {BaseId} at {Position}, away from indexed placement {IndexedPosition}",
                live.BaseId, live.Position, terminalInteractablePosition);
        }

        terminalInteractionObjectId = live.GameObjectId;
        return live;
    }

    private bool IsTerminalInteractionReady(Vector3 playerPosition, string? decision, bool logRejected = false,
        bool allowDiving = false, bool allowFlying = false, bool normalRange = false)
    {
        if (GetTerminalInteractionTarget() is not { } target)
        {
            if (decision is not null && logRejected)
                Svc.Log.Information(
                    "MappingTheRealm interaction range ({Decision}): {Territory:l}, requested base ID {BaseId}, indexed goal {Goal}, player {Player}. No matching targetable live object.",
                    decision, TerritoryLabels.ForLog(Svc.ClientState.TerritoryType), terminalInteractableBaseId, terminalInteractablePosition, playerPosition);
            return false;
        }

        var targetPosition = target.Position;
        var delta = targetPosition - playerPosition;
        var customRange = normalRange ? 0 : terminalInteractableRange;
        var diving = Svc.Condition[ConditionFlag.Diving];
        var (inRange, nativeResult) = CheckInteractionRange(target, delta, customRange, diving);
        var flying = Svc.Condition[ConditionFlag.InFlight];
        var grounded = IsGroundedForInteraction();
        var ready = inRange && (grounded || allowDiving && diving || allowFlying && flying);
        if (decision is not null && (ready || logRejected))
        {
            var (playerRadius, _) = ReadInteractionGeometry(Svc.Objects.LocalPlayer);
            var (objectRadius, gimmickId) = ReadInteractionGeometry(target);
            var horizontal = MathF.Sqrt(delta.X * delta.X + delta.Z * delta.Z);
            Svc.Log.Information(
                "MappingTheRealm interaction range ({Decision}): {Territory:l}, requested base ID {BaseId}, indexed goal {Goal}, " +
                "live base ID {LiveBaseId}, object ID {ObjectId}, kind {ObjectKind}, GimmickId {GimmickId}. " +
                "Player {Player}, object {Object}, XZ {Horizontal:F2}, delta Y {DeltaY:F2}, " +
                "radii player {PlayerRadius:F2} and object {ObjectRadius:F2}. " +
                "Rule {Rule}, requested range {Range:F2}, native result {NativeResult}, in range {InRange}, " +
                "flying {Flying}, grounded {Grounded}, ready {Ready}.",
                decision, TerritoryLabels.ForLog(Svc.ClientState.TerritoryType), terminalInteractableBaseId, terminalInteractablePosition,
                target.BaseId, target.GameObjectId, target.ObjectKind, gimmickId, playerPosition, targetPosition,
                horizontal, delta.Y, playerRadius, objectRadius, customRange > 0 ? "custom 3D distance" :
                    "normal client interaction with approach margin",
                customRange, nativeResult, inRange, flying, grounded, ready);
        }
        return ready;
    }

    private (bool InRange, int? NativeResult) CheckInteractionRange(IGameObject target, Vector3 delta,
        float requestedRange = 0, bool diving = false, bool useGameRange = false)
    {
        int? nativeResult = requestedRange > 0 ? null : core.GetObjectInteractRangeResult(target.GameObjectId);
        var insideNormalRange = nativeResult is > 0 && (useGameRange || IsInsideInteractionRange(target, delta, diving));
        return (WalkingPathValidation.MeetsInteractionRange(delta, requestedRange, nativeResult, insideNormalRange), nativeResult);
    }

    private static bool IsInsideInteractionRange(IGameObject target, Vector3 delta, bool diving)
    {
        var (playerRadius, _) = ReadInteractionGeometry(Svc.Objects.LocalPlayer);
        var (objectRadius, gimmickId) = ReadInteractionGeometry(target);
        if (playerRadius is not { } player || objectRadius is not { } obj || gimmickId is not { } gimmick)
            return false;

        var kind = (NativeObjectKind)target.ObjectKind;
        var extraRange = kind == NativeObjectKind.EventObj
            ? Svc.Data.GetExcelSheet<EObj>().GetRowOrDefault(target.BaseId)?.Unknown11 ?? (sbyte)0
            : (sbyte)0;
        return WalkingPathValidation.IsInsideInteractionRange(delta, kind, player + obj, gimmick != 0, extraRange, diving);
    }

    private static unsafe (float? Radius, uint? GimmickId) ReadInteractionGeometry(IGameObject? obj)
    {
        if (obj is null || obj.Address == 0)
            return (null, null);
        var pointer = (NativeGameObject*)obj.Address;
        return (pointer->GetRadius(), pointer->GimmickId);
    }
}
