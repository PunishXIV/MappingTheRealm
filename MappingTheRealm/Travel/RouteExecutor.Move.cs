using System;
using MappingTheRealm.WorldTravel.GameInterop;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;
using NodeType = MappingTheRealm.WorldTravel.Enums.NodeType;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private void UpdateMove(ref MappingCommand command, CoreTravelStep? followingExit, uint exitId, bool diving, ref CommandResult outcome)
    {
        if (followingExit is { } exit && (observedTransition ||
            (exit.FromTerritoryId != exit.ToTerritoryId && Svc.ClientState.TerritoryType == exit.ToTerritoryId)))
        {
            outcome.Complete = true;
            return;
        }

        var currentTerritory = Svc.ClientState.TerritoryType;
        if (currentTerritory == 0 || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
            return;
        if (!TerritoryAccess.AreEquivalent(currentTerritory, command.TargetTerritoryId))
        {
            outcome.Failed = true;
            outcome.ReplanFromLiveOrigin = command.ReachedDestinationBeforeMoveFinished(currentTerritory, terminalInteractableTerritoryId);
            outcome.FailureReason = $"The player changed territory to {TerritoryLabels.ForLog(currentTerritory)} before reaching the waypoint in {TerritoryLabels.ForLog(command.TargetTerritoryId)}.";
            return;
        }

        if (optionalCloseApproach && !IsReadyForMovement() && Svc.Objects.LocalPlayer is { } local &&
            IsTerminalInteractionReady(local.Position, "optional approach interrupted", normalRange: true))
        {
            if (commandIssued) localNavigation.StopMovement();
            outcome.Complete = true;
            return;
        }

        if (!commandIssued && CurrentRouteSteps.Length > 0 &&
            command.ShouldReplanArrivalWalk(CurrentRouteSteps[0].FromTerritoryId, currentTerritory,
                terminalInteractableTerritoryId, CurrentRouteStepIndex == CurrentRouteSteps.Length - 1))
        {
            outcome.ReplanFromLiveOrigin = outcome.Failed = true;
            outcome.FailureReason = "The final approach needs the destination's live navigation data.";
            return;
        }

        if (followingExit is { } gate && gate.FromTerritoryId != gate.ToTerritoryId &&
            TravelTerritories.IsHousing(gate.FromTerritoryId) &&
            TryAdvanceHousingGateExit(command.FromTerritoryId, command.Position, out outcome.FailureReason))
        {
            outcome.Failed = outcome.FailureReason is not null;
            return;
        }

        if ((requireGroundTravel || command.LandBeforeMove || command.DismountBeforeMove) && !diving &&
            (Svc.Condition[ConditionFlag.InFlight] || interactionLandingHandoff != default) &&
            !PrepareGroundRoute(out outcome.FailureReason))
        {
            outcome.Failed = outcome.FailureReason is not null;
            return;
        }

        var restrictions = MountAccess.ReadMapRestrictions();
        if (!diving && !Svc.Condition[ConditionFlag.Swimming])
        {
            crossedRestrictedSubarea |= restrictions.MountsDisabled || useFlight && restrictions.FlightDisabled;
            if (crossedRestrictedSubarea && !replannedAfterRestriction && !restrictions.MountsDisabled &&
                (!useFlight || !restrictions.FlightDisabled) && movementConfiguration.UseMount &&
                Svc.Objects.LocalPlayer is { } pastBoundary &&
                Vector3.DistanceSquared(pastBoundary.Position, command.Position) > MathF.Max(20f, minMountDistance) *
                    MathF.Max(20f, minMountDistance))
            {
                localNavigation.StopMovement();
                outcome.RestrictionCleared = outcome.Failed = true;
                outcome.FailureReason = "The player left a movement-restricted subarea.";
                return;
            }
        }
        if ((requireUnmountedTravel || command.DismountBeforeMove || restrictions.MountsDisabled) &&
            !diving && Svc.Condition[ConditionFlag.Mounted])
        {
            if (commandIssued)
            {
                localNavigation.StopMovement();
                commandIssued = false;
                triedLiveApproach = false;
                triedPlannedApproach = false;
                commandStarted = DateTime.UtcNow;
                commandLastAttempt = default;
            }
            var now = DateTime.UtcNow;
            if (now - commandStarted >= TimeSpan.FromSeconds(10))
            {
                outcome.Failed = true;
                outcome.FailureReason = "The character did not dismount for this unmounted route.";
            }
            else if (now - commandLastAttempt >= TimeSpan.FromSeconds(1) &&
                     !Svc.Condition[ConditionFlag.MountOrOrnamentTransition] && IsReadyForMovement())
            {
                commandLastAttempt = now;
                Dismount();
            }
            return;
        }

        if (localDiveApproach is { } dive && dive.Goal == command.Position)
        {
            outcome.Complete = AdvanceDiveApproach(command, dive, out outcome.FailureReason);
            outcome.Failed = outcome.FailureReason is not null;
            return;
        }

        var requiresInteractionRange = TryGetInteractionRangeBaseId(command, out var interactionRangeBaseId);
        var terminalApproach = IsTerminalInteractable(command.TargetTerritoryId, command.Position);
        var groundMovement = command.GroundMovement;
        if (requireUnmountedTravel && groundMovement is 1 or 2)
            groundMovement = 0;
        else if (requireGroundTravel && groundMovement == 2)
            groundMovement = 1;
        var useDiveMovement = diving || diveExitApproach;
        var swimExitId = diving && followingExit is { } swimExit && swimExit.FromTerritoryId == swimExit.ToTerritoryId
            ? exitId : 0;
        var zoneExitId = !useDiveMovement && followingExit is { } zoneExit && zoneExit.FromTerritoryId != zoneExit.ToTerritoryId
            ? exitId : 0;
        if (!useDiveMovement && !Svc.Condition[ConditionFlag.Swimming] &&
            (groundMovement == 2 && (restrictions.FlightDisabled || restrictions.MountsDisabled) ||
             groundMovement == 1 && restrictions.MountsDisabled))
        {
            if (commandIssued)
                localNavigation.StopMovement();
            groundMovement = restrictions.MountsDisabled ? 0u : 1u;
            command = command.WithGroundMovement(groundMovement);
            activeCommand = command with { Flags = command.Flags | MappingCommand.LandBeforeMoveFlag };
            commandIssued = triedLiveApproach = triedPlannedApproach = false;
            commandLastAttempt = default;
            commandStarted = DateTime.UtcNow;
            Svc.Log.Information("MappingTheRealm switched to ground movement {Movement} in a restricted subarea", groundMovement);
            RecordRouteActivity($"Switching to {TravelReport.MovementLabel((GroundMovementMode)groundMovement).ToLowerInvariant()}",
                restrictions.MountsDisabled ? "Mounts are restricted in this subarea." : "Flight is restricted in this subarea.");
            return;
        }
        if (useDiveMovement)
            groundMovement = diveExitApproach || groundMovement == 2 || localNavigation.IsDivePosition(command.Position) ? 2u : 0u;
        else if (requiresInteractionRange && !command.LandBeforeMove && !command.IsGroundApproach(localInteractionApproach) &&
                 Svc.Condition[ConditionFlag.InFlight])
            groundMovement = 2;
        var interactionFlight = requiresInteractionRange && groundMovement == 2 && !useDiveMovement &&
                                !Svc.Condition[ConditionFlag.Swimming];
        var npcFlight = interactionFlight && npcLandingPath is not null;

        bool IsGroundExit() => followingExit is { } exit && exit.FromTerritoryId != exit.ToTerritoryId && groundMovement != 2 &&
            !useDiveMovement && !Svc.Condition[ConditionFlag.InFlight] && !Svc.Condition[ConditionFlag.Swimming];

        if (landingRecoveryPath != null && IsGroundedForInteraction())
            landingRecoveryPath = null;
        if (landingRecoveryPath is { } recoveryPath)
        {
            if (!recoveryPath.IsCompleted)
                return;
            landingRecoveryPath = null;
            if (recoveryPath.GetAwaiter().GetResult() is { } recovery &&
                Svc.Objects.LocalPlayer is { } recovering &&
                Vector3.DistanceSquared(recovering.Position, recovery.Start) <= 1f &&
                TrySubmitMove(recovery.Destination, 2, path: recovery.Path))
            {
                commandIssued = true;
                landingRecoveryDestination = recovery.Destination;
                return;
            }
            outcome.Failed = true;
            outcome.FailureReason = "The interaction descent stalled and no reachable alternate landing spot was found.";
            return;
        }

        if (landingRecoveryDestination is { } recoveryDestination)
        {
            if (Svc.Objects.LocalPlayer is { } recovering &&
                Vector3.DistanceSquared(recovering.Position, recoveryDestination) <= 0.5f * 0.5f)
            {
                landingRecoveryDestination = null;
            }
            else
            {
                if (DateTime.UtcNow - commandLastAttempt >= MoveStartupGrace && !localNavigation.IsSimplePathfindInProgress &&
                    (!localNavigation.IsPathRunning || Svc.Objects.LocalPlayer is { } stalled && HasMoveStalled(stalled.Position, groundMove: false)))
                {
                    localNavigation.StopMovement();
                    outcome.Failed = true;
                    outcome.FailureReason = $"The alternate interaction landing spot {recoveryDestination} was not reached.";
                }
                return;
            }
        }

        if (interactionLandingStarted != default)
        {
            if (!IsGroundedForInteraction())
            {
                var now = DateTime.UtcNow;
                var dry = !diving && !Svc.Condition[ConditionFlag.Swimming];
                var position = Svc.Objects.LocalPlayer?.Position;
                if (dry && position is { } below)
                {
                    var elapsed = interactionGroundingStarted == default ? TimeSpan.Zero : now - interactionGroundingStarted;
                    var action = WalkingPathValidation.CheckBelowFloor(below, interactionLandingFloor, elapsed);
                    if (action == WalkingPathValidation.BelowFloorAction.Wait)
                    {
                        if (interactionGroundingStarted == default)
                        {
                            interactionGroundingStarted = now;
                            ActiveReport?.Record("Below landing surface", $"Player {below}, mesh {interactionLandingFloor}. Waiting for grounding.", updateStatus: false);
                        }
                        return;
                    }
                    if (action == WalkingPathValidation.BelowFloorAction.Recover)
                    {
                        outcome.LandingTimedOut = outcome.LandingFailed = outcome.Failed = true;
                        outcome.FailureReason = "The character remained airborne just below the verified landing surface.";
                        return;
                    }
                    interactionGroundingStarted = default;
                }
                if (!dry || position is not { } current ||
                    !WalkingPathValidation.StaysOverInteractionFloor(current, interactionLandingFloor) &&
                    !TryRecheckInteractionLandingFloor(command, interactionRangeBaseId, current))
                {
                    outcome.LandingFailed = outcome.Failed = true;
                    ActiveReport?.Record("Descent rejected", $"Player {position}, floor {interactionLandingFloor}, swimming={!dry}, diving={diving}.", updateStatus: false);
                    Svc.Log.Debug("MappingTheRealm rejected descent over floor {Floor} at player position {Position}, swimming={Swimming}, diving={Diving}, controller mode={Mode}",
                        interactionLandingFloor, Svc.Objects.LocalPlayer?.Position, Svc.Condition[ConditionFlag.Swimming],
                        diving, interactionDescent.ControllerMode);
                    outcome.FailureReason = "The character left the verified interaction landing area.";
                }
                else if (now - interactionLandingStarted >= TimeSpan.FromSeconds(10))
                {
                    outcome.LandingTimedOut = outcome.LandingFailed = outcome.Failed = true;
                    outcome.FailureReason = "The character did not land at the interaction approach within 10 seconds.";
                }
                return;
            }

            StopInteractionLanding();
            commandIssued = false;
            commandStarted = DateTime.UtcNow;
            commandLastAttempt = default;
            triedLiveApproach = false;
            triedPlannedApproach = false;
            groundMovement = 0;
            command = command.WithGroundMovement(groundMovement);
            activeCommand = command;
        }

        var swimSurface = moveDestination - Vector3.UnitY * WalkingPathValidation.NpcLandingHoverHeight;
        if (terminalApproach && commandIssued && Svc.Condition[ConditionFlag.Swimming] &&
            !Svc.Condition[ConditionFlag.Mounted] && npcLandingPath is { IsCompletedSuccessfully: true } &&
            npcLandingPath.Result is { } entry && entry.Destination == moveDestination &&
            Svc.Objects.LocalPlayer is { } swimmingPlayer &&
            WalkingPathValidation.StaysOverInteractionFloor(swimmingPlayer.Position, swimSurface) &&
            localNavigation.IsSwimSurface(swimSurface))
        {
            moveDestination = swimSurface;
            RecordRouteActivity("Swimming beside the NPC", $"Checking interaction range for {interactionRangeBaseId}");
        }
        if (terminalApproach && npcFlight && commandIssued && Svc.Condition[ConditionFlag.InFlight] &&
            !localNavigation.IsPathRunning && !localNavigation.IsSimplePathfindInProgress &&
            Svc.Objects.LocalPlayer is { } swimmer &&
            WalkingPathValidation.AtSwimDismount(swimmer.Position, swimSurface) &&
            localNavigation.IsSwimSurface(swimSurface) &&
            localNavigation.IsSwimSurface(swimmer.Position with { Y = swimSurface.Y }))
        {
            var now = DateTime.UtcNow;
            if (interactionLandingHandoff == default) interactionLandingHandoff = now;
            if (now - interactionLandingHandoff > TimeSpan.FromSeconds(5))
            {
                outcome.Failed = true;
                outcome.FailureReason = "The client did not allow dismounting onto the swimming surface.";
            }
            else if (Svc.Condition[ConditionFlag.Mounted] && !Svc.Condition[ConditionFlag.MountOrOrnamentTransition] &&
                     now - interactionDescentAttemptAt >= TimeSpan.FromSeconds(1) && IsReadyForMovement())
            {
                interactionDescentAttemptAt = now;
                if (Dismount()) RecordRouteActivity("Dismounting to swim beside the NPC");
            }
            return;
        }

        if (requiresInteractionRange && !useDiveMovement && Svc.Condition[ConditionFlag.InFlight] &&
            (!commandIssued || !localNavigation.IsSimplePathfindInProgress) &&
            GetInteractionLandingFloor(command, interactionRangeBaseId) is { } landing &&
            Svc.Objects.LocalPlayer is { } approachingPlayer)
        {
            var flightPathRunning = localNavigation.IsPathRunning;
            if (landing.CanDescend && (!flightPathRunning ||
                DateTime.UtcNow - moveProgressAt >= TimeSpan.FromSeconds(1)))
            {
                if (flightPathRunning)
                {
                    localNavigation.StopMovement();
                    interactionLandingHandoff = DateTime.UtcNow;
                    return;
                }
                var now = DateTime.UtcNow;
                if (interactionLandingHandoff == default)
                    interactionLandingHandoff = now;
                if (now - interactionLandingHandoff < TimeSpan.FromMilliseconds(150) ||
                    now - interactionDescentAttemptAt < TimeSpan.FromMilliseconds(200))
                    return;
                interactionDescentAttemptAt = now;
                var descent = interactionDescent.TryStart(out var previousMode);
                if (descent is InteractionDescent.StartResult.Started or InteractionDescent.StartResult.AlreadyDescending)
                {
                    interactionLandingStarted = now;
                    interactionLandingOrigin = interactionLandingFloor = landing.Floor;
                    interactionGroundingStarted = default;
                    Svc.Log.Information("MappingTheRealm native descent for object {BaseId} from {Position} over floor {Floor}: {Result}, controller mode {PreviousMode} -> {Mode}",
                        interactionRangeBaseId, approachingPlayer.Position, landing.Floor, descent, previousMode, interactionDescent.ControllerMode);
                }
                else if (descent == InteractionDescent.StartResult.BindingsUnavailable ||
                         now - interactionLandingHandoff >= TimeSpan.FromSeconds(
                             descent == InteractionDescent.StartResult.ControllerBusy ? 3 : 1))
                {
                    outcome.LandingFailed = outcome.Failed = true;
                    outcome.FailureReason = $"The client did not start the interaction descent ({descent}, controller mode {previousMode} -> {interactionDescent.ControllerMode}).";
                }
                return;
            }

            var hover = landing.Floor with { Y = landing.Floor.Y + WalkingPathValidation.InteractionHoverHeight };
            if (!landing.CanDescend && !flightPathRunning && interactionLandingApproach is null)
            {
                if (TrySubmitMove(hover, 2))
                {
                    interactionLandingApproach = hover;
                    commandIssued = true;
                    Svc.Log.Information("MappingTheRealm flying to {Hover} above the interaction floor {Floor} for object {BaseId}",
                        hover, landing.Floor, interactionRangeBaseId);
                    return;
                }
            }
        }

        var sprint = groundMovement == 3;
        if (!commandIssued)
        {
            if (requiresInteractionRange && IsInInteractionRange(command, interactionRangeBaseId, "move skipped"))
            {
                outcome.Complete = true;
                return;
            }
            if (!IsReadyForMovement())
            {
                if (DateTime.UtcNow - commandStarted >= TimeSpan.FromMinutes(1))
                {
                    outcome.Failed = true;
                    outcome.FailureReason = "Player did not become ready for movement.";
                }
                return;
            }

            if (commandLastAttempt != default &&
                DateTime.UtcNow - commandLastAttempt < TimeSpan.FromMilliseconds(250))
                return;

            if (diving && Svc.Objects.LocalPlayer is { } diver && !ReadyForDiveMove(command, diver.Position))
                return;

            if (!useDiveMovement && groundMovement is 1 or 2 && !TryFinishMounting(out var walkReason))
            {
                if (walkReason is null)
                    return;

                Svc.Log.Information("MappingTheRealm continuing on foot to {Position}: {Reason}", command.Position, walkReason);
                RecordRouteActivity("Continuing on foot", walkReason);
                groundMovement = 0;
                command = command.WithGroundMovement(groundMovement);
                activeCommand = command;
                commandStarted = DateTime.UtcNow;
                commandLastAttempt = default;
            }

            if (sprint && movementConfiguration.UseSprint && !Svc.Condition[ConditionFlag.Mounted] && Navigation.Terrain.GroundMovement.SprintReady())
                Navigation.Movement.MotionDriver.UseAction(4);

            if (IsGroundExit() && Svc.Objects.LocalPlayer is { } walker)
            {
                if (groundExitPath is null)
                {
                    if (!localNavigation.CanSampleArea(Svc.ClientState.TerritoryType))
                    {
                        commandStarted = DateTime.UtcNow;
                        if (localNavigation.MeshWaitFailure(ref groundExitMeshWait, commandStarted, $"exit {exitId}") is { } error)
                        {
                            outcome.Failed = true;
                            outcome.FailureReason = error.Message;
                        }
                        return;
                    }
                    var probes = core.GetReachabilityProbes(command.TargetTerritoryId);
                    var candidates = ReachabilityProbe.ExitPositions(probes, command.Position);
                    groundExitCancellation = CancellationTokenSource.CreateLinkedTokenSource(queryLifetime.Token);
                    groundExitCancellation.CancelAfter(TimeSpan.FromSeconds(10));
                    groundExitPath = ResolveGroundExitPathAsync(walker.Position, candidates, groundExitCancellation.Token, RideAround(groundMovement));
                }
                if (!groundExitPath.IsCompleted)
                    return;

                if (groundExitPath.GetAwaiter().GetResult() is not { } route)
                {
                    outcome.Failed = true;
                    outcome.UnavailableWarp = exitId;
                    outcome.FailureReason = $"No complete walking path reaches exit {exitId} from the current position.";
                    return;
                }
                if (TrySubmitMove(route.Destination, groundMovement, path: route.Path))
                {
                    CancelGroundExitPath();
                    groundExitTrigger = route.Trigger;
                    commandIssued = true;
                    Svc.Log.Information("MappingTheRealm walking to exit {ExitId} at floor point {Floor}",
                        exitId, route.Destination);
                }
                else if (DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(30))
                {
                    outcome.Failed = true;
                    outcome.FailureReason = $"local navigation did not accept the walking path to exit {exitId}.";
                }
                return;
            }

            if (groundMovement == 2 && (!useDiveMovement || swimExitId != 0) && Svc.Objects.LocalPlayer is { } flyer)
            {
                var destination = terminalApproach && localInteractionApproach == command.Position
                    ? command.Position with { Y = command.Position.Y + WalkingPathValidation.InteractionHoverHeight }
                    : command.Position;
                if (interactionFlight && npcLandingPath is null)
                {
                    if (flightMovePath is null && localNavigation.MeshStatus() is { GroundReady: false, IsBuilding: true })
                    {
                        commandStarted = DateTime.UtcNow;
                        return;
                    }
                    var target = FindLiveInteractionTargetForMove(command, interactionRangeBaseId);
                    npcFlight = terminalApproach ? IsTerminalNpc(target) : IsNpc(target, interactionRangeBaseId);
                    if (npcFlight)
                        npcLandingPath = terminalApproach && plannedNpcLanding is { } planned &&
                            Vector3.DistanceSquared(planned.Start, flyer.Position) <= 1f
                            ? Task.FromResult(plannedNpcLanding)
                            : FindNpcLandingPathAsync(flyer.Position, intermediate: terminalApproach ? null :
                                (target?.Position ?? command.Position, target?.HitboxRadius ?? 0f));
                }
                var flightPath = npcFlight ? npcLandingPath! :
                    flightMovePath ??= FindFlightMoveAsync(flyer.Position, destination, command.FallbackPosition,
                        swimExitId != 0 ? swimExitId : zoneExitId, exitOnly: swimExitId != 0);
                if (!flightPath.IsCompleted)
                    return;

                if (flightPath.GetAwaiter().GetResult() is not { } flightMove)
                {
                    if ((uint)CurrentRouteStepIndex < (uint)CurrentRouteSteps.Length)
                    {
                        var step = CurrentRouteSteps[CurrentRouteStepIndex];
                        outcome.RejectedFlight = routeFlightChecks?.RejectFlight(
                            new FlightLeg(step.FromTerritoryId, step.From, step.To)) == true;
                    }
                    outcome.Failed = true;
                    outcome.FailureReason = npcFlight
                        ? $"No verified landing spot with a short walk to NPC {interactionRangeBaseId} was reachable."
                        : $"No complete flight path reaches {destination} from {flyer.Position}.";
                    return;
                }

                if (Vector3.DistanceSquared(flyer.Position, flightMove.Start) > 4f)
                {
                    flightMovePath = null;
                    npcLandingPath = null;
                    return;
                }

                var alternate = swimExitId == 0 && zoneExitId == 0 && flightMove.Destination != destination;
                commandIssued = TrySubmitMove(flightMove.Destination, groundMovement,
                    fallback: alternate, path: flightMove.Path,
                    retryPath: swimExitId == 0);
                if (commandIssued)
                {
                    triedPlannedApproach = true;
                    if (alternate) commandPhase = 1;
                    if (npcFlight)
                        Svc.Log.Information("MappingTheRealm flying to a landing spot beside NPC {BaseId} at {Position}",
                            interactionRangeBaseId, flightMove.Destination);
                }
                else if (DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(30))
                {
                    outcome.Failed = true;
                    outcome.FailureReason = $"local navigation did not accept the verified flight path to {flightMove.Destination}.";
                }
                else if (flightMove.Path is MeasuredPath stale && !localNavigation.IsCurrent(stale))
                {
                    plannedNpcLanding = null;
                    flightMovePath = null;
                    npcLandingPath = null;
                }
                return;
            }

            if (CurrentRouteStepIndex == 0 && groundMovement != 2 && !triedPlannedApproach &&
                plannedWalk is { Path.IncludesDive: true } crossing && crossing.Destination == command.Position)
            {
                if (Svc.Objects.LocalPlayer?.Position != crossing.Start || !localNavigation.IsCurrent(crossing.Path) ||
                    DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(30))
                {
                    outcome.ReplanFromLiveOrigin = outcome.Failed = true;
                    outcome.FailureReason = "The dive crossing needs a new route from the current position.";
                    return;
                }
                commandIssued = triedPlannedApproach = TrySubmitMove(command.Position, groundMovement, path: crossing.Path);
                return;
            }

            commandIssued = (IsScriptedShardApproach(command) &&
                             FindShardFloor(command.FallbackPosition ?? command.Position) is { } shardFloor &&
                             TrySubmitPlannedApproach(shardFloor, groundMovement)) ||
                            (terminalApproach && localInteractionApproach == command.Position &&
                             TrySubmitPlannedApproach(groundMovement == 2
                                 ? command.Position with { Y = command.Position.Y + WalkingPathValidation.InteractionHoverHeight }
                                 : command.Position, groundMovement)) ||
                            (requiresInteractionRange &&
                             TrySubmitLiveApproach(command, interactionRangeBaseId, groundMovement)) ||
                            TrySubmitPlannedApproach(command.Position, groundMovement);
            if (commandIssued && terminalApproach && localInteractionApproach == command.Position)
                attemptedApproachPoints.Add(command.Position);
            if (!commandIssued && command.FallbackPosition is { } fallback)
            {
                commandIssued = TrySubmitMove(fallback, groundMovement, fallback: true);
                if (commandIssued) commandPhase = 1;
            }
            if (!commandIssued && DateTime.UtcNow - commandStarted > TimeSpan.FromSeconds(30))
            {
                outcome.Failed = true;
                var fallbackDetail = command.FallbackPosition is { } point ? $" or fallback {point}" : string.Empty;
                outcome.FailureReason = $"local navigation did not accept a move to {command.Position}{fallbackDetail} within 30 seconds.";
            }
        }
        else
        {
            var pathfinding = localNavigation.IsSimplePathfindInProgress;
            var moving = localNavigation.IsPathRunning;
            moveObserved |= moving;
            if (moving && localNavigation.WaitingForSprint)
            {
                if (!reportedSprintWait)
                    RecordRouteActivity("Waiting for Sprint", "Movement will resume when Sprint is active.");
                reportedSprintWait = true;
                moveProgressAt = DateTime.UtcNow;
                return;
            }
            if (reportedSprintWait)
            {
                reportedSprintWait = false;
                if (moving) RecordRouteActivity("Continuing to the jump");
            }
            var moveFinished = !pathfinding && !moving;
            var player = Svc.Objects.LocalPlayer;
            if (moveFinished && groundExitTrigger is { } trigger && player is not null &&
                Vector3.DistanceSquared(player.Position, moveDestination) <= 2.5f * 2.5f)
            {
                groundExitTrigger = null;
                if (!TrySubmitMove(trigger, groundMovement, path: [trigger]))
                {
                    outcome.Failed = true;
                    outcome.UnavailableWarp = exitId;
                    outcome.FailureReason = $"local navigation did not accept the step into exit {exitId}.";
                }
                return;
            }
            var groundMove = groundMovement != 2 && !diving && !Svc.Condition[ConditionFlag.InFlight] &&
                             !Svc.Condition[ConditionFlag.Swimming];
            var watchMoveProgress = moving && !pathfinding &&
                                    (groundMovement == 2 || groundMove && !followingExit.HasValue &&
                                        IsReadyForMovement(requireNavmesh: false));
            if (!watchMoveProgress)
                moveProgressAt = DateTime.UtcNow;
            var distance = player is null
                ? float.MaxValue
                : Vector3.Distance(player.Position, command.Position);
            var inInteractionRange = requiresInteractionRange &&
                                     IsInInteractionRange(command, interactionRangeBaseId,
                                         pathfinding ? null : "move completed", moveFinished);
            outcome.Complete = requiresInteractionRange
                ? inInteractionRange && !pathfinding
                : moveFinished && distance <= 1.5f && !IsGroundExit();

            var flightApproach = requiresInteractionRange && groundMovement == 2 && !useDiveMovement;
            if (!outcome.Complete && moveFinished && (!moveObserved || flightApproach) &&
                DateTime.UtcNow - commandLastAttempt < MoveStartupGrace)
                return;

            if (inInteractionRange && moving)
                localNavigation.StopMovement();

            var moveStalled = !outcome.Complete && watchMoveProgress && player is not null &&
                              HasMoveStalled(player.Position, groundMove);
            if (moveStalled)
            {
                if (groundMove && TryJumpAfterGroundStall(player?.Position))
                    return;
                localNavigation.StopMovement();
                moveFinished = true;
            }

            var nearFlightEndpoint = groundMovement == 2 && !useDiveMovement &&
                                     !Svc.Condition[ConditionFlag.Swimming] && player is not null &&
                                     Vector3.DistanceSquared(player.Position, moveDestination) <= 9f;
            if (!outcome.Complete && moveFinished && requiresInteractionRange &&
                (nearFlightEndpoint || !Svc.Condition[ConditionFlag.InFlight]) && !IsGroundedForInteraction())
            {
                var now = DateTime.UtcNow;
                if (interactionGroundingStarted == default)
                    interactionGroundingStarted = now;
                if (WalkingPathValidation.IsWithinInteractionGroundingGrace(now - interactionGroundingStarted))
                    return;
            }
            else
            {
                interactionGroundingStarted = default;
            }

            if (!outcome.Complete && moveFinished && terminalApproach && requiresInteractionRange &&
                !moveStalled && player is not null && IsGroundedForInteraction() &&
                GetTerminalInteractionTarget() is null)
            {
                var first = targetWaitStarted == default;
                if (WalkingPathValidation.WaitForInteractionTarget(DateTime.UtcNow, ref targetWaitStarted,
                    Vector3.DistanceSquared(player.Position, moveDestination)))
                {
                    if (first) RecordRouteActivity("Waiting for interaction target", $"Base ID {interactionRangeBaseId}");
                    return;
                }
                if (targetWaitStarted != default)
                {
                    outcome.Failed = true;
                    outcome.FailureCode = "TargetNotLoaded";
                    outcome.FailureReason = $"Reached the approach, but target {interactionRangeBaseId} was missing or untargetable after 5 seconds.";
                    return;
                }
            }

            if (!outcome.Complete && moveFinished && requiresInteractionRange &&
                player is not null && IsReadyForMovement())
            {
                var groundedAfterFlight = !useDiveMovement && groundMovement == 2 &&
                    !Svc.Condition[ConditionFlag.Swimming] && IsGroundedForInteraction();
                if (groundedAfterFlight && (nearFlightEndpoint || moveStalled &&
                    Vector3.DistanceSquared(player.Position, moveDestination) <= 6f * 6f))
                {
                    activeCommand = command.WithGroundMovement(0);
                    commandIssued = false;
                    commandStarted = DateTime.UtcNow;
                    commandLastAttempt = default;
                    triedLiveApproach = false;
                    triedPlannedApproach = false;
                    Svc.Log.Information("MappingTheRealm landed at {Position} near object {BaseId}; continuing on the ground",
                        player.Position, interactionRangeBaseId);
                    RecordRouteActivity("Landed near interaction target", $"Object {interactionRangeBaseId} at {player.Position}");
                    return;
                }
                if (!npcFlight && (TrySubmitLiveApproach(command, interactionRangeBaseId, groundMovement) ||
                    ((!terminalApproach || groundMovement != 2) && !moveCorrectedRange &&
                     TryCorrectInteractionRange(command, interactionRangeBaseId, player.Position)) ||
                    (terminalApproach && groundMovement != 2 && GetTerminalInteractionTarget() is { } liveTarget &&
                     TrySubmitNearbyApproach(liveTarget, groundMovement, player.Position)) ||
                    TrySubmitPlannedApproach(command.Position, groundMovement)))
                    return;
            }

            if (!outcome.Complete && moveFinished &&
                requiresInteractionRange && !npcFlight && commandPhase == 0 &&
                command.FallbackPosition is { } fallback)
            {
                var primaryFailure = DescribeMoveEnd(command, player?.Position, interactionRangeBaseId);
                commandPhase = 1;
                commandStarted = DateTime.UtcNow;
                commandIssued = TrySubmitMove(fallback, groundMovement, fallback: true);
                Svc.Log.Debug("MappingTheRealm interaction move before fallback: {Reason}", primaryFailure);
                outcome.Failed = !commandIssued;
                if (outcome.Failed)
                    outcome.FailureReason = $"{primaryFailure} local navigation rejected the fallback move to {fallback}.";
                return;
            }

            outcome.Failed = !outcome.Complete && moveFinished;
            if (followingExit.HasValue)
            {
                if (!outcome.Failed)
                    exitMoveStoppedAt = default;
                else
                {
                    var now = DateTime.UtcNow;
                    if (exitMoveStoppedAt == default) exitMoveStoppedAt = now;
                    outcome.Failed = now - exitMoveStoppedAt >= TimeSpan.FromSeconds(3);
                }
            }
            if (outcome.Failed)
            {
                outcome.FailureReason = DescribeMoveEnd(command, player?.Position,
                    requiresInteractionRange ? interactionRangeBaseId : null);
                var next = CurrentRouteStepIndex + 1;
                if ((command.Flags & DestinationTypeMask) == (uint)NodeType.Warp &&
                    next < CurrentRouteSteps.Length && player is not null)
                {
                    if (command.ShouldReplanWarpApproach(CurrentRouteSteps[0].FromTerritoryId, currentTerritory, moveObserved))
                        outcome.ReplanFromLiveOrigin = true;
                    else
                        outcome.UnavailableWarp = GetUnavailableWarp(CurrentRouteSteps[next], command.PrimaryId, player.Position);
                }
                if (moveStalled)
                    outcome.FailureReason = (groundMovement == 2 ? "Flight" : "Ground movement") +
                                    " made no movement progress. " + outcome.FailureReason;
                if (terminalApproach && groundMovement == 2 && !useDiveMovement &&
                    !IsGroundedForInteraction() && GetTerminalInteractionTarget() is not null)
                    outcome.FailureReason += " No landable position within interaction range was reached.";
                if (followingExit is { } pendingExit)
                {
                    if (IsGroundExit())
                        outcome.UnavailableWarp = exitId;
                    outcome.FailureReason += $" The exit did not trigger a transition to {TerritoryLabels.ForLog(pendingExit.ToTerritoryId)}.";
                }
            }
        }
    }

    private bool HasMoveStalled(Vector3 position, bool groundMove)
    {
        var now = DateTime.UtcNow;
        var delta = position - moveProgressPosition;
        if (groundMove) delta.Y = 0f;
        if (delta.LengthSquared() >= 0.5f * 0.5f)
        {
            moveProgressPosition = position;
            moveProgressAt = now;
        }
        return now - moveProgressAt >= TimeSpan.FromSeconds(5);
    }

    private bool TryJumpAfterGroundStall(Vector3? position)
    {
        if (!movementConfiguration.PlansJumps || triedGroundStallJump || !IsLocalPlayerGrounded())
            return false;

        triedGroundStallJump = true;
        moveProgressAt = DateTime.UtcNow;
        var jumped = Navigation.Movement.MotionDriver.UseAction(JumpActionId);
        Svc.Log.Information("MappingTheRealm tried a jump after ground movement stalled at {Position}, accepted={Accepted}",
            position, jumped);
        return true;
    }

    private bool TryFinishMounting(out string? walkReason)
    {
        walkReason = null;
        if (Svc.Condition[ConditionFlag.Mounted])
            return true;
        if (!AddonHelper.IsScreenReady())
            return false;
        if (mountDenied || !CanMountHere())
        {
            walkReason = "mounting is unavailable";
            return false;
        }

        var now = DateTime.UtcNow;
        if (commandLastAttempt == default)
            commandStarted = now;

        if (now - commandStarted >= TimeSpan.FromSeconds(10))
            walkReason = "the mount did not arrive within 10 seconds";
        else if (now - commandLastAttempt >= TimeSpan.FromSeconds(2) &&
                 !Svc.Condition[ConditionFlag.MountOrOrnamentTransition])
        {
            commandLastAttempt = now;
            Mount(mountId, useMountRoulette);
        }

        return false;
    }

    private static bool CanMountHere() => TravelPlayer.TerritoryAllowsMounts && MountAccess.IsRidingUnlocked() &&
                                          !MountAccess.ReadMapRestrictions().MountsDisabled;
}
