using System.Globalization;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using CoreTravelMode = MappingTheRealm.WorldTravel.Enums.TravelMode;

namespace MappingTheRealm.WorldTravel;

internal sealed class CoreRouteExecution
{
    private static readonly int GroundMovementShift = 16;
    private List<PathStep> steps = [];
    private int index;
    private bool awaitingCompletion;
    private bool failed;
    internal List<PathStep> Steps => steps;
    internal int StepIndex => index;

    internal bool Begin(List<PathStep> route)
    {
        steps = route;
        index = 0;
        awaitingCompletion = false;
        failed = route.Count == 0;
        return !failed;
    }

    internal void BeginCompleted()
    {
        steps = [];
        index = 0;
        awaitingCompletion = false;
        failed = false;
    }

    internal void Cancel()
    {
        steps = [];
        index = 0;
        awaitingCompletion = false;
        failed = false;
    }

    internal MappingCommand Next()
    {
        if (failed)
            return new(MappingCommandType.Failed);
        if (index >= steps.Count)
            return new(MappingCommandType.Completed);
        if (awaitingCompletion)
            return new(MappingCommandType.None);

        var following = index + 1 < steps.Count ? steps[index + 1] : null;
        var command = Convert(steps[index], following);
        if (command.Type == MappingCommandType.Failed)
            failed = true;
        else
            awaitingCompletion = true;
        return command;
    }

    internal void Complete(bool success)
    {
        if (!awaitingCompletion)
            return;
        awaitingCompletion = false;
        if (!success)
            failed = true;
        else
            index++;
    }

    private static MappingCommand Convert(PathStep step, PathStep? following)
    {
        if (step.Mode == CoreTravelMode.Walk)
        {
            var destinationType = step.To.Type;
            var targetId = step.To.MetadataId;
            if (following?.Mode == CoreTravelMode.Warp && TryThree(following.MetadataId, out _, out var warpOwner, out _))
            {
                destinationType = NodeType.Warp;
                targetId = warpOwner;
            }
            return new(MappingCommandType.Move, step.To.Position, step.DistancedTo?.Position, targetId, 0, 0,
                step.From.TerritoryId, step.To.TerritoryId,
                (uint)destinationType | ((uint)step.GroundMovement << GroundMovementShift) |
                (step.LandBeforeMove ? MappingCommand.LandBeforeMoveFlag : 0) |
                (step.DismountBeforeMove ? MappingCommand.DismountBeforeMoveFlag : 0));
        }

        return step.Mode switch
        {
            CoreTravelMode.Teleport when TryOne(step.MetadataId, out var aetheryteId) =>
                new(MappingCommandType.Teleport, default, null, aetheryteId,
                    step.TeleportSubIndex, 0, step.From.TerritoryId, step.To.TerritoryId),
            CoreTravelMode.ExitRange => new(MappingCommandType.WaitForTerritory, default, null,
                step.To.MetadataId, 0, 0, step.From.TerritoryId, step.To.TerritoryId),
            CoreTravelMode.Aethernet when TryThree(step.MetadataId, out var sourceId, out var targetId, out var sourceType) =>
                new(MappingCommandType.UseAethernet, step.To.Position, null, sourceId, targetId, 0,
                    step.From.TerritoryId, step.To.TerritoryId, sourceType switch
                    {
                        "aetheryte" => 1u,
                        "wks" => 2u,
                        "housing" => 4u,
                        "occult" => 8u,
                        "firmament" => 16u,
                        "bozja" => 32u,
                        "eureka" => 64u,
                        _ => 0u,
                    }),
            CoreTravelMode.Warp when TryThree(step.MetadataId, out var warpId, out var ownerId, out var ownerType) =>
                new(MappingCommandType.UseWarp, step.To.Position,
                    step.From.TerritoryId == step.To.TerritoryId ? step.From.Position : null,
                    warpId, ownerId, 0, step.From.TerritoryId, step.To.TerritoryId, ownerType == "obj" ? 1u : 0u),
            CoreTravelMode.ChocoboPorter when TryThreeIds(step.MetadataId, out var porterId, out var standId, out var targetStandId) =>
                new(MappingCommandType.UseChocoboPorter, step.To.Position, null, porterId,
                    standId, targetStandId, step.From.TerritoryId, step.To.TerritoryId),
            CoreTravelMode.Portal when TryOne(step.MetadataId, out var portalId) =>
                new(MappingCommandType.UsePortal, default, null, portalId,
                    0, 0, step.From.TerritoryId, step.To.TerritoryId),
            CoreTravelMode.MoonTravel when TryTwo(step.MetadataId, out var moonNpcId, out var planetId) =>
                new(MappingCommandType.UseMoonTravel, default, null, moonNpcId,
                    planetId, 0, step.From.TerritoryId, step.To.TerritoryId),
            CoreTravelMode.EventPathMove when TryTwo(step.MetadataId, out var rideId, out var rideNpcId) =>
                new(MappingCommandType.UseEventPathMove, step.To.Position, step.From.Position,
                    rideNpcId, rideId, 0, step.From.TerritoryId, step.To.TerritoryId),
            CoreTravelMode.Return when TryOne(step.MetadataId, out var returnAction) =>
                new(MappingCommandType.UseReturn, step.To.Position, null, returnAction,
                    0, 0, step.From.TerritoryId, step.To.TerritoryId),
            _ => new(MappingCommandType.Failed),
        };
    }

    private static bool TryOne(string text, out uint value) =>
        uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value);

    private static bool TryThree(string text, out uint first, out uint second, out string third)
    {
        var parts = text.Split(':', 3);
        first = 0;
        second = 0;
        third = parts.Length == 3 ? parts[2] : string.Empty;
        return parts.Length == 3 && TryOne(parts[0], out first) && TryOne(parts[1], out second);
    }

    private static bool TryThreeIds(string text, out uint first, out uint second, out uint third)
    {
        var parts = text.Split(':', 3);
        first = second = third = 0;
        return parts.Length == 3 && TryOne(parts[0], out first) && TryOne(parts[1], out second) &&
               TryOne(parts[2], out third);
    }

    private static bool TryTwo(string text, out uint first, out uint second)
    {
        var parts = text.Split(':', 2);
        first = 0;
        second = 0;
        return parts.Length == 2 && TryOne(parts[0], out first) && TryOne(parts[1], out second);
    }
}
