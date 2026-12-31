using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Text.SeStringHandling;
using Lumina.Text.ReadOnly;
using MappingTheRealm.WorldTravel.Models;
using NodeType = MappingTheRealm.WorldTravel.Enums.NodeType;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor : IDisposable
{
    private static readonly uint DestinationTypeMask = 0xFFFF;
    private const float TerminalTargetSearchRadius = 40f;
    private const uint MountNotAuthorizedMessageId = 653;
    private const int WarpRangeCorrectionPhase = 3;
    private const int ShardApproachPhase = 3;
    private const uint TeleportActionId = 5;
    private const int TeleportUnavailableResult = -1672;
    private const uint JumpActionId = 2;
    private static readonly TimeSpan MoveStartupGrace = TimeSpan.FromMilliseconds(350);
    private bool mountDenied;
    private bool crossedRestrictedSubarea;
    private bool replannedAfterRestriction;
    private bool moveObserved;
    private bool moveUsedFallback;
    private bool moveCorrectedRange;
    private bool triedLiveApproach;
    private bool triedPlannedApproach;
    private bool triedGroundStallJump;
    private Vector3 moveDestination;
    private ulong terminalInteractionObjectId;
    private bool terminalFollowsUniqueLiveNpc;
    private Vector3? teleportCastPosition;
    private (uint Sequence, float Current, float Total)? teleportCastProgress;
    private bool teleportCastAcknowledged;
    private bool retriedTeleport;
    private bool teleportRejectedWhileOccupied;
    private bool teleportSawTicketPrompt;
    private string? teleportErrorToast;
    private DateTime teleportErrorToastAt;
    private DateTime teleportBlockedSince;
    private DateTime teleportRetryIdleSince;
    private string? aethernetErrorToast;
    private DateTime aethernetInteractionAt;
    private int aethernetInteractionAttempts;
    private bool shardApproachFinished;
    private Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?>? aethernetApproach;
    private DateTime warpInteractionAt;
    private bool warpRangeRejected;
    private string? lastErrorToast;
    private bool retriedWarpRange;
    private bool cancelledTeleportPending;
    private DateTime cancelledTeleportIdleSince;
    private readonly List<Vector3> attemptedApproachPoints = [];
    private Vector3 moveProgressPosition;
    private DateTime moveProgressAt;
    private readonly InteractionDescent interactionDescent = new();
    private DateTime interactionLandingStarted;
    private DateTime interactionLandingHandoff;
    private DateTime interactionDescentAttemptAt;
    private bool triedLandingRecovery;
    private Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?>? landingRecoveryPath;
    private Vector3? landingRecoveryDestination;
    private Vector3 interactionLandingFloor;
    private Vector3 interactionLandingOrigin;
    private Vector3? interactionLandingApproach;
    private DateTime interactionGroundingStarted;
    private DateTime targetWaitStarted;
    private Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?>? npcLandingPath;
    private (Vector3 Start, Vector3 Destination, List<Vector3> Path)? plannedNpcLanding;
    private Task<(Vector3 Start, Vector3 Destination, List<Vector3> Path)?>? flightMovePath;
    private Vector3 scriptedRideOrigin;
    private bool diveExitApproach;
    private CancellationTokenSource? groundExitCancellation;
    private Task<(Vector3 Destination, List<Vector3> Path, Vector3? Trigger)?>? groundExitPath;
    private Vector3? groundExitTrigger;
    private DateTime groundExitMeshWait;

    private Task ResetExecutionStateAsync(bool started, CancellationToken token) =>
        Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposed, this);
            CancelPrefetch();
            CurrentRouteSteps = started ? core.GetExecutionSteps(out _) : [];
            if (CurrentRouteSteps is [var first, { Mode: WorldTravel.Enums.TravelMode.Warp }, ..] &&
                measuredConnections.TryGetValue(new(first.FromTerritoryId, first.From, first.To), out var connection) &&
                connection.Path.IncludesDive)
                plannedWalk = (first.From, first.To, connection.Path);
            if (CurrentRouteSteps is not [{ GroundMovement: GroundMovementMode.Flight }, ..])
                initialFlight = null;
            reserveSprintThrough = sprintReservations?.LastRequiredStep(CurrentRouteSteps) ?? -1;
            reportedSprintWait = false;
            RecordRoutePlan(started, CurrentRouteSteps);
            CurrentRouteStepIndex = 0;
            activeCommand = null;
            commandIssued = false;
            commandPhase = 0;
            observedTransition = false;
            observedWksAttunement = false;
            diveExitApproach = false;
            divePath = null;
            commandLastAttempt = default;
            meshWaitStarted = default;
            IsExecuting = started;
        });

    public MappingCommand NextCommand() => core.NextCommand();

    public void CompleteCommand(bool success) => core.CompleteCommand(success);

    private struct CommandResult
    {
        public bool Complete, Failed, LandingFailed, LandingTimedOut;
        public string? FailureReason;
        public string? FailureCode;
        public ulong UnavailableWarp;
        public bool ReplanFromLiveOrigin, RejectedFlight, RestrictionCleared;
    }

    private DateTime meshWaitStarted;

    private bool MeshWaitFailed(DateTime now)
    {
        var error = localNavigation.MeshWaitFailure(ref meshWaitStarted, now);
        if (error == null) return false;

        routeCompletion?.TrySetException(error);
        if (activeCommand != null) CompleteCommand(false);
        commandIssued = false;
        Stop();
        localNavigation.StopMovement();
        return true;
    }

    internal void UpdateExecution()
    {
        if (disposed)
            return;
        if (!IsExecuting)
            return;

        var navigationReady = localNavigation.IsReady;
        if (!navigationReady && activeCommand?.Type != MappingCommandType.Teleport && interactionLandingStarted == default)
        {
            if (MeshWaitFailed(DateTime.UtcNow))
                return;
            commandStarted = DateTime.UtcNow;
            npcLandingPath = null;
            CancelGroundExitPath();
            if (activeCommand?.Type == MappingCommandType.Move && commandIssued && localDiveApproach is null)
            {
                commandIssued = false;
                triedLiveApproach = false;
                triedPlannedApproach = false;
                commandPhase = 0;
            }
            return;
        }

        if (navigationReady)
        {
            meshWaitStarted = default;
            if (Svc.ClientState.TerritoryType != diagnosticsTerritory)
                LogRouteSnapshot("zone change");
            core.AdvanceTalk();
        }

        if (activeCommand is null)
        {
            var next = NextCommand();
            if (next.Type == MappingCommandType.None)
                return;
            if (next.Type is MappingCommandType.Completed or MappingCommandType.Failed)
            {
                IsExecuting = false;
                if (next.Type == MappingCommandType.Completed)
                    routeCompletion?.TrySetResult(0);
                else
                    routeCompletion?.TrySetException(new InvalidOperationException("MappingTheRealm route execution failed."));
                return;
            }
            if (movementConfiguration.StayInZone && next.TargetTerritoryId != 0 &&
                next.TargetTerritoryId != Svc.ClientState.TerritoryType)
            {
                core.CancelExecution();
                IsExecuting = false;
                routeCompletion?.TrySetException(new RouteFailure("ZoneChange", "The next step would leave the current territory."));
                return;
            }
            if (next.Type == MappingCommandType.Move && next.GroundMovement == (uint)GroundMovementMode.Sprint &&
                CurrentRouteStepIndex <= reserveSprintThrough)
            {
                next = next.WithGroundMovement((uint)GroundMovementMode.Foot);
                RecordRouteActivity("Preserving planned movement speed", $"Required on step {reserveSprintThrough + 1}.");
                Svc.Log.Information("Skipping Sprint on step {Step} for a transfer on step {JumpStep}",
                    CurrentRouteStepIndex + 1, reserveSprintThrough + 1);
            }
            PrefetchNextZone();
            activeCommand = next;
            commandIssued = false;
            commandStarted = DateTime.UtcNow;
            commandLastAttempt = default;
            teleportBlockedSince = default;
            teleportRetryIdleSince = default;
            retriedTeleport = false;
            aethernetErrorToast = null;
            aethernetInteractionAt = default;
            aethernetInteractionAttempts = 0;
            shardApproachFinished = false;
            aethernetApproach = null;
            warpInteractionAt = default;
            warpRangeRejected = false;
            lastErrorToast = null;
            retriedWarpRange = false;
            mountDenied = false;
            crossedRestrictedSubarea = false;
            interactionLandingStarted = default;
            interactionLandingHandoff = default;
            interactionDescentAttemptAt = default;
            triedLandingRecovery = false;
            landingRecoveryPath = null;
            landingRecoveryDestination = null;
            interactionLandingApproach = null;
            interactionGroundingStarted = default;
            targetWaitStarted = default;
            diveEntryReachedAt = default;
            diveDismountStartedAt = default;
            npcLandingPath = null;
            flightMovePath = null;
            exitMoveStoppedAt = default;
            commandPhase = 0;
            housingWarpUi = default;
            triedLiveApproach = false;
            triedPlannedApproach = false;
            triedGroundStallJump = false;
            attemptedApproachPoints.Clear();
            if (next.Type != MappingCommandType.WaitForTerritory)
            {
                observedTransition = false;
                diveExitApproach = false;
            }
            observedWksAttunement = false;
            RecordCommandStart(next);
                Svc.Log.Information(
                "MappingTheRealm step {Step}/{Total}: {Action}, {From:l} -> {To:l}, position {Position}, fallback {Fallback}, IDs {Primary}/{Secondary}/{Tertiary}, flags {Flags}",
                CurrentRouteStepIndex + 1, CurrentRouteSteps.Length, next.ActionLabel,
                TerritoryLabels.ForLog(next.FromTerritoryId), TerritoryLabels.ForLog(next.TargetTerritoryId),
                next.Position, next.FallbackPosition, next.PrimaryId, next.SecondaryId, next.TertiaryId, next.Flags);
        }

        var command = activeCommand.Value;
        var outcome = new CommandResult();
        var followingExit = GetFollowingExit(command);
        var exitId = followingExit is { } exitRoute && uint.TryParse(exitRoute.MetadataId, out var parsedExitId)
            ? parsedExitId : command.PrimaryId;
        var diving = Svc.Condition[ConditionFlag.Diving];
        var betweenAreas = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];
        if (followingExit is { } diveExit && diveExit.FromTerritoryId == diveExit.ToTerritoryId &&
            Svc.Objects.LocalPlayer is { } approachingExit)
        {
            diveExitApproach |= diving || ((Svc.Condition[ConditionFlag.Swimming] || Svc.Condition[ConditionFlag.InFlight]) &&
                approachingExit.Position.Y - command.Position.Y > 8f);
            if (diveExitApproach)
            {
                betweenAreas &= Vector3.DistanceSquared(approachingExit.Position, command.Position) <= 100f ||
                                Vector3.DistanceSquared(approachingExit.Position, diveExit.To) <= 100f;
                if (!diving && !betweenAreas && Vector3.DistanceSquared(approachingExit.Position, diveExit.To) <= 16f)
                    observedTransition = true;
            }
        }
        observedTransition |= betweenAreas;

        switch (command.Type)
        {
            case MappingCommandType.Move:
                UpdateMove(ref command, followingExit, exitId, diving, ref outcome);
                break;

            case MappingCommandType.UseAethernet:
                UpdateAethernet(command, ref outcome);
                break;

            case MappingCommandType.UsePortal:
                if (!commandIssued)
                {
                    commandIssued = TryInteractWithRouteTarget(command.PrimaryId);
                    outcome.Failed = !commandIssued && DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(10);
                }
                else
                {
                    outcome.Complete = TransitionCompleted(command);
                    outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromMinutes(1);
                }
                break;

            case MappingCommandType.Teleport:
                UpdateTeleport(command, navigationReady, ref outcome);
                break;

            case MappingCommandType.WaitForTerritory:
                outcome.Complete = TransitionCompleted(command);
                if (outcome.Complete && diveExitApproach && !diving && command.PrimaryId != 0 &&
                    CurrentRouteStepIndex + 1 < CurrentRouteSteps.Length && routeCompletion is not null)
                {
                    CompleteCommand(true);
                    core.CancelExecution();
                    activeCommand = null;
                    IsExecuting = false;
                    routeCompletion.TrySetResult(command.PrimaryId);
                    return;
                }
                outcome.Failed = DateTime.UtcNow - commandStarted > TimeSpan.FromMinutes(1);
                break;

            case MappingCommandType.UseWarp:
                UpdateWarp(command, betweenAreas, ref outcome);
                break;

            case MappingCommandType.UseChocoboPorter:
                UpdateChocoboPorter(command, ref outcome);
                break;

            case MappingCommandType.UseMoonTravel:
                UpdateMoonTravel(command, ref outcome);
                break;

            case MappingCommandType.UseEventPathMove:
                UpdateEventPathMove(command, ref outcome);
                break;

            case MappingCommandType.UseReturn:
                UpdateReturn(command, ref outcome);
                break;

            default:
                Svc.Log.Warning("MappingTheRealm execution command {Command} is not wired yet", command.ActionLabel);
                outcome.Failed = true;
                break;
        }

        if (!outcome.Complete && !outcome.Failed)
            return;

        StopInteractionLanding();

        if (outcome.LandingTimedOut && !triedLandingRecovery && !diving && !Svc.Condition[ConditionFlag.Swimming] &&
            TryGetInteractionRangeBaseId(command, out var stalledTargetId) &&
            FindLiveInteractionTargetForMove(command, stalledTargetId) is { } stalledTarget &&
            Svc.Objects.LocalPlayer is { } stalledPlayer)
        {
            triedLandingRecovery = true;
            landingRecoveryPath = FindAlternateLandingPathAsync(command, stalledTarget, stalledPlayer.Position);
            Svc.Log.Information("MappingTheRealm checking alternate landing spots after descent stalled at {Position} for object {BaseId}",
                stalledPlayer.Position, stalledTargetId);
            return;
        }

        if (outcome.LandingFailed && !triedLandingRecovery && !diving && !Svc.Condition[ConditionFlag.Swimming] &&
            TryGetInteractionRangeBaseId(command, out var landingTarget) &&
            GetInteractionLandingFloor(command, landingTarget) is { } retryFloor)
        {
            triedLandingRecovery = true;
            var hover = retryFloor.Floor with { Y = retryFloor.Floor.Y + WalkingPathValidation.InteractionHoverHeight };
            if (retryFloor.CanDescend || TrySubmitMove(hover, 2))
            {
                interactionLandingHandoff = default;
                interactionDescentAttemptAt = default;
                if (!retryFloor.CanDescend)
                {
                    commandIssued = true;
                    interactionLandingApproach = hover;
                }
                Svc.Log.Information("MappingTheRealm retrying landing for object {BaseId} over verified floor {Floor}: {Reason}",
                    landingTarget, retryFloor.Floor, outcome.FailureReason);
                return;
            }
        }

        if (outcome.Failed && outcome.UnavailableWarp != 0 && command.Type == MappingCommandType.Move &&
            Svc.Objects.LocalPlayer is { } localPlayer &&
            core.TrySwitchNextWarpOwner(command.PrimaryId, localPlayer.Position, id => FindRouteTargetInRange(id) != null))
        {
            CurrentRouteSteps = core.GetExecutionSteps(out _);
            var replacement = CurrentRouteSteps[CurrentRouteStepIndex + 1].MetadataId;
            RecordRouteActivity("Using the active warp NPC", $"Replaced {command.PrimaryId} with {replacement} at the same stop.");
            Svc.Log.Information("MappingTheRealm switched unavailable warp owner {Owner} to {Replacement}", command.PrimaryId, replacement);
            outcome.Failed = false;
            outcome.Complete = true;
        }
        else if (outcome.Failed && outcome.UnavailableWarp != 0 && command.Type == MappingCommandType.Move &&
            TryGetInteractionRangeBaseId(command, out var hiddenNpc) && Svc.Objects.LocalPlayer is { } waiting)
        {
            var first = targetWaitStarted == default;
            if (WalkingPathValidation.WaitForInteractionTarget(DateTime.UtcNow, ref targetWaitStarted,
                Vector3.DistanceSquared(waiting.Position, moveDestination)))
            {
                if (first) RecordRouteActivity("Waiting for interaction target", $"Base ID {hiddenNpc}");
                return;
            }
        }

        string? failureMessage = null;
        if (outcome.Failed)
        {
            if (IsTerminalInteractable(command.TargetTerritoryId, command.Position) && Svc.Objects.LocalPlayer is { } player)
                IsTerminalInteractionReady(player.Position, "after move failure", logRejected: true);
            var reason = outcome.UnavailableWarp != 0 && outcome.FailureReason is null
                ? $"Warp {outcome.UnavailableWarp >> 32} is unavailable. Object {unchecked((uint)outcome.UnavailableWarp)} was missing or untargetable at the approach."
                : outcome.FailureReason ?? command.Type switch
            {
                MappingCommandType.Teleport when !commandIssued => "The game rejected the teleport request.",
                MappingCommandType.Teleport or MappingCommandType.WaitForTerritory => "The destination territory did not become ready in time.",
                MappingCommandType.UsePortal when !commandIssued => $"Portal {command.PrimaryId} could not be interacted with.",
                MappingCommandType.UsePortal => $"Portal {command.PrimaryId} did not lead to the expected territory.",
                MappingCommandType.UseChocoboPorter when commandPhase == 0 => "The porter could not be opened or its route was unavailable.",
                MappingCommandType.UseChocoboPorter when commandPhase == 1 => "The porter destination could not be selected.",
                MappingCommandType.UseChocoboPorter when commandPhase == 2 => "The porter confirmation could not be matched.",
                _ => "The step did not complete."
            };
            if (command.Type == MappingCommandType.Move)
            {
                var exitRange = (command.Flags & DestinationTypeMask) == (uint)NodeType.ExitRange;
                reason += $" Move to ExitRange: {(exitRange ? "yes" : "no")}.";
                if (followingExit is { } exitStep)
                    reason += $" Exit destination: {TerritoryLabels.ForLog(exitStep.ToTerritoryId)}.";
            }
            failureMessage = $"Step {CurrentRouteStepIndex + 1}/{CurrentRouteSteps.Length} ({command.ActionLabel}, " +
                $"{TerritoryLabels.ForLog(command.FromTerritoryId)} -> {TerritoryLabels.ForLog(command.TargetTerritoryId)}): {reason}";
            Svc.Log.Debug(
                "MappingTheRealm step failure state: territory {Territory:l}, player {Position}, phase {Phase}, issued={Issued}, saw transition={Transition}",
                TerritoryLabels.ForLog(Svc.ClientState.TerritoryType), Svc.Objects.LocalPlayer?.Position, commandPhase, commandIssued, observedTransition);
        }

        CancelGroundExitPath();
        if (ActiveReport is { } report)
        {
            RecordRouteZone();
            if (failureMessage != null)
                report.Record($"Leg {CurrentRouteStepIndex + 1} interrupted", failureMessage);
            else if (outcome.Complete)
                report.Record($"Leg {CurrentRouteStepIndex + 1} complete",
                    $"{command.ActionLabel}. Arrived in {TerritoryLabels.ForLog(Svc.ClientState.TerritoryType)} at {Svc.Objects.LocalPlayer?.Position}");
        }
        CompleteCommand(outcome.Complete);
        if (outcome.Complete) CurrentRouteStepIndex++;
        activeCommand = null;
        commandIssued = false;
        commandPhase = 0;
        if (!outcome.Complete || !followingExit.HasValue)
            observedTransition = false;
        observedWksAttunement = false;
        commandLastAttempt = default;
        if (failureMessage is not null)
        {
            IsExecuting = false;
            routeCompletion?.TrySetException(new RouteStepFailedException(failureMessage, outcome.UnavailableWarp,
                outcome.ReplanFromLiveOrigin ? command.Type : null, outcome.RejectedFlight, outcome.RestrictionCleared, outcome.FailureCode ?? "Failed"));
        }
    }

    internal async Task StopRouteAsync(CancellationToken token)
    {
        await Svc.Framework.RunOnFrameworkThread(() =>
        {
            if (disposed) return;
            Stop();
            localNavigation.StopMovement();
        }).WaitAsync(token).ConfigureAwait(false);
    }

    private void Stop()
    {
        if (activeCommand is { Type: MappingCommandType.Teleport } && commandIssued)
        {
            cancelledTeleportIdleSince = default;
            Volatile.Write(ref cancelledTeleportPending, true);
        }

        CancelPrefetch();
        StopInteractionLanding();
        CancelGroundExitPath();
        flightMovePath = null;
        localDiveApproach = null;
        divePath = null;
        Interlocked.Increment(ref routeStopVersion);
        CancelReachabilityQuery();
        core.CancelExecution();
        activeCommand = null;
        IsExecuting = false;
        CurrentRouteSteps = [];
        CurrentRouteStepIndex = 0;
        routeCompletion?.TrySetCanceled();
        commandPhase = 0;
        observedTransition = false;
        observedWksAttunement = false;
        commandLastAttempt = default;
    }

    private void CancelReachabilityQuery()
    {
        lock (reachabilityLock)
            reachabilityCancellation?.Cancel();
    }

    private void OnRouteErrorToast(ref SeString message, ref bool isHandled)
    {
        var text = new ReadOnlySeStringSpan(message.Encode()).ExtractText();
        if (enteringResidence && text.Length > 0) residenceError = text;
        if (IsExecuting && text.Length > 0 && text != lastErrorToast)
        {
            lastErrorToast = text;
            Svc.Log.Information("Game error during {Command}: {Message}", activeCommand?.Type, text);
            ActiveReport?.Record("Game error", text, updateStatus: false);
        }
        if (IsExecuting && commandIssued && activeCommand is { Type: MappingCommandType.Teleport })
        {
            teleportErrorToast = text;
            teleportErrorToastAt = DateTime.UtcNow;
            if (commandPhase == 0)
                teleportRejectedWhileOccupied |= TeleportTiming.IsRetryableStartRejection(text,
                    teleportErrorToastAt - commandLastAttempt, GetLogMessageText);
        }
        if (IsExecuting && !commandIssued && activeCommand is { Type: MappingCommandType.UseAethernet } &&
            commandPhase is 0 or 1 && aethernetInteractionAt != default)
        {
            if (WalkingPathValidation.IsRecentInteractionRangeError(text,
                DateTime.UtcNow - aethernetInteractionAt, GetLogMessageText))
                aethernetErrorToast = text;
        }

        if (IsExecuting && activeCommand is { Type: MappingCommandType.UseWarp } &&
            warpInteractionAt != default && WalkingPathValidation.IsRecentInteractionRangeError(text,
                DateTime.UtcNow - warpInteractionAt, GetLogMessageText))
            warpRangeRejected = true;

        if (IsExecuting && !commandIssued && commandLastAttempt != default &&
            activeCommand is { Type: MappingCommandType.Move } command &&
            (command.GroundMovement is 1 or 2 || Svc.Condition[ConditionFlag.Diving]) &&
            string.Equals(text, GetLogMessageText(MountNotAuthorizedMessageId), StringComparison.Ordinal))
            mountDenied = true;
    }

    private static string? GetLogMessageText(uint id) =>
        Svc.SeStringEvaluator.EvaluateFromLogMessage(id, language: Svc.ClientState.ClientLanguage).ExtractText() is { Length: > 0 } text ? text : null;

    private bool IsReadyForMovement(bool requireNavmesh = true)
    {
        var player = Svc.Objects.LocalPlayer;
        return player is not null && (!requireNavmesh || localNavigation.IsReady) &&
               !player.IsCasting &&
               !Svc.Condition[ConditionFlag.BetweenAreas] &&
               !Svc.Condition[ConditionFlag.BetweenAreas51] &&
               !Svc.Condition[ConditionFlag.Occupied] &&
               !Svc.Condition[ConditionFlag.Occupied30] &&
               !Svc.Condition[ConditionFlag.Occupied33] &&
               !Svc.Condition[ConditionFlag.Occupied38] &&
               !Svc.Condition[ConditionFlag.Occupied39] &&
               !Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] &&
               !Svc.Condition[ConditionFlag.OccupiedInEvent] &&
               !Svc.Condition[ConditionFlag.OccupiedInQuestEvent] &&
               !Svc.Condition[ConditionFlag.WatchingCutscene] &&
               !Svc.Condition[ConditionFlag.WatchingCutscene78];
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;
        Svc.Framework.Update -= OnFrameworkUpdate;
        Svc.Condition.ConditionChange -= OnConditionChange;
        Svc.Toasts.ErrorToast -= OnRouteErrorToast;
        queryLifetime.Cancel();
        CancelReachabilityQuery();
        try
        {
            Stop();
        }
        finally
        {
            core.Dispose();
            coreQueryGate.Dispose();
            queryLifetime.Dispose();
        }
    }
}
