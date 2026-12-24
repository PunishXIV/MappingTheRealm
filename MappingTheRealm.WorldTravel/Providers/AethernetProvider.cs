using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal class AethernetProvider(MappingNavigator navigator) : IMovementProvider
{
    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        foreach (var aetheryte in navigator.GetAethernet().Values)
        {
            if (!aetheryte.TargetOnly)
            {
                yield return new TerritoryNode
                {
                    TerritoryId = aetheryte.Location.TerritoryId,
                    Position = aetheryte.Location.Position3D,
                    DistancedPosition = aetheryte is { IsAetheryte: true, PopRange: not null }
                        ? aetheryte.PopRange.Location!.Position3D
                        : null,
                    MetadataId = aetheryte.IsHousingAethernet ? aetheryte.DataId : aetheryte.Id,
                    Type = NodeType.Aethernet
                };
            }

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
