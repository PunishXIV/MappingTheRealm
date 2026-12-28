using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    internal async Task<bool> VisitVistaAsync(Navigation.DiscoveryDestination vista, CancellationToken token, Func<bool>? canRecord)
    {
        if (vista.EmoteId == 0 || vista.ObjectId != 0)
            throw new InvalidOperationException("No sightseeing emote is defined for this destination.");
        if (!await PathToVistaAsync(vista.Territory, vista.Position, vista.Radius, token, landForEmote: true).ConfigureAwait(false))
            return false;

        await LandAndDismountAsync(vista.Territory, vista.Name, token, vista).ConfigureAwait(false);
        RecordRouteActivity("Preparing sightseeing emote", vista.Emote);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            var result = await Svc.Framework.RunOnFrameworkThread(TryPerform).WaitAsync(token).ConfigureAwait(false);
            if (result.HasValue) return result.Value;
            if (DateTime.UtcNow >= deadline)
                throw new InvalidOperationException($"Arrived, but {vista.Emote} was unavailable.");
            await Task.Delay(100, token).ConfigureAwait(false);
        }

        unsafe bool? TryPerform()
        {
            token.ThrowIfCancellationRequested();
            if (Svc.ClientState.TerritoryType != vista.Territory || Svc.Objects.LocalPlayer is not { } player ||
                !AreaGroundSearch.InRange(player.Position, vista.Position, vista.Radius, includeHeight: true))
                return false;
            if (!IsReadyForMovement(requireNavmesh: false) || (!Svc.Condition[ConditionFlag.Diving] && !IsGroundedForInteraction()) || TravelPlayer.IsMoving ||
                Svc.Condition.Any(ConditionFlag.Mounted, ConditionFlag.MountOrOrnamentTransition))
                return null;
            if (canRecord?.Invoke() == false) return false;
            var manager = EmoteManager.Instance();
            if (manager == null || !manager->CanExecuteEmote(vista.EmoteId)) return null;
            if (!manager->ExecuteEmote(vista.EmoteId))
                throw new InvalidOperationException($"The game rejected {vista.Emote} at {vista.Name}.");
            RecordRouteActivity("Performed sightseeing emote", vista.Emote);
            return true;
        }
    }


    internal async Task<bool> TryApproachFishingStandAsync(uint territory, Vector3 position, CancellationToken token)
    {
        try
        {
            await PathToAsync(territory, position, token).ConfigureAwait(false);
        }
        catch (RouteNotFoundException)
        {
            return false;
        }

        RecordRouteActivity("Preparing to walk to fishing stand");
        await LandAndDismountAsync(territory, "the fishing stand", token).ConfigureAwait(false);
        return true;
    }

    private sealed class LandingFailedException(string message) : InvalidOperationException(message);

    private async Task LandAndDismountAsync(uint territory, string destination, CancellationToken token,
        Navigation.DiscoveryDestination? vista = null)
    {
        var started = DateTime.UtcNow;
        var lastDismount = DateTime.MinValue;
        try
        {
            while (!await Svc.Framework.RunOnFrameworkThread(() =>
                   {
                       token.ThrowIfCancellationRequested();
                       var diving = vista != null && Svc.Objects.LocalPlayer is { } player &&
                           AreaGroundSearch.AtDiveVista(player.Position, vista.Position, vista.Radius, Svc.Condition[ConditionFlag.Diving]);
                       if (Svc.ClientState.TerritoryType != territory ||
                           !diving && Svc.Condition.Any(ConditionFlag.Swimming, ConditionFlag.Diving))
                           throw new InvalidOperationException($"The approach ended outside the walkable area at {destination}.");
                       if (!diving && !PrepareGroundRoute(out var failure))
                       {
                           if (failure != null) throw new LandingFailedException(failure);
                           return false;
                       }
                       if (Svc.Condition[ConditionFlag.MountOrOrnamentTransition] || !IsReadyForMovement())
                           return false;
                       if (!Svc.Condition[ConditionFlag.Mounted])
                           return true;

                       var now = DateTime.UtcNow;
                       if (now - lastDismount >= TimeSpan.FromSeconds(1))
                       {
                           if (lastDismount == DateTime.MinValue)
                               RecordRouteActivity($"Dismounting at {destination}");
                           lastDismount = now;
                           Dismount();
                       }
                       return false;
                   }).WaitAsync(token).ConfigureAwait(false))
            {
                if (DateTime.UtcNow - started >= TimeSpan.FromSeconds(20))
                    throw new InvalidOperationException($"The character did not land and dismount at {destination}.");
                await Task.Delay(50, token).ConfigureAwait(false);
            }
        }
        finally
        {
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                StopInteractionLanding();
                interactionLandingHandoff = default;
            }).ConfigureAwait(false);
        }
    }

    private bool PrepareGroundRoute(out string? failure)
    {
        failure = null;
        if (IsGroundedForInteraction())
        {
            StopInteractionLanding();
            interactionLandingHandoff = default;
            return true;
        }

        var now = DateTime.UtcNow;
        if (interactionLandingHandoff == default)
            interactionLandingHandoff = now;
        if (now - interactionLandingHandoff >= TimeSpan.FromSeconds(10))
            failure = "The character did not land before the ground-only move.";
        else if (interactionLandingStarted != default)
        {
            if (Svc.Condition[ConditionFlag.Swimming] || Svc.Objects.LocalPlayer is not { } descending ||
                !WalkingPathValidation.StaysOverInteractionFloor(descending.Position, interactionLandingFloor) &&
                WalkingPathValidation.CheckBelowFloor(descending.Position, interactionLandingFloor, now - interactionLandingStarted)
                    != WalkingPathValidation.BelowFloorAction.Wait)
                failure = "The character left the verified landing area before the ground-only move.";
            else if (Svc.Condition[ConditionFlag.InFlight] && IsReadyForMovement() &&
                     now - interactionDescentAttemptAt >= TimeSpan.FromMilliseconds(200))
            {
                interactionDescentAttemptAt = now;
                interactionDescent.TryStart(out _);
            }
        }
        else if (now - interactionLandingHandoff >= TimeSpan.FromMilliseconds(150) &&
                 now - interactionDescentAttemptAt >= TimeSpan.FromMilliseconds(200) &&
                 Svc.Condition[ConditionFlag.InFlight] && IsReadyForMovement() &&
                 !localNavigation.IsPathRunning && !localNavigation.IsSimplePathfindInProgress &&
                 Svc.Objects.LocalPlayer is { } player)
        {
            if ((FindFloorUnder(player.Position + Vector3.UnitY * 0.25f) ??
                 localNavigation.FindNearbyGround(player.Position, 0.25f, WalkingPathValidation.InteractionDescentHeight)) is not { } floor ||
                !WalkingPathValidation.StaysOverInteractionFloor(player.Position, floor))
            {
                failure = "Land before continuing this ground-only route.";
                return false;
            }

            interactionDescentAttemptAt = now;
            var result = interactionDescent.TryStart(out var previousMode);
            if (result is InteractionDescent.StartResult.Started or InteractionDescent.StartResult.AlreadyDescending)
            {
                interactionLandingStarted = now;
                interactionLandingFloor = floor;
                RecordRouteActivity("Landing", $"Verified ground at {floor}");
                Svc.Log.Debug("MappingTheRealm started landing before a ground-only move at {Position}, controller mode {PreviousMode} -> {Mode}",
                    player.Position, previousMode, interactionDescent.ControllerMode);
            }
            else if (result == InteractionDescent.StartResult.BindingsUnavailable)
                failure = "The game descent controller was unavailable for the ground-only route.";
        }

        return false;
    }

    private void StopInteractionLanding()
    {
        if (interactionLandingStarted == default)
            return;
        interactionLandingStarted = default;
        interactionDescent.Stop();
    }
}
