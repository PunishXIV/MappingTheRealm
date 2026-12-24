using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal class AetheryteProvider(MappingNavigator navigator) : IMovementProvider
{
    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        foreach (var aetheryte in navigator.GetMainAetherytes().Values)
        {
            if (!aetheryte.IsAetheryte) continue;

            yield return new TerritoryNode
            {
                TerritoryId = aetheryte.Location.TerritoryId,
                Position = aetheryte.Location.Position3D,
                DistancedPosition = aetheryte.PopRange?.Location?.Position3D,
                Type = NodeType.Aetheryte,
                MetadataId = aetheryte.Id
            };

            yield return new TerritoryNode
            {
                TerritoryId = aetheryte.PopRange!.Location!.TerritoryId,
                Position = aetheryte.PopRange!.Location!.Position3D,
                MetadataId = aetheryte.PopRange.Id,
                Type = NodeType.PopRange
            };
        }
    }
}
