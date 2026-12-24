namespace MappingTheRealm.WorldTravel.Models;

internal readonly record struct MoonTravelRoute(
    TerritoryNode Source,
    TerritoryNode Destination,
    uint NpcId,
    uint PlanetId);
