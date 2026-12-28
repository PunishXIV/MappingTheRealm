using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal const uint OccultReturnAction = 41343;
    internal const uint StellarReturnAction = 42149;

    internal (uint ActionId, TerritoryNode Arrival)? GetReturn(uint territory)
    {
        if (Warps.TryGetValue(OccultCrescentWarpPrefix | territory, out var entry) && entry.PopRange?.Location is { } camp)
            return (OccultReturnAction, new TerritoryNode { TerritoryId = territory, Position = camp.Position3D, Type = NodeType.PopRange });
        foreach (var route in MovementProviders.OfType<MoonTravelProvider>().SelectMany(provider => provider.Routes))
            if (route.Destination.TerritoryId == territory)
                return (StellarReturnAction, route.Destination);
        return null;
    }
}
