using MappingTheRealm.WorldTravel.Enums;

namespace MappingTheRealm.WorldTravel.Models;

internal enum GroundMovementMode
{
    Foot,
    GroundMount,
    Flight,
    Sprint,
}

internal class PathStep
{
    public float Cost;
    public ulong GilCost;
    public TerritoryNode From;
    public Func<bool>? IsAvailable;
    public string MetadataId = string.Empty;
    public TravelMode Mode;
    internal byte TeleportSubIndex;
    public GroundMovementMode GroundMovement;
    public NodeType DestinationType;
    public TerritoryNode To;
    public TerritoryNode? DistancedTo;
    internal int StartProbeNodeId = -1;
    internal int GoalProbeNodeId = -1;
    internal bool LandBeforeMove;
    internal bool DismountBeforeMove;
    internal bool RideAround;
    internal bool AllowRemoteWalk = true;

    public override string ToString() =>
        $"{From.TerritoryId} {From.Position} -> {To.TerritoryId} {To.Position} | Mode: {Mode} | Cost: {Cost} | Meta: {MetadataId}";
}
