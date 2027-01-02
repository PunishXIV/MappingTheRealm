using System.Numerics;

namespace MappingTheRealm;

internal enum MappingCommandType
{
    None,
    Move,
    Teleport,
    WaitForTerritory,
    UseAethernet,
    UseWarp,
    UseChocoboPorter,
    UsePortal,
    UseMoonTravel,
    UseEventPathMove,
    UseReturn,
    Completed,
    Failed,
}

internal readonly record struct MappingCommand(
    MappingCommandType Type,
    Vector3 Position = default,
    Vector3? FallbackPosition = null,
    uint PrimaryId = 0,
    uint SecondaryId = 0,
    uint TertiaryId = 0,
    uint FromTerritoryId = 0,
    uint TargetTerritoryId = 0,
    uint Flags = 0)
{
    private const int GroundMovementShift = 16;
    private const uint GroundMovementMask = 0x3;
    internal const uint LandBeforeMoveFlag = 1u << 18;
    internal const uint DismountBeforeMoveFlag = 1u << 19;

    internal uint GroundMovement => (Flags >> GroundMovementShift) & GroundMovementMask;
    internal bool LandBeforeMove => (Flags & LandBeforeMoveFlag) != 0;
    internal bool DismountBeforeMove => (Flags & DismountBeforeMoveFlag) != 0;
    internal bool IsGroundApproach(Vector3? approach) =>
        Type == MappingCommandType.Move && GroundMovement != 2 && approach == Position;
    internal MappingCommand WithGroundMovement(uint movement) => this with
    {
        Flags = (Flags & ~(GroundMovementMask << GroundMovementShift)) |
                ((movement & GroundMovementMask) << GroundMovementShift),
    };

    internal bool ReachedDestinationBeforeMoveFinished(uint currentTerritory, uint destinationTerritory) =>
        Type == MappingCommandType.Move && destinationTerritory != 0 &&
        currentTerritory == destinationTerritory && TargetTerritoryId != destinationTerritory;

    internal bool ShouldReplanArrivalWalk(uint planOrigin, uint currentTerritory, uint destinationTerritory,
        bool isFinalStep) =>
        Type == MappingCommandType.Move && isFinalStep && destinationTerritory != 0 &&
        planOrigin != destinationTerritory && currentTerritory == destinationTerritory &&
        FromTerritoryId == destinationTerritory && TargetTerritoryId == destinationTerritory;

    internal bool ShouldReplanWarpApproach(uint planOrigin, uint currentTerritory, bool movementObserved) =>
        Type == MappingCommandType.Move && !movementObserved && PrimaryId != 0 &&
        (Flags & 0xFFFF) == (uint)WorldTravel.Enums.NodeType.Warp &&
        planOrigin != 0 && planOrigin != currentTerritory &&
        FromTerritoryId == currentTerritory && TargetTerritoryId == currentTerritory;

    internal static string? InstanceContentEntryError(string placeName, int level, int role, int itemLevel, int requiredLevel, int requiredItemLevel)
    {
        if (role <= 0 || level < requiredLevel)
            return $"Entering {placeName} requires a level {requiredLevel} Disciple of War or Magic.";
        if (itemLevel > 0 && itemLevel < requiredItemLevel)
            return $"Entering {placeName} requires item level {requiredItemLevel}. Your current item level is {itemLevel}.";
        return null;
    }

    internal static bool HasScriptedRideDeparted(Vector3 interactionOrigin, Vector3 playerPosition) =>
        Vector3.DistanceSquared(interactionOrigin, playerPosition) > 25f;

    internal string ActionLabel => Type switch
    {
        MappingCommandType.Move => "Moving",
        MappingCommandType.Teleport => "Teleporting",
        MappingCommandType.WaitForTerritory => "Changing area",
        MappingCommandType.UseAethernet => "Using aethernet",
        MappingCommandType.UseWarp => "Using warp",
        MappingCommandType.UseChocoboPorter => "Using chocobo porter",
        MappingCommandType.UsePortal => "Using portal",
        MappingCommandType.UseMoonTravel => "Travelling to the moon",
        MappingCommandType.UseEventPathMove => "Taking scripted ride",
        MappingCommandType.UseReturn => "Returning to base",
        _ => $"Command {(int)Type}"
    };
}
