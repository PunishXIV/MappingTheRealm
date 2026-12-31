using System;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.Ipc;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    internal MappingConfiguration ReplayDefaults(ReplayRequest? request)
    {
        if (request?.Effective is { } recorded) return recorded;
        var defaults = Resolve(UiOwner, null);
        return request == null ? defaults : defaults with
        {
            MinimumTeleportDistance = request.MinimumTeleportDistance ?? defaults.MinimumTeleportDistance,
            MaxWalkDistance = request.MaxWalkDistance ?? defaults.MaxWalkDistance
        };
    }

    internal Task ReproduceAsync(ReplayRequest request, MovementOptions options, bool recorded)
    {
        if (!request.Supported || request.Destination is not { } d)
            throw new InvalidOperationException("This recording has no reproducible destination.");

        var zone = d.Territory;
        var point = d.Position.GetValueOrDefault();
        var ward = d.Ward.GetValueOrDefault();
        var plot = d.Plot.GetValueOrDefault();
        var range = MovementOptions.ResolveInteractionRange(options, d.Range);
        var config = recorded ? ReplayDefaults(request) : null;
        options = options with { Profile = config != null ? "Current settings" : null, QueueIfBusy = false, ReplaceOwnRoute = false };
        return RunRouteAsync(UiOwner, request.Method, $"T{zone} {d.Position} base ID {d.BaseId}, range {range}, radius {d.Radius}",
            Run, options, d, config);

        Task Run(RealmNavigator nav, CancellationToken token) => request.Method switch
        {
            "Travel" when d.Ward != null => d.Position.HasValue ? nav.PathToHousingAsync(zone, point, ward, token)
                : nav.PathToHousingWardAsync(zone, ward, token),
            "Travel" when !d.Position.HasValue => nav.PathToTerritoryAsync(zone, token),
            "Travel" or "PathTo" => nav.PathToAsync(zone, point, token, options.MaxGroundSnapDistance ?? 0),
            "PathToAllowPartial" => nav.PathToAllowPartialAsync(zone, point, token),
            "PathToTerritory" => nav.PathToTerritoryAsync(zone, token),
            "Travel to map flag" => nav.PathToMapFlagAsync(zone, point, d.Ward, token),
            "PathToArea" => nav.PathToAreaAsync(zone, point, d.Radius!.Value, d.IncludeHeight ?? true, token, options.LandAndDismount == true),
            "Travel to place" when d.Ward != null => nav.PathToHousingAsync(zone, point, ward, token, d.BaseId),
            "Travel to place" or "PathToInteractable" or "Approach interactable" => nav.PathToInteractableAsync(zone, point, d.BaseId, token, range),
            "PathToInteractableById" => nav.PathToInteractableAsync(zone, d.BaseId, token, range),
            "PathToAnyInteractable" => nav.PathToAnyInteractableAsync(zone, point, d.Ids!, token, range),
            "PathToEnpc" => nav.PathToEnpcAsync(d.BaseId, token, range),
            "PathToNearestMender" => nav.PathToNearestMenderAsync(token, range),
            "PathToNearestInteractable" => nav.PathToNearestActorAsync(d.Ids!, ActorSearch.Interactable, token, range),
            "PathToNearestEnpc" => nav.PathToNearestActorAsync(d.Ids!, ActorSearch.Enpc, token, range),
            "PathToNearestEobj" => nav.PathToNearestActorAsync(d.Ids!, ActorSearch.Eobj, token, range),
            "Travel to discovery" or "Visit sightseeing vista" => d.BaseId == 0 ? nav.PathToVistaAsync(zone, point, d.Radius!.Value, token)
                : nav.PathToInteractableAsync(zone, point, d.BaseId, token),
            "PathToHousing" => nav.PathToHousingAsync(zone, point, ward, token),
            "PathToHousingInteractable" => nav.PathToHousingInteractableAsync(zone, point, d.BaseId, ward, token, range),
            "PathToHousingPlot" when options.EnterHouse == true => nav.EnterHousingAsync(zone, ward, plot, -1, token),
            "Travel to plot" or "PathToHousingPlot" => nav.PathToHousingPlotAsync(zone, ward, plot, token),
            "PathToApartment" => nav.EnterHousingAsync(zone, ward, d.Subdivision ? 62 : 61, d.Room!.Value, token),
            "MoveTo" or "MoveAlongPath" => localNavigation.FollowAsync(zone, request.Method == "MoveTo" ? [point] : d.Points!,
                d.Fly!.Value, request.Method == "MoveTo", token),
            _ => throw new InvalidOperationException("Unsupported replay method.")
        };
    }
}
