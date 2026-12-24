using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal sealed class MoonTravelProvider : IMovementProvider
{
    internal IReadOnlyList<MoonTravelRoute> Routes { get; }

    internal MoonTravelProvider(MappingNavigator navigator)
    {
        Routes = navigator.BuildMoonTravelRoutes();
    }

    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        var anchors = new List<TerritoryNode>(Routes.Count * 2);
        foreach (var route in Routes)
        {
            anchors.Add(route.Source);
            anchors.Add(route.Destination);
        }
        return anchors;
    }
}
