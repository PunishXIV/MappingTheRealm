namespace MappingTheRealm.WorldTravel.Models;

internal readonly record struct EventPathMoveRoute(
    uint Id, uint NpcId, uint RequiredQuestId, float Speed, float RideDistance, bool EstimatedDistance,
    TerritoryNode Source, TerritoryNode Destination);
