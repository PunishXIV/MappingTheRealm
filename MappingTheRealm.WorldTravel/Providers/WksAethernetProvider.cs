using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal sealed class WksAethernetProvider(MappingNavigator navigator) : IMovementProvider
{
    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        foreach (var aetheryte in navigator.GetWksAetherytes().Values)
        foreach (var instance in aetheryte.Instances)
            yield return new TerritoryNode
            {
                TerritoryId = aetheryte.TerritoryId,
                Position = instance.Location.Position3D,
                DistancedPosition = instance.Location.PositionInFront(3f),
                Type = NodeType.WksAethernet,
                MetadataId = instance.BaseId,
            };
    }
}
