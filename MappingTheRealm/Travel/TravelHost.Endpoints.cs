using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin;
using MappingTheRealm.Ipc;

using MovementPolicy = (bool UseMount, bool UseMountRoulette, uint MountId, bool UseFlight, bool UseSprint, uint MinMountDistance, uint MinRunDistance);
using Mender = (uint BaseId, string Name, uint TerritoryId, System.Numerics.Vector3 Position);
using PartialPathResult = (bool ReachedDestination, uint TerritoryId, System.Numerics.Vector3 Position);

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    private async Task<(uint TerritoryId, Vector3 Position)[]> GetLocationsAsync(string? caller, uint id, CancellationToken token)
    {
        System.ArgumentOutOfRangeException.ThrowIfZero(id);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        return await QueryAsync(caller, (nav, ct) => Task.FromResult(nav.TravelData.GetEnpcLocations(id)
            .Concat(nav.TravelData.GetEobjLocations(id)).Select(l => (l.TerritoryId, l.Position3D)).Distinct().ToArray()),
            request.Token, needsNavmesh: false);
    }

    private void BindEndpoints(IDalamudPluginInterface pluginInterface)
    {
        var version = pluginInterface.GetIpcProvider<int>("MappingTheRealm.ApiVersion");
        var isPathing = pluginInterface.GetIpcProvider<bool>("MappingTheRealm.IsPathing");
        var pathToTerritory = pluginInterface.GetIpcProvider<uint, MovementOptions?, Task>("MappingTheRealm.PathToTerritory");
        var pathTo = pluginInterface.GetIpcProvider<uint, Vector3, MovementOptions?, Task>("MappingTheRealm.PathTo");
        var pathToAllowPartial = pluginInterface.GetIpcProvider<uint, Vector3, MovementOptions?, Task<PartialPathResult>>("MappingTheRealm.PathToAllowPartial");
        var pathToArea = pluginInterface.GetIpcProvider<uint, Vector3, float, bool, MovementOptions?, Task>("MappingTheRealm.PathToArea");
        var getMovementPolicy = pluginInterface.GetIpcProvider<MovementPolicy>("MappingTheRealm.GetMovementPolicy");
        var pathToHousing = pluginInterface.GetIpcProvider<uint, Vector3, int, MovementOptions?, Task>("MappingTheRealm.PathToHousing");
        var apartment = pluginInterface.GetIpcProvider<uint, int, bool, int, MovementOptions?, Task>("MappingTheRealm.PathToApartment");
        var vesper = pluginInterface.GetIpcProvider<MovementOptions?, Task>("MappingTheRealm.TravelToVesperBay");
        var pathToHousingPlot = pluginInterface.GetIpcProvider<uint, int, int, MovementOptions?, Task>("MappingTheRealm.PathToHousingPlot");
        var pathToInteractable = pluginInterface.GetIpcProvider<uint, Vector3, uint, float, MovementOptions?, Task>("MappingTheRealm.PathToInteractable");
        var pathToInteractableById = pluginInterface.GetIpcProvider<uint, uint, float, MovementOptions?, Task>("MappingTheRealm.PathToInteractableById");
        var pathToAnyInteractable = pluginInterface.GetIpcProvider<uint, Vector3, uint[], MovementOptions?, Task>("MappingTheRealm.PathToAnyInteractable");
        var pathToHousingInteractable = pluginInterface.GetIpcProvider<uint, Vector3, uint, int, MovementOptions?, Task>("MappingTheRealm.PathToHousingInteractable");
        var pathToEnpc = pluginInterface.GetIpcProvider<uint, MovementOptions?, Task>("MappingTheRealm.PathToEnpc");
        var getMenders = pluginInterface.GetIpcProvider<CancellationToken, Task<Mender[]>>("MappingTheRealm.GetMenders");
        var pathToNearestMender = pluginInterface.GetIpcProvider<MovementOptions?, Task>("MappingTheRealm.PathToNearestMender");
        var visitWorld = pluginInterface.GetIpcProvider<uint, Task>("MappingTheRealm.VisitWorld");
        var canReach = pluginInterface.GetIpcProvider<uint, Vector3, CancellationToken, MovementOptions?, Task<bool>>("MappingTheRealm.CanReach");
        var followNpc = pluginInterface.GetIpcProvider<uint, float, float, Task>("MappingTheRealm.FollowNpc");
        var moveWithOptions = pluginInterface.GetIpcProvider<Vector3, bool, MovementOptions?, Task>("MappingTheRealm.MoveToWithOptions");
        var followObject = pluginInterface.GetIpcProvider<ulong, float, float, bool, MovementOptions?, Task>("MappingTheRealm.FollowObject");
        var locations = pluginInterface.GetIpcProvider<uint, CancellationToken, Task<(uint TerritoryId, Vector3 Position)[]>>("MappingTheRealm.GetObjectLocations");
        var lastFailure = pluginInterface.GetIpcProvider<(string Code, string Message, string Report)>("MappingTheRealm.GetLastRouteFailure");
        var stopAsync = pluginInterface.GetIpcProvider<Task>("MappingTheRealm.StopAsync");
        var stop = pluginInterface.GetIpcProvider<object>("MappingTheRealm.Stop");

        var findClosestDestination = pluginInterface.GetIpcProvider<(uint TerritoryId, Vector3 Position)[], CancellationToken, Task<int>>(
            "MappingTheRealm.FindClosestDestination");
        shutdown.PublishFunc(version, () => 1);
        var simulate = pluginInterface.GetIpcProvider<uint, Vector3, CancellationToken, Task<string>>("MappingTheRealm.SimulateRoute");
        shutdown.PublishFunc(simulate, (territory, point, token) => SimulateAsync(
            simulate.GetContext()?.SourcePlugin?.InternalName, territory, point, token));

        var routes = new ShutdownPlan();
        shutdown.Append(routes.Dispose);
        shutdown.PublishFunc(getMovementPolicy, () => (Settings.UseMount, Settings.UseMountRoulette, Settings.MountId,
            Settings.UseFlight, Settings.UseSprint, Settings.MinMountDistance, Settings.MinRunDistance));
        routes.PublishFunc(isPathing, () => IsPathing);
        routes.PublishFunc(pathToTerritory, (territory, options) => RunRouteAsync(pathToTerritory.GetContext()?.SourcePlugin?.InternalName,
            "PathToTerritory", TerritoryLabels.ForLog(territory),
            (nav, token) => nav.PathToTerritoryAsync(territory, token), options, new(territory)));
        routes.PublishFunc(pathTo, (territory, position, options) => RunRouteAsync(pathTo.GetContext()?.SourcePlugin?.InternalName,
            "PathTo", $"{TerritoryLabels.ForLog(territory)} {position}",
            (nav, token) => nav.PathToAsync(territory, position, token, options?.MaxGroundSnapDistance ?? 0), options, new(territory, position)));
        routes.PublishFunc(pathToAllowPartial, (territory, position, options) => RunRouteAsync<PartialPathResult>(
            pathToAllowPartial.GetContext()?.SourcePlugin?.InternalName, "PathToAllowPartial",
            $"{TerritoryLabels.ForLog(territory)} {position}", (nav, token) => nav.PathToAllowPartialAsync(territory, position, token), options, new(territory, position)));
        routes.PublishFunc(pathToArea, (territory, center, radius, includeHeight, options) => RunRouteAsync(pathToArea.GetContext()?.SourcePlugin?.InternalName,
            "PathToArea", $"{TerritoryLabels.ForLog(territory)} {center}, radius {radius}",
            (nav, token) => nav.PathToAreaAsync(territory, center, radius, includeHeight, token, options?.LandAndDismount == true), options, new(territory, center, Radius: radius, IncludeHeight: includeHeight)));
        shutdown.PublishFunc(pathToHousing, (territory, position, ward, options) => RunRouteAsync(pathToHousing.GetContext()?.SourcePlugin?.InternalName,
            "PathToHousing", $"{TerritoryLabels.ForLog(territory)} {position}, ward {ward}",
            (nav, token) => nav.PathToHousingAsync(territory, position, ward, token), options, new(territory, position, Ward: ward)));
        shutdown.PublishFunc(pathToHousingPlot, (territory, ward, plot, options) => RunRouteAsync(pathToHousingPlot.GetContext()?.SourcePlugin?.InternalName,
            "PathToHousingPlot", $"{TerritoryLabels.ForLog(territory)}, ward {ward}, plot {plot}",
            (nav, token) => options?.EnterHouse == true
                ? nav.EnterHousingAsync(territory, ward, plot, -1, token)
                : nav.PathToHousingPlotAsync(territory, ward, plot, token), options, new(territory, Ward: ward, Plot: plot)));
        routes.PublishFunc(apartment, (territory, ward, subdivision, room, options) => RunRouteAsync(
            apartment.GetContext()?.SourcePlugin?.InternalName, "PathToApartment",
            $"{TerritoryLabels.ForLog(territory)}, ward {ward}, subdivision {subdivision}, room {room}",
            (nav, token) => room < 0 ? throw new System.ArgumentOutOfRangeException(nameof(room)) :
                nav.EnterHousingAsync(territory, ward, subdivision ? 62 : 61, room, token), options, new(territory, Ward: ward, Room: room, Subdivision: subdivision)));
        routes.PublishFunc(vesper, options => RunRouteAsync(vesper.GetContext()?.SourcePlugin?.InternalName,
            "TravelToVesperBay", "Vesper Bay via ticket", (nav, token) => nav.TravelToVesperBayAsync(token), options));
        shutdown.PublishFunc(pathToInteractable, (territory, position, baseId, range, options) => RunRouteAsync(pathToInteractable.GetContext()?.SourcePlugin?.InternalName,
            "PathToInteractable", $"{TerritoryLabels.ForLog(territory)}, base ID {baseId}, position {InteractablePosition(position)}, range {MovementOptions.ResolveInteractionRange(options, range)}",
            (nav, token) => nav.PathToInteractableAsync(territory, position, baseId, token, MovementOptions.ResolveInteractionRange(options, range)), options, new(territory, position, baseId, range)));
        shutdown.PublishFunc(pathToInteractableById, (territory, baseId, range, options) => RunRouteAsync(pathToInteractableById.GetContext()?.SourcePlugin?.InternalName,
            "PathToInteractableById", $"{TerritoryLabels.ForLog(territory)}, base ID {baseId}, range {MovementOptions.ResolveInteractionRange(options, range)}",
            (nav, token) => nav.PathToInteractableAsync(territory, baseId, token, MovementOptions.ResolveInteractionRange(options, range)), options, new(territory, BaseId: baseId, Range: range)));
        shutdown.PublishFunc(pathToAnyInteractable, (territory, position, baseIds, options) => RunRouteAsync(pathToAnyInteractable.GetContext()?.SourcePlugin?.InternalName,
            "PathToAnyInteractable", $"{TerritoryLabels.ForLog(territory)} {position}, base IDs {FormatIds(baseIds)}",
            (nav, token) => nav.PathToAnyInteractableAsync(territory, position, baseIds, token, MovementOptions.ResolveInteractionRange(options)), options, new(territory, position, Ids: baseIds.ToArray())));
        shutdown.PublishFunc(pathToHousingInteractable, (territory, position, baseId, ward, options) => RunRouteAsync(pathToHousingInteractable.GetContext()?.SourcePlugin?.InternalName,
            "PathToHousingInteractable", $"{TerritoryLabels.ForLog(territory)}, base ID {baseId}, ward {ward}",
            (nav, token) => nav.PathToHousingInteractableAsync(territory, position, baseId, ward, token, MovementOptions.ResolveInteractionRange(options)), options, new(territory, position, baseId, Ward: ward)));
        shutdown.PublishFunc(pathToEnpc, (id, options) => RunRouteAsync(pathToEnpc.GetContext()?.SourcePlugin?.InternalName,
            "PathToEnpc", $"ENPC {id}",
            (nav, token) => nav.PathToEnpcAsync(id, token, MovementOptions.ResolveInteractionRange(options)), options, new(BaseId: id)));
        shutdown.PublishFunc(getMenders, token => GetMendersFromIpcAsync(getMenders.GetContext()?.SourcePlugin?.InternalName, token));
        shutdown.PublishFunc(pathToNearestMender, options => RunRouteAsync(pathToNearestMender.GetContext()?.SourcePlugin?.InternalName,
            "PathToNearestMender", "nearest reachable mender", (nav, token) => nav.PathToNearestMenderAsync(token, MovementOptions.ResolveInteractionRange(options)), options, new()));
        shutdown.PublishFunc(visitWorld, worldId => VisitWorldFromIpcAsync(visitWorld.GetContext()?.SourcePlugin?.InternalName, worldId));
        BindNavigationEndpoints(pluginInterface);
        shutdown.PublishFunc(canReach, (territory, position, token, options) => CanReachFromIpcAsync(
            canReach.GetContext()?.SourcePlugin?.InternalName, territory, position, token, options));
        shutdown.PublishFunc(findClosestDestination, (destinations, token) => FindClosestDestinationFromIpcAsync(
            findClosestDestination.GetContext()?.SourcePlugin?.InternalName, destinations.ToArray(), token));
        shutdown.PublishFunc(lastFailure, () =>
            lastFailure.GetContext()?.SourcePlugin?.InternalName is { } caller && failures.TryGetValue(caller, out var failure)
                ? failure : (string.Empty, string.Empty, string.Empty));
        shutdown.PublishFunc(pluginInterface.GetIpcProvider<string>("MappingTheRealm.GetTravelSettings"),
            () => System.Text.Json.JsonSerializer.Serialize(CurrentConfiguration()));
        shutdown.PublishFunc(locations, (id, token) => GetLocationsAsync(locations.GetContext()?.SourcePlugin?.InternalName, id, token));
        routes.PublishFunc(moveWithOptions, (point, fly, options) =>
            Move(moveWithOptions.GetContext()?.SourcePlugin?.InternalName, [Position(point)], fly, true, options));
        routes.PublishFunc(followObject, (id, min, max, approach, options) => RunRouteAsync(
            followObject.GetContext()?.SourcePlugin?.InternalName, approach ? "ApproachObject" : "FollowObject",
            $"{id} within {min} to {max} yalms", (_, token) =>
            {
                System.ArgumentOutOfRangeException.ThrowIfZero(id);
                return localNavigation.FollowNpcAsync(0, min, max, token, id, approach);
            }, options));
        routes.PublishFunc(followNpc, (id, min, max) => RunRouteAsync(followNpc.GetContext()?.SourcePlugin?.InternalName,
            "FollowNpc", $"{id} within {min} to {max} yalms",
            (_, token) => localNavigation.FollowNpcAsync(id, min, max, token)));
        shutdown.PublishAction(stop, () => StopOwnedRoute(stop.GetContext()?.SourcePlugin?.InternalName));
        shutdown.PublishFunc(stopAsync, () => StopOwnedRoute(stopAsync.GetContext()?.SourcePlugin?.InternalName));

        Task StopOwnedRoute(string? caller) =>
            caller is null ? Task.CompletedTask : routeQueue.StopAsync(caller);
    }
}
