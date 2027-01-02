using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.Runtime;
using NodeType = MappingTheRealm.WorldTravel.Enums.NodeType;
using TravelMode = MappingTheRealm.WorldTravel.Enums.TravelMode;
using NativeGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private static unsafe string? InstanceContentEntryError(uint territoryId)
    {
        if (Svc.Objects.LocalPlayer is not { } player || !player.ClassJob.IsValid)
            return null;

        var duty = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territoryId)?.ContentFinderCondition.ValueNullable;
        var ui = UIState.Instance();
        return MappingCommand.InstanceContentEntryError(duty?.Name.ToString() ?? "(unknown duty)", player.Level, player.ClassJob.Value.Role,
            ui == null ? 0 : ui->CurrentItemLevel, duty?.ClassJobLevelRequired ?? 100, duty?.ItemLevelRequired ?? 0);
    }

    private void UpdateWarp(MappingCommand command, bool betweenAreas, ref CommandResult outcome)
    {
        if (command.PrimaryId == MappingNavigator.IslandSanctuaryWarpId &&
            Svc.Objects.LocalPlayer is { } islandVisitor &&
            islandVisitor.CurrentWorld.RowId != islandVisitor.HomeWorld.RowId)
        {
            outcome.Failed = true;
            outcome.FailureReason = "Travel to your Island Sanctuary requires being on your home world.";
            return;
        }
        var warpNow = DateTime.UtcNow;
        if (commandPhase == WarpRangeCorrectionPhase)
        {
            if (Svc.ClientState.TerritoryType != command.FromTerritoryId || betweenAreas)
            {
                commandPhase = 1;
                return;
            }
            if (warpNow - commandLastAttempt < MoveStartupGrace || localNavigation.IsPathRunning ||
                localNavigation.IsSimplePathfindInProgress)
            {
                if (warpNow - commandLastAttempt >= TimeSpan.FromSeconds(10))
                {
                    localNavigation.StopMovement();
                    outcome.Failed = true;
                    outcome.FailureReason = $"The range correction for warp {command.PrimaryId} did not finish.";
                }
                return;
            }
            commandPhase = 0;
            commandStarted = warpNow;
        }
        var instanceContentEntry = core.IsInstanceContentWarp(command.PrimaryId, out var entranceEventId);
        if (instanceContentEntry && !commandIssued)
        {
            if (InstanceContentEntryError(command.TargetTerritoryId) is { } error)
            {
                outcome.Failed = true;
                outcome.FailureReason = error;
                return;
            }

            commandIssued = IsEntranceOpen(entranceEventId);
            if (commandIssued)
            {
                commandPhase = 1;
                commandStarted = DateTime.UtcNow;
            }
            else
            {
                var now = DateTime.UtcNow;
                if (now - commandStarted >= TimeSpan.FromSeconds(10))
                {
                    outcome.Failed = true;
                    outcome.FailureReason = "The duty entrance menu did not open.";
                }
                else if (now - commandLastAttempt >= TimeSpan.FromSeconds(2) &&
                         IsReadyForMovement(requireNavmesh: false) && !TravelPlayer.IsMoving)
                {
                    commandLastAttempt = now;
                    OpenEntranceInteraction(command.SecondaryId);
                }
                return;
            }
        }
        if (commandPhase == 0)
        {
            warpInteractionAt = warpNow;
            if (!TryInteractWithRouteTarget(command.SecondaryId, command.FallbackPosition))
            {
                warpInteractionAt = default;
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(10);
                if (outcome.Failed && CurrentRouteStepIndex < CurrentRouteSteps.Length && Svc.Objects.LocalPlayer is { } player)
                    outcome.UnavailableWarp = GetUnavailableWarp(CurrentRouteSteps[CurrentRouteStepIndex], command.SecondaryId, player.Position);
                return;
            }
            commandPhase = 1;
        }
        else
        {
            if (warpRangeRejected && !betweenAreas && Svc.ClientState.TerritoryType == command.FromTerritoryId)
            {
                warpRangeRejected = false;
                warpInteractionAt = default;
                if (!retriedWarpRange && IsReadyForMovement() && IsGroundedForInteraction() &&
                    Svc.Objects.LocalPlayer is { } player &&
                    FindLiveInteractionTarget([command.SecondaryId], command.FallbackPosition ?? player.Position) is { IsTargetable: true } target &&
                    TryCorrectInteractionRange(target, player.Position, 0))
                {
                    retriedWarpRange = true;
                    commandPhase = WarpRangeCorrectionPhase;
                }
                else
                {
                    outcome.Failed = true;
                    outcome.FailureReason = $"The game rejected warp {command.PrimaryId} because the player was too far away.";
                    if (CurrentRouteStepIndex < CurrentRouteSteps.Length && Svc.Objects.LocalPlayer is { } local)
                        outcome.UnavailableWarp = GetUnavailableWarp(CurrentRouteSteps[CurrentRouteStepIndex], command.SecondaryId, local.Position);
                }
                return;
            }
            var instanceDialogHandled = instanceContentEntry && AddonHelper.ConfirmDuty();
            var result = commandPhase == 2 ? -5 : instanceDialogHandled ? 1 : AdvanceRouteWarpUi(command);
            if (result == -5)
            {
                commandPhase = 2;
                if (!IsReadyForMovement(requireNavmesh: false) && DateTime.UtcNow - commandStarted <= TimeSpan.FromSeconds(10))
                    return;
            }
            outcome.Complete = command.FallbackPosition is { } warpSource
                ? Svc.ClientState.TerritoryType == command.TargetTerritoryId && !betweenAreas && IsReadyForMovement() &&
                  Svc.Objects.LocalPlayer is { } arrival &&
                  (observedTransition || Vector3.DistanceSquared(arrival.Position, warpSource) > 36f) &&
                  Vector3.DistanceSquared(arrival.Position, command.Position) <= 36f
                : TransitionCompleted(command);
            if (outcome.Complete && IsHousingEntryWarp(command) &&
                Svc.Objects.LocalPlayer is { } wardArrival &&
                HousingWarpUi.NeedsArrivalReplan(wardArrival.Position, command.Position))
            {
                outcome.Complete = false;
                outcome.ReplanFromLiveOrigin = outcome.Failed = true;
                outcome.FailureReason = "The ward entrance landed at a different position than the indexed warp arrival.";
                return;
            }
            outcome.Failed = !outcome.Complete && (result < 0 || DateTime.UtcNow - commandStarted > TimeSpan.FromMinutes(1));
            if (outcome.Failed)
            {
                outcome.FailureReason = result switch
                {
                    -4 => $"Warp {command.PrimaryId} showed an unexpected confirmation prompt.",
                    -5 => "The Foundation aetheryte menu did not offer travel to the Firmament.",
                    < 0 => $"Warp {command.PrimaryId} could not handle the interaction menu (result {result}).",
                    _ => $"Warp {command.PrimaryId} did not transition to {TerritoryLabels.ForLog(command.TargetTerritoryId)}." +
                         (lastErrorToast is { } error ? $" Last game error: {error}" : "")
                };
                if (!observedTransition && Svc.ClientState.TerritoryType == command.FromTerritoryId &&
                    IsReadyForMovement(requireNavmesh: false))
                    outcome.UnavailableWarp = (ulong)command.PrimaryId << 32 | command.SecondaryId;
            }
        }
    }

    private void UpdateChocoboPorter(MappingCommand command, ref CommandResult outcome)
    {
        if (commandPhase == 0)
        {
            if (FindRouteTargetInRange(command.PrimaryId) is not { } porter || !SetRouteInteractionTarget(porter) ||
                !OpenPorter(porter, command.SecondaryId))
            {
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(10);
                return;
            }
            if (!PrepareChocoboPorterUi(command.SecondaryId, command.TertiaryId))
            {
                outcome.Failed = true;
                return;
            }
            commandPhase = 1;
            commandStarted = DateTime.UtcNow;
        }
        else if (commandPhase == 1)
        {
            if (SelectChocoboPorterDestination())
            {
                commandPhase = 2;
                commandStarted = DateTime.UtcNow;
            }
            else
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(30);
        }
        else if (commandPhase == 2)
        {
            if (Svc.Condition[ConditionFlag.UsingChocoboTaxi] || TryConfirmChocoboPorter())
            {
                commandPhase = 3;
                commandStarted = DateTime.UtcNow;
            }
            else
            {
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(15);
                if (outcome.Failed) LogPorterConfirmation();
            }
        }
        else
        {
            outcome.Complete = !Svc.Condition[ConditionFlag.UsingChocoboTaxi] &&
                       (TransitionCompleted(command) || ChocoboRideCompleted(command));
            outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromMinutes(20);
        }
    }

    private void UpdateReturn(MappingCommand command, ref CommandResult outcome)
    {
        var now = DateTime.UtcNow;
        if (commandPhase == 0)
        {
            if (IsReadyForMovement(requireNavmesh: false) && AddonHelper.IsScreenReady() && !TravelPlayer.IsMoving &&
                WorldTravel.GameInterop.ClientStructsRuntime.UseReturn(command.PrimaryId))
            {
                commandPhase = 1;
                commandStarted = now;
                return;
            }
        }
        else if (TransitionCompleted(command))
        {
            teleportArrival = command.TargetTerritoryId;
            outcome.Complete = true;
            return;
        }

        if (now - commandStarted <= TimeSpan.FromSeconds(commandPhase == 0 ? 10 : observedTransition ? 60 : 12)) return;
        outcome.Failed = true;
        outcome.FailureReason = commandPhase == 0 ? "Return could not be used." : "Return did not complete.";
        outcome.UnavailableWarp = (ulong)command.PrimaryId << 32;
    }

    private void UpdateMoonTravel(MappingCommand command, ref CommandResult outcome)
    {
        AdvanceMoonTravel(command, ref outcome);
        if (!outcome.Failed) return;
        outcome.UnavailableWarp = (ulong)uint.MaxValue << 32 | command.PrimaryId;
        outcome.FailureReason = "The cosmic exploration transport did not start or finish in time.";
    }

    private void AdvanceMoonTravel(MappingCommand command, ref CommandResult outcome)
    {
        if (commandPhase == 0)
        {
            if (!IsLocalPlayerGrounded())
            {
                if (Svc.Condition[ConditionFlag.Mounted] && !commandIssued)
                    commandIssued = Dismount();
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(10);
                return;
            }

            if (commandIssued)
                commandStarted = DateTime.UtcNow;
            commandIssued = false;
            if (!TryInteractWithRouteTarget(command.PrimaryId))
            {
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(10);
                return;
            }
            commandPhase = 1;
            commandStarted = DateTime.UtcNow;
        }
        else if (commandPhase == 1)
        {
            var result = core.AdvanceMoonTravelUi(command.SecondaryId);
            outcome.Failed = result < 0 || DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(30);
            if (result == 2)
            {
                commandPhase = 2;
                commandStarted = DateTime.UtcNow;
            }
        }
        else
        {
            outcome.Complete = TransitionCompleted(command);
            outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromMinutes(1);
        }
    }

    private void UpdateEventPathMove(MappingCommand command, ref CommandResult outcome)
    {
        if (commandPhase == 0)
        {
            if (!IsLocalPlayerGrounded())
            {
                if (Svc.Condition[ConditionFlag.Mounted] && !commandIssued)
                    commandIssued = Dismount();
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(10);
                return;
            }
            var interactionOrigin = Svc.Objects.LocalPlayer?.Position;
            if (interactionOrigin is null || !TryInteractWithRouteTarget(command.PrimaryId))
            {
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(10);
                return;
            }
            scriptedRideOrigin = interactionOrigin.Value;
            commandPhase = 1;
            commandStarted = DateTime.UtcNow;
        }
        else
        {
            var playerPosition = Svc.Objects.LocalPlayer?.Position;
            if (commandPhase == 1)
            {
                if (playerPosition is { } current &&
                    MappingCommand.HasScriptedRideDeparted(scriptedRideOrigin, current))
                    commandPhase = 2;
                else
                    outcome.Failed = core.AdvanceEventPathMoveUi(command.SecondaryId) < 0;
            }
            if (commandPhase == 2)
                outcome.Complete = Svc.ClientState.TerritoryType == command.TargetTerritoryId &&
                    !Svc.Condition[ConditionFlag.OccupiedInEvent] &&
                    playerPosition is { } arrival && Vector3.Distance(arrival, command.Position) <= 40f;
            outcome.Failed |= DateTime.UtcNow - commandStarted > TimeSpan.FromMinutes(5);
        }
    }

    private Task<CoreTravelStep[]> FindOccultCrescentOnwardRouteAsync(uint destination, Vector3? goal, CancellationToken token)
    {
        if (core.OccultCrescentReturn is not { } departure)
            return Task.FromResult(Array.Empty<CoreTravelStep>());

        var territory = departure.TerritoryId;
        var position = departure.Position;
        if (TerritoryAccess.AreEquivalent(territory, destination))
            destination = territory;

        return RunSnapshotQueryAsync(territory, position, snapshot => goal is { } point
            ? core.FindPath(snapshot, territory, position, destination, point)
            : core.FindPathToTerritory(snapshot, territory, position, destination), token, flightChecks: new FlightRouteChecks());
    }

    private async Task<(uint Territory, Vector3? Position)> LeaveOccultCrescentAsync(
        uint from, Vector3? origin, uint destination, Vector3? goal, CancellationToken token)
    {
        if (!TerritoryAccess.RequiresOccultCrescentExit(from, destination))
            return (from, origin);

        if (!(goal is null && core.OccultCrescentReturn is { } departure && TerritoryAccess.AreEquivalent(destination, departure.TerritoryId)) &&
            (await FindOccultCrescentOnwardRouteAsync(destination, goal, token).ConfigureAwait(false)).Length == 0)
            throw new RouteNotFoundException($"No MappingTheRealm route was found from Phantom Village to {TerritoryLabels.ForLog(destination)}.");

        var timeout = System.Diagnostics.Stopwatch.StartNew();
        var requested = false;
        while (timeout.Elapsed < TimeSpan.FromSeconds(30))
        {
            var arrival = await Svc.Framework.RunOnFrameworkThread<(uint Territory, Vector3? Position)?>(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!IsReadyForMovement(requireNavmesh: false) || !AddonHelper.IsScreenReady())
                    return null;

                var territory = Svc.ClientState.TerritoryType;
                if (territory != from && Svc.Objects.LocalPlayer is { } player)
                    return (territory, player.Position);

                if (!requested && territory == from && !Svc.Condition[ConditionFlag.InCombat] &&
                    (Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56]) &&
                    EventFramework.CanLeaveCurrentContent())
                {
                    EventFramework.LeaveCurrentContent();
                    requested = true;
                }
                return null;
            }).WaitAsync(token).ConfigureAwait(false);
            if (arrival is { } ready)
                return ready;

            await Task.Delay(500, token).ConfigureAwait(false);
        }

        throw new InvalidOperationException($"Could not leave {TerritoryLabels.ForLog(from)} to start the route.");
    }

    private async Task<(Vector3 Destination, List<Vector3> Path, Vector3? Trigger)?> ResolveGroundExitPathAsync(
        Vector3 start, Vector3[] candidates, CancellationToken token, bool rideAround)
    {
        try
        {
            if (rideAround && await FindGroundExitPathAsync(start, candidates, token, walkOnly: true).ConfigureAwait(false) is { } walk)
                return walk;
            return await FindGroundExitPathAsync(start, candidates, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            Svc.Log.Debug(exception, "MappingTheRealm could not resolve the walking exit approach");
        }
        return null;
    }

    private void CancelGroundExitPath()
    {
        groundExitCancellation?.Cancel();
        groundExitCancellation?.Dispose();
        groundExitCancellation = null;
        groundExitPath = null;
        groundExitTrigger = null;
        groundExitMeshWait = default;
    }

    private CoreTravelStep? GetFollowingExit(MappingCommand command)
    {
        var next = CurrentRouteStepIndex + 1;
        if (command.Type != MappingCommandType.Move ||
            (command.Flags & DestinationTypeMask) != (uint)NodeType.ExitRange ||
            next >= CurrentRouteSteps.Length)
            return null;

        var step = CurrentRouteSteps[next];
        return step.Mode == TravelMode.ExitRange && step.FromTerritoryId == command.TargetTerritoryId
            ? step
            : null;
    }

    private static ulong GetUnavailableWarp(CoreTravelStep step, uint ownerId, Vector3 playerPosition)
    {
        if (ownerId == 0 || step.Mode != TravelMode.Warp ||
            step.FromTerritoryId != Svc.ClientState.TerritoryType || !AddonHelper.IsScreenReady())
            return 0;

        var target = FindLiveInteractionTarget([ownerId], playerPosition);
        if (target is { IsTargetable: true } ||
            Vector3.DistanceSquared(target?.Position ?? step.From, playerPosition) > 36f)
            return 0;

        var metadata = step.MetadataId.Split(':', 3);
        return metadata.Length == 3 && uint.TryParse(metadata[0], out var warpId) && warpId != 0 &&
            uint.TryParse(metadata[1], out var warpOwnerId) && warpOwnerId == ownerId ? (ulong)warpId << 32 | ownerId : 0;
    }

    private bool TransitionCompleted(MappingCommand command)
    {
        var betweenAreas = Svc.Condition[ConditionFlag.BetweenAreas] ||
                           Svc.Condition[ConditionFlag.BetweenAreas51];
        return Svc.ClientState.TerritoryType == command.TargetTerritoryId &&
               (observedTransition || command.FromTerritoryId != command.TargetTerritoryId) &&
               !betweenAreas && IsReadyForMovement();
    }

    private static unsafe bool IsEntranceOpen(uint eventId)
    {
        var framework = EventFramework.Instance();
        var handler = framework is null ? null : framework->GetEventHandlerById(eventId);
        return handler is not null && handler->Scene >= 0;
    }

    private static unsafe bool OpenPorter(IGameObject porter, uint handlerId)
    {
        var targets = TargetSystem.Instance();
        var npc = (NativeGameObject*)porter.Address;
        if (targets == null || npc == null) return false;
        targets->InteractWithObject(npc, false);
        var selector = EventHandlerSelector.Instance();
        if (selector == null) return false;
        if (selector->Target == null) return true;
        var events = EventFramework.Instance();
        if (selector->Target != npc || events == null) return false;
        for (int i = 0; i < Math.Min(selector->OptionsCount, selector->Options.Length); i++)
        {
            var handler = selector->Options[i].Handler;
            if (handler == null || handler->Info.EventId.Id != handlerId) continue;
            events->InteractWithHandlerFromSelector(i);
            return true;
        }
        return false;
    }

    private unsafe void OpenEntranceInteraction(uint npcId)
    {
        var targets = TargetSystem.Instance();
        if (FindRouteTargetInRange(npcId) is not { Address: not 0 } target || targets is null)
            return;

        var npc = (NativeGameObject*)target.Address;
        targets->SetHardTarget(npc);
        targets->OpenObjectInteraction(npc);
    }

    private static bool ChocoboRideCompleted(MappingCommand command)
    {
        var player = Svc.Objects.LocalPlayer;
        return player is not null && Svc.ClientState.TerritoryType == command.TargetTerritoryId &&
               !Svc.Condition[ConditionFlag.OccupiedInEvent] &&
               Vector3.Distance(player.Position, command.Position) <= 15f;
    }
}
