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
        routes.PublishFunc(isPathing, () => Volatile.Read(ref activeRoute) is not null);
        routes.PublishFunc(pathToTerritory, (territory, options) => RunRouteAsync(pathToTerritory.GetContext()?.SourcePlugin?.InternalName,
            "PathToTerritory", TerritoryLabels.ForLog(territory),
            (nav, token) => nav.PathToTerritoryAsync(territory, token), options));
        routes.PublishFunc(pathTo, (territory, position, options) => RunRouteAsync(pathTo.GetContext()?.SourcePlugin?.InternalName,
            "PathTo", $"{TerritoryLabels.ForLog(territory)} {position}",
            (nav, token) => nav.PathToAsync(territory, position, token), options));
        routes.PublishFunc(pathToAllowPartial, (territory, position, options) => RunRouteAsync<PartialPathResult>(
            pathToAllowPartial.GetContext()?.SourcePlugin?.InternalName, "PathToAllowPartial",
            $"{TerritoryLabels.ForLog(territory)} {position}", (nav, token) => nav.PathToAllowPartialAsync(territory, position, token), options));
        routes.PublishFunc(pathToArea, (territory, center, radius, includeHeight, options) => RunRouteAsync(pathToArea.GetContext()?.SourcePlugin?.InternalName,
            "PathToArea", $"{TerritoryLabels.ForLog(territory)} {center}, radius {radius}",
            (nav, token) => nav.PathToAreaAsync(territory, center, radius, includeHeight, token), options));
        shutdown.PublishFunc(pathToHousing, (territory, position, ward, options) => RunRouteAsync(pathToHousing.GetContext()?.SourcePlugin?.InternalName,
            "PathToHousing", $"{TerritoryLabels.ForLog(territory)} {position}, ward {ward}",
            (nav, token) => nav.PathToHousingAsync(territory, position, ward, token), options));
        shutdown.PublishFunc(pathToHousingPlot, (territory, ward, plot, options) => RunRouteAsync(pathToHousingPlot.GetContext()?.SourcePlugin?.InternalName,
            "PathToHousingPlot", $"{TerritoryLabels.ForLog(territory)}, ward {ward}, plot {plot}",
            (nav, token) => nav.PathToHousingPlotAsync(territory, ward, plot, token), options));
        shutdown.PublishFunc(pathToInteractable, (territory, position, baseId, range, options) => RunRouteAsync(pathToInteractable.GetContext()?.SourcePlugin?.InternalName,
            "PathToInteractable", $"{TerritoryLabels.ForLog(territory)}, base ID {baseId}, position {InteractablePosition(position)}, range {range}",
            (nav, token) => nav.PathToInteractableAsync(territory, position, baseId, token, range), options));
        shutdown.PublishFunc(pathToInteractableById, (territory, baseId, range, options) => RunRouteAsync(pathToInteractableById.GetContext()?.SourcePlugin?.InternalName,
            "PathToInteractableById", $"{TerritoryLabels.ForLog(territory)}, base ID {baseId}, range {range}",
            (nav, token) => nav.PathToInteractableAsync(territory, baseId, token, range), options));
        shutdown.PublishFunc(pathToAnyInteractable, (territory, position, baseIds, options) => RunRouteAsync(pathToAnyInteractable.GetContext()?.SourcePlugin?.InternalName,
            "PathToAnyInteractable", $"{TerritoryLabels.ForLog(territory)} {position}, base IDs {FormatIds(baseIds)}",
            (nav, token) => nav.PathToAnyInteractableAsync(territory, position, baseIds, token), options));
        shutdown.PublishFunc(pathToHousingInteractable, (territory, position, baseId, ward, options) => RunRouteAsync(pathToHousingInteractable.GetContext()?.SourcePlugin?.InternalName,
            "PathToHousingInteractable", $"{TerritoryLabels.ForLog(territory)}, base ID {baseId}, ward {ward}",
            (nav, token) => nav.PathToHousingInteractableAsync(territory, position, baseId, ward, token), options));
        shutdown.PublishFunc(pathToEnpc, (id, options) => RunRouteAsync(pathToEnpc.GetContext()?.SourcePlugin?.InternalName,
            "PathToEnpc", $"ENPC {id}",
            (nav, token) => nav.PathToEnpcAsync(id, token), options));
        shutdown.PublishFunc(getMenders, token => GetMendersFromIpcAsync(getMenders.GetContext()?.SourcePlugin?.InternalName, token));
        shutdown.PublishFunc(pathToNearestMender, options => RunRouteAsync(pathToNearestMender.GetContext()?.SourcePlugin?.InternalName,
            "PathToNearestMender", "nearest reachable mender", (nav, token) => nav.PathToNearestMenderAsync(token), options));
        shutdown.PublishFunc(visitWorld, worldId => VisitWorldFromIpcAsync(visitWorld.GetContext()?.SourcePlugin?.InternalName, worldId));
        BindNavigationEndpoints(pluginInterface);
        shutdown.PublishFunc(canReach, (territory, position, token, options) => CanReachFromIpcAsync(
            canReach.GetContext()?.SourcePlugin?.InternalName, territory, position, token, options));
        shutdown.PublishFunc(findClosestDestination, (destinations, token) => FindClosestDestinationFromIpcAsync(
            findClosestDestination.GetContext()?.SourcePlugin?.InternalName, destinations.ToArray(), token));
        shutdown.PublishAction(stop, () =>
        {
            var caller = stop.GetContext()?.SourcePlugin?.InternalName;
            var route = Volatile.Read(ref activeRoute);
            if (route is not null && caller == route.Owner)
            {
                Svc.Log.Information("MappingTheRealm Stop requested by {Caller}", caller);
                CancelRoute(route);
            }
            else
                Svc.Log.Debug("MappingTheRealm ignored Stop from {Caller}; active route owner: {Owner}",
                    caller ?? "<unknown>", route?.Owner ?? "<none>");
        });
    }
}
