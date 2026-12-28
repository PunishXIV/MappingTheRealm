using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private uint teleportArrival;

    private void UpdateTeleport(MappingCommand command, bool navigationReady, ref CommandResult outcome)
    {
        var teleportTerritory = Svc.ClientState.TerritoryType;
        if (TeleportTiming.IsUnexpectedArrival(teleportTerritory, command.FromTerritoryId, command.TargetTerritoryId) &&
            IsReadyForMovement() && AddonHelper.IsScreenReady())
        {
            outcome.ReplanFromLiveOrigin = outcome.Failed = true;
            outcome.FailureReason = $"The player arrived in {TerritoryLabels.ForLog(teleportTerritory)} during the teleport step.";
            return;
        }

        if (!commandIssued)
        {
            if (Svc.Condition[ConditionFlag.InCombat])
            {
                commandStarted = DateTime.UtcNow;
                teleportBlockedSince = default;
                return;
            }
            if (!IsReadyForMovement(requireNavmesh: false) || !AddonHelper.IsScreenReady() || TravelPlayer.IsMoving)
            {
                teleportBlockedSince = default;
                outcome.Failed = DateTime.UtcNow - commandStarted >= TeleportTiming.StartTimeout;
                if (outcome.Failed)
                    outcome.FailureReason = "The character or screen did not become ready to start teleporting.";
                return;
            }

            teleportCastProgress = null;
            teleportCastAcknowledged = false;
            teleportErrorToast = null;
            teleportRejectedWhileOccupied = false;
            teleportSawTicketPrompt = false;
            commandLastAttempt = DateTime.UtcNow;
            commandIssued = true;
            var result = core.Teleport(command.PrimaryId, checked((byte)command.SecondaryId));
            commandIssued = result > 0 || teleportRejectedWhileOccupied;
            if (result == TeleportUnavailableResult)
            {
                commandIssued = false;
                if (!TeleportTiming.IsRestrictionConfirmed(ref teleportBlockedSince, DateTime.UtcNow))
                    return;
                outcome.Failed = true;
                outcome.FailureReason = "The client does not allow a teleport from the current area or state.";
                return;
            }
            outcome.Failed = !commandIssued;
            commandStarted = DateTime.UtcNow;
        }
        else
        {
            outcome.Complete = TransitionCompleted(command);
            if (outcome.Complete)
            {
                teleportArrival = command.TargetTerritoryId;
                return;
            }

            var now = DateTime.UtcNow;
            var zoningStarted = observedTransition ||
                (command.FromTerritoryId != command.TargetTerritoryId && Svc.ClientState.TerritoryType == command.TargetTerritoryId);
            var castingTeleport = Svc.Objects.LocalPlayer is { IsCasting: true, CastActionId: TeleportActionId };
            if ((castingTeleport || commandPhase != 0 && !teleportCastAcknowledged) &&
                ReadTeleportCast() is { } sample)
            {
                if (castingTeleport)
                    teleportCastProgress = (sample.Sequence, sample.Current, sample.Total);
                if (teleportCastProgress is { Sequence: > 0 } cast &&
                    sample.ResponseSequence == cast.Sequence && sample.ResponseAction == TeleportActionId)
                    teleportCastAcknowledged = true;
            }
            if (castingTeleport)
            {
                if (commandPhase == 0)
                {
                    teleportCastPosition = Svc.Objects.LocalPlayer?.Position;
                    Svc.Log.Information("MappingTheRealm observed the teleport cast to aetheryte {AetheryteId}", command.PrimaryId);
                }
                commandPhase = 1;
            }
            else if (commandPhase == 1)
            {
                commandPhase = 2;
                var displacement = teleportCastPosition is { } castPosition && Svc.Objects.LocalPlayer is { } player
                    ? Vector3.Distance(castPosition, player.Position)
                    : (float?)null;
                Svc.Log.Information(
                    "MappingTheRealm teleport cast ended for aetheryte {AetheryteId} after {Elapsed:F2}s since request, cast progress {Current:F2}/{Total:F2}s, matching action effect observed {Acknowledged}, displacement {Displacement:F2}, in combat {InCombat}, local navigation moving {Moving}, zoning {Zoning}",
                    command.PrimaryId, (now - commandStarted).TotalSeconds,
                    teleportCastProgress?.Current, teleportCastProgress?.Total, teleportCastAcknowledged, displacement,
                    Svc.Condition[ConditionFlag.InCombat], localNavigation.IsPathRunning, zoningStarted);
            }
            var ticketPromptOpen = commandPhase == 0 && !zoningStarted && IsTeleportTicketPromptOpen();
            teleportSawTicketPrompt |= ticketPromptOpen;
            if (castingTeleport || ticketPromptOpen)
                commandLastAttempt = now;

            if (zoningStarted && !navigationReady)
            {
                if (MeshWaitFailed(now)) return;
                commandStarted = now;
                commandLastAttempt = now;
                return;
            }

            var interrupted = commandPhase == 2 && !zoningStarted && teleportCastProgress is { } endedCast &&
                              TeleportTiming.WasCastInterrupted(endedCast.Current, endedCast.Total, teleportCastAcknowledged);
            var rejectedWhileOccupied = TeleportTiming.WasRejectedWhileOccupied(teleportRejectedWhileOccupied,
                commandPhase != 0, zoningStarted, teleportSawTicketPrompt);
            var silentRequest = TeleportTiming.CanRetrySilentRequest(retriedTeleport, commandPhase != 0,
                zoningStarted, teleportSawTicketPrompt, teleportErrorToast is not null);
            var idle = now - commandLastAttempt;
            var inCombat = Svc.Condition[ConditionFlag.InCombat];
            if (inCombat && !teleportCastAcknowledged && (interrupted || silentRequest) && !castingTeleport &&
                !zoningStarted && !ticketPromptOpen && !teleportSawTicketPrompt)
            {
                commandIssued = false;
                commandStarted = now;
                commandPhase = 0;
                teleportBlockedSince = default;
                return;
            }
            var shouldRetry = rejectedWhileOccupied || interrupted && teleportErrorToast is null || silentRequest;
            var retryReady = TeleportTiming.IsHandoffSettled(ref teleportRetryIdleSince, now,
                !shouldRetry || Svc.ClientState.TerritoryType != command.FromTerritoryId ||
                inCombat || !IsReadyForMovement(requireNavmesh: false) ||
                !AddonHelper.IsScreenReady() || IsTeleportTicketPromptOpen() || TravelPlayer.IsMoving ||
                localNavigation.IsPathRunning || localNavigation.IsSimplePathfindInProgress);
            if (retryReady && !retriedTeleport && (!silentRequest || idle >= TeleportTiming.StartTimeout))
            {
                retriedTeleport = true;
                commandIssued = false;
                commandPhase = 0;
                commandStarted = now;
                commandLastAttempt = default;
                teleportBlockedSince = default;
                var retryReason = silentRequest ? "no cast or transition started"
                    : rejectedWhileOccupied ? "the occupied rejection" : "an early cast interruption";
                Svc.Log.Information("MappingTheRealm retrying teleport to aetheryte {AetheryteId} after {Reason:l}",
                    command.PrimaryId, retryReason);
                return;
            }

            if (silentRequest && !inCombat && idle < TeleportTiming.StartTimeout + TeleportTiming.CastHandoffGrace)
                return;

            outcome.FailureReason = !zoningStarted && !castingTeleport && inCombat
                ? "The character entered combat before the teleport completed."
                : TeleportTiming.GetFailure(now - commandStarted, idle, commandPhase != 0,
                    zoningStarted, ticketPromptOpen);
            outcome.Failed = outcome.FailureReason is not null;
            if (outcome.Failed && inCombat) outcome.FailureCode = "InCombat";
            if (outcome.Failed && !inCombat)
            {
                if (rejectedWhileOccupied)
                    outcome.FailureReason = "The game rejected the teleport because the character was occupied.";
                else if (interrupted)
                    outcome.FailureReason = "The teleport cast was interrupted before completion.";
            }
            if (outcome.Failed)
                Svc.Log.Information(
                    "MappingTheRealm teleport failure evidence for aetheryte {AetheryteId}: matching action effect observed {Acknowledged}, last game error during attempt {Toast}, game error age {ToastAge:F2}s",
                    command.PrimaryId, teleportCastAcknowledged, teleportErrorToast,
                    teleportErrorToast is null ? (double?)null : (now - teleportErrorToastAt).TotalSeconds);
        }
    }

    internal async Task WaitForCancelledTeleportAsync(CancellationToken token)
    {
        if (!Volatile.Read(ref cancelledTeleportPending))
            return;

        var started = DateTime.UtcNow;
        while (!await Svc.Framework.RunOnFrameworkThread(() =>
               {
                   var now = DateTime.UtcNow;
                   var busy = !IsReadyForMovement(requireNavmesh: false) || !AddonHelper.IsScreenReady() ||
                              IsTeleportTicketPromptOpen();
                   if (!TeleportTiming.IsHandoffSettled(ref cancelledTeleportIdleSince, now, busy))
                       return false;
                   Volatile.Write(ref cancelledTeleportPending, false);
                   return true;
               }).WaitAsync(token).ConfigureAwait(false))
        {
            if (DateTime.UtcNow - started >= TimeSpan.FromMinutes(1))
                throw new InvalidOperationException("The previous teleport did not settle before the new route could start.");
            await Task.Delay(100, token).ConfigureAwait(false);
        }
    }

    private static unsafe (uint Sequence, uint ResponseSequence, uint ResponseAction, float Current, float Total)? ReadTeleportCast()
    {
        if (Svc.Objects.LocalPlayer is not { Address: not 0 } player)
            return null;
        var cast = ((NativeCharacter*)player.Address)->GetCastInfo();
        return cast is null
            ? null
            : (cast->SourceSequence, cast->ResponseSourceSequence, cast->ResponseActionId,
                cast->CurrentCastTime, cast->TotalCastTime);
    }

    private static unsafe bool IsTeleportTicketPromptOpen()
    {
        var telepo = Telepo.Instance();
        var manager = RaptureAtkUnitManager.Instance();
        if (telepo is null || manager is null || telepo->UseTicketInvoker.AddonId is 0 or > ushort.MaxValue)
            return false;

        var addon = manager->AtkUnitManager.GetAddonById((ushort)telepo->UseTicketInvoker.AddonId);
        return addon is not null && addon->IsVisible;
    }
}
