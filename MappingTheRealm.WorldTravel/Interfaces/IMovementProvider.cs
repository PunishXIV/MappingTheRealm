using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Interfaces;

internal interface IMovementProvider
{
    IEnumerable<TerritoryNode> GetAnchorNodes();
}
