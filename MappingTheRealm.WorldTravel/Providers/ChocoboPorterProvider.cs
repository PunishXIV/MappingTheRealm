using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal class ChocoboPorterProvider(MappingNavigator navigator) : IMovementProvider
{
    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        foreach (var porter in navigator.GetChocoboPorters().Values)
        {
            if (porter.Location.Count == 0) continue;
            yield return new TerritoryNode
            {
                TerritoryId = porter.Location[0].TerritoryId,
                Position = porter.Location[0].Position3D,
                DistancedPosition = porter.Location[0].PositionInFront(3f),
                Type = NodeType.ChocoboPorter,
                MetadataId = porter.Id,
            };
        }
    }
}
