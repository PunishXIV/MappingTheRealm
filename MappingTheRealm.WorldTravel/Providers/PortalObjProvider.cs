using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal class PortalObjProvider(MappingNavigator navigator) : IMovementProvider
{
    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        foreach (var portal in navigator.GetPortalObjs().Values)
        {
            foreach (var srcLoc in portal.Location)
            {
                yield return new TerritoryNode
                {
                    TerritoryId = srcLoc.TerritoryId,
                    Position = srcLoc.Position3D,
                    Type = NodeType.Portal,
                    MetadataId = portal.Id
                };
            }

            foreach (var destLoc in portal.DestLocations)
            {
                yield return new TerritoryNode
                {
                    TerritoryId = destLoc.TerritoryId,
                    Position = destLoc.Position3D,
                    Type = NodeType.PopRange,
                    MetadataId = portal.Id
                };
            }
        }
    }
}
