using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal sealed class EventPathMoveProvider(MappingNavigator navigator) : IMovementProvider
{
    internal IReadOnlyList<EventPathMoveRoute> Routes { get; } = navigator.BuildEventPathMoveRoutes();

    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        foreach (var route in Routes)
        {
            yield return route.Source;
            yield return route.Destination;
        }
    }
}
