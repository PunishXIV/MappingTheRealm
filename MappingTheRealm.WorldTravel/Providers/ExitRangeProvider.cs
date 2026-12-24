using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal class ExitRangeProvider(MappingNavigator navigator) : IMovementProvider
{
    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        foreach (var territory in navigator.GetTerritories().Values)
        {
            foreach (var (exitId, exit) in territory.ExitRanges)
            {
                yield return new TerritoryNode
                {
                    TerritoryId = territory.Id,
                    Position = exit.Position,
                    Type = NodeType.ExitRange,
                    MetadataId = exitId
                };
                yield return new TerritoryNode
                {
                    TerritoryId = exit.PopRange!.Location!.TerritoryId,
                    Position = exit.PopRange.Location.Position3D,
                    Type = NodeType.PopRange,
                    MetadataId = exit.PopRange.Id
                };
            }
        }
    }
}
