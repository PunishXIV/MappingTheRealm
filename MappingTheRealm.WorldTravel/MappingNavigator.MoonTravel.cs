using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal IReadOnlyList<MoonTravelRoute> BuildMoonTravelRoutes()
    {
        if (!_entrances.TryGetValue(CosmicExplorationScript, out var entrance) ||
            _gameData.GetExcelSheet<WKSTerritoryInfo>() is not { } territoryInfo)
            return [];

        var sources = entrance.Npcs.SelectMany(npc => npc.Location, (npc, location) => new TerritoryNode
        {
            TerritoryId = location.TerritoryId,
            Position = location.Position3D,
            Type = NodeType.MoonTravel,
            MetadataId = npc.Id,
        }).ToArray();

        var routes = new List<MoonTravelRoute>();
        foreach (var row in territoryInfo)
        {
            var territoryId = row.TerritoryType.RowId;
            var planetId = row.Unknown5;
            if (territoryId == 0 || planetId > 3 || row.MechaEventNpc.RowId == 0)
                continue;
            if (!ENpcs.TryGetValue(row.MechaEventNpc.RowId, out var centralNpc))
                continue;

            Location? destinationLocation = null;
            foreach (var location in centralNpc.Location)
            {
                if (location.TerritoryId != territoryId)
                    continue;
                destinationLocation = location;
                break;
            }
            if (destinationLocation is null)
                continue;

            var destination = new TerritoryNode
            {
                TerritoryId = territoryId,
                Position = destinationLocation.Position3D,
                Type = NodeType.PopRange,
                MetadataId = planetId,
            };
            foreach (var source in sources)
                if (source.TerritoryId != territoryId)
                    routes.Add(new MoonTravelRoute(source, destination, source.MetadataId, planetId));
        }

        return routes;
    }
}
