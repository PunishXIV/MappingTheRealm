using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private void UpdateAethernet(MappingCommand command, ref CommandResult outcome)
    {
        var isWksAethernet = (command.Flags & 2) != 0;
        var isHousingAethernet = (command.Flags & 4) != 0;
        var isScriptedShard = (command.Flags & (8 | 16 | 32 | 64)) != 0;
        if (!isWksAethernet && !isHousingAethernet && !isScriptedShard)
        {
            outcome.Complete = AdvanceRegularAethernet(command, out outcome.FailureReason);
            outcome.Failed = outcome.FailureReason is not null;
            if (outcome.Failed && !commandIssued && IsReadyForMovement(requireNavmesh: false))
                outcome.UnavailableWarp = ((ulong)uint.MaxValue << 32) | command.PrimaryId;
            return;
        }

        if (commandPhase == 1 && aethernetErrorToast is not null)
        {
            commandPhase = 0;
            commandStarted = DateTime.UtcNow;
            aethernetApproach = null;
            shardApproachFinished = false;
        }

        if (commandPhase is 0 or ShardApproachPhase)
        {
            if (commandPhase == 0 && (command.Flags & 16) != 0 &&
                core.AdvanceScriptedShardUi(command.PrimaryId, command.SecondaryId) > 0)
            {
                commandPhase = 2;
                commandStarted = DateTime.UtcNow;
                return;
            }
            if (!TryOpenShardMenu(command, isScriptedShard, out outcome.FailureReason))
            {
                outcome.Failed = outcome.FailureReason is not null;
                if (outcome.Failed && isScriptedShard)
                    outcome.UnavailableWarp = ((ulong)uint.MaxValue << 32) | command.PrimaryId;
                return;
            }
            commandPhase = 1;
            commandStarted = DateTime.UtcNow;
        }
        else if (commandPhase == 1 && DateTime.UtcNow - commandStarted > TimeSpan.FromMilliseconds(500))
        {
            var result = isScriptedShard
                ? core.AdvanceScriptedShardUi(command.PrimaryId, command.SecondaryId)
                : core.AdvanceAethernetUi(command.SecondaryId);
            if (result > 0)
            {
                commandPhase = 2;
                commandStarted = DateTime.UtcNow;
            }
            else if (result < 0)
            {
                outcome.Failed = true;
                if (!isWksAethernet)
                    outcome.FailureReason = "The shard menu did not offer the planned unlocked destination.";
            }
            else if (isWksAethernet && observedWksAttunement &&
                     !Svc.Condition[ConditionFlag.OccupiedInEvent])
            {
                Svc.Log.Information(
                    "MappingTheRealm WKS shard {ShardId} attunement completed; interacting again",
                    command.PrimaryId);
                observedWksAttunement = false;
                commandPhase = 0;
                commandStarted = DateTime.UtcNow;
            }
            else
            {
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(30);
            }
        }
        else if (commandPhase == 2)
        {
            outcome.Complete = isScriptedShard
                ? Svc.ClientState.TerritoryType == command.TargetTerritoryId && IsReadyForMovement() &&
                  Svc.Objects.LocalPlayer is { } local && Vector3.DistanceSquared(local.Position, command.Position) <= 225f
                : TransitionCompleted(command);
            outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromMinutes(1);
        }
    }

    private bool TryOpenShardMenu(MappingCommand command, bool scripted, out string? failure)
    {
        var now = DateTime.UtcNow;
        failure = null;
        if (now - commandStarted > TimeSpan.FromSeconds(10))
        {
            if (commandPhase == ShardApproachPhase)
                localNavigation.StopMovement();
            failure = $"Could not reach an interaction position for shard {command.PrimaryId}.";
            return false;
        }

        if (!IsReadyForMovement() || !AddonHelper.IsScreenReady() || !IsGroundedForInteraction() ||
            Svc.Objects.LocalPlayer is not { } player ||
            FindLiveInteractionTarget([command.PrimaryId], player.Position) is not { IsTargetable: true } target)
            return false;

        if (commandPhase == ShardApproachPhase)
        {
            if (now - commandLastAttempt < MoveStartupGrace || localNavigation.IsPathRunning || localNavigation.IsSimplePathfindInProgress)
                return false;
            commandPhase = 0;
            shardApproachFinished = true;
            aethernetErrorToast = null;
            aethernetInteractionAt = default;
        }

        var delta = target.Position - player.Position;
        var inRange = CheckInteractionRange(target, delta, useGameRange: scripted).InRange;
        if (WalkingPathValidation.NeedsShardApproach(inRange, aethernetErrorToast is not null))
        {
            if (shardApproachFinished || aethernetInteractionAttempts >= 2)
            {
                failure = $"The shard {command.PrimaryId} is still out of interaction range after approaching.";
                return false;
            }

            var started = StartAethernetApproach(player.Position, target.Position,
                scripted ? WalkingPathValidation.ScriptedShardApproachRange : 6f, minimumMove: 0.5f);
            if (started == true)
            {
                commandPhase = ShardApproachPhase;
                commandStarted = now;
            }
            else if (started == false)
                failure = $"No closer walking approach was found for shard {command.PrimaryId}.";
            return false;
        }

        if (!SetRouteInteractionTarget(target))
            return false;
        aethernetInteractionAt = now;
        if (!InteractWithTarget())
        {
            aethernetInteractionAt = default;
            return false;
        }
        aethernetInteractionAttempts++;
        return true;
    }

    private unsafe bool AdvanceRegularAethernet(MappingCommand command, out string? failure)
    {
        var now = DateTime.UtcNow;
        failure = null;
        if (commandIssued)
        {
            var complete = TransitionCompleted(command);
            if (!complete && now - commandStarted > TimeSpan.FromMinutes(1))
                failure = $"Aethernet {command.PrimaryId} -> {command.SecondaryId} did not transition.";
            return complete;
        }

        if (aethernetInteractionAt != default && Svc.Targets.Target?.BaseId == command.PrimaryId &&
            Svc.Condition.Any(ConditionFlag.OccupiedInQuestEvent, ConditionFlag.OccupiedInEvent))
        {
            if ((command.Flags & 1) != 0 && commandPhase != 3 &&
                AddonHelper.TryGetAddonByName("SelectString", out AddonSelectString* menu) &&
                AddonHelper.IsAddonReady(&menu->AtkUnitBase))
            {
                var text = Svc.Data.GetExcelSheet<RawRow>(name: "transport/Aetheryte")
                    .GetRow(1).ReadStringColumn(1).ExtractText().NormalizeWhitespaces();
                if (!TrySelectMenuEntry(menu, text, StringComparison.OrdinalIgnoreCase))
                    failure = $"The Aethernet option was unavailable for crystal {command.PrimaryId}.";
                commandPhase = 3;
                return false;
            }

            var result = core.AdvanceAethernetUi(command.SecondaryId, command.PrimaryId);
            if (result != 0)
            {
                observedTransition = false;
                commandIssued = result > 0;
                commandStarted = now;
                if (!commandIssued)
                    failure = $"Could not select destination {command.SecondaryId} in the Aethernet menu for crystal {command.PrimaryId}.";
                return false;
            }
        }

        var target = FindLiveInteractionTarget([command.PrimaryId], Svc.Objects.LocalPlayer?.Position);
        if (now - commandStarted > TimeSpan.FromSeconds(10))
        {
            var detail = aethernetErrorToast is { } error ? $" Last game error: {error}."
                : target is not { IsTargetable: true } ? " The source crystal was missing or untargetable."
                : $" The source was at {target.Position}, player at {Svc.Objects.LocalPlayer?.Position}.";
            failure = $"The Aethernet menu did not open for crystal {command.PrimaryId}.{detail}";
            if (commandPhase == 2 && (localNavigation.IsPathRunning || localNavigation.IsSimplePathfindInProgress))
                localNavigation.StopMovement();
            return false;
        }

        if (commandPhase == 3 || !IsReadyForMovement() || !AddonHelper.IsScreenReady() || !IsGroundedForInteraction() ||
            Svc.Objects.LocalPlayer is not { } player || target is not { IsTargetable: true })
            return false;

        if (commandPhase == 2)
        {
            var running = localNavigation.IsPathRunning;
            moveObserved |= running;
            if (now - commandLastAttempt < MoveStartupGrace || running || localNavigation.IsSimplePathfindInProgress)
                return false;
            commandPhase = 1;
            if (Vector3.DistanceSquared(player.Position, moveDestination) > 1.5f * 1.5f)
            {
                failure = $"Aethernet crystal {command.PrimaryId} approach failed. {DescribeMoveEnd(command, player.Position, null)}";
                return false;
            }
            aethernetErrorToast = null;
            aethernetInteractionAt = default;
        }

        var inRange = CheckInteractionRange(target, target.Position - player.Position).InRange;
        if (commandPhase == 0 &&
            (!inRange || aethernetInteractionAttempts >= 2 ||
             (aethernetErrorToast is not null && now - aethernetInteractionAt >= MoveStartupGrace)))
        {
            var started = StartAethernetApproach(player.Position, target.Position, 6f);
            if (started is null)
                return false;
            commandPhase = 1;
            if (started.Value)
            {
                commandPhase = 2;
                commandStarted = now;
                Svc.Log.Information("MappingTheRealm correcting approach to Aethernet crystal {Source} from {Start} to {Position}; last game error: {Toast}",
                    command.PrimaryId, player.Position, moveDestination, aethernetErrorToast);
                return false;
            }
        }

        if (commandPhase == 1 && aethernetErrorToast is not null)
        {
            failure = $"No accepted interaction approach was found for Aethernet crystal {command.PrimaryId}.";
            return false;
        }

        if (inRange && now - aethernetInteractionAt >= TimeSpan.FromSeconds(1) && SetRouteInteractionTarget(target))
        {
            aethernetInteractionAt = now;
            aethernetInteractionAttempts++;
            InteractWithTarget();
        }
        return false;
    }

    private bool? StartAethernetApproach(Vector3 origin, Vector3 position, float radius, float minimumMove = 1.5f)
    {
        if (aethernetApproach is null)
        {
            var floor = localNavigation.FindNearbyGround(position, 4f, 4f);
            var points = GetInteractionApproachFloors(position, radius, floor ?? position, floor?.Y ?? position.Y, null)
                .Where(point => Vector3.DistanceSquared(point, origin) > minimumMove * minimumMove &&
                                Vector3.DistanceSquared(point, position) < Vector3.DistanceSquared(origin, position))
                .OrderBy(point => Vector3.DistanceSquared(point, position)).Take(6).ToArray();
            aethernetApproach = FindAethernetApproachAsync(origin, points);
        }
        if (!aethernetApproach.IsCompleted)
            return null;
        return aethernetApproach.GetAwaiter().GetResult() is { } approach &&
               Vector3.DistanceSquared(origin, approach.Start) <= 1f &&
               TrySubmitMove(approach.Destination, 0, rangeCorrection: true, path: approach.Path);
    }

    private async Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?> FindAethernetApproachAsync(
        Vector3 start, Vector3[] candidates)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(queryLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            foreach (var point in candidates)
            {
                var path = await localNavigation.Pathfind(start, point, fly: false, timeout.Token, walkOnly: !PlanningOptions.UseJumps,
                    jumpsRequested: PlanningOptions.JumpsRequested).ConfigureAwait(false);
                if (WalkingPathValidation.ReachesDestination(path, start, point, snapTolerance: 0.5f))
                    return (start, point, path);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            Svc.Log.Debug(error, "MappingTheRealm could not verify an Aethernet crystal approach.");
        }
        return null;
    }
}
