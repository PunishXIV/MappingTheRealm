using System;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm;

internal sealed class RealmNavigator : IDisposable
{
    private readonly RouteExecutor executor;
    internal MappingTheRealm.WorldTravel.MappingNavigator TravelData => executor.TravelData;
    private bool disposed;

    public RealmNavigator(LocalNavigation navigation, MappingConfiguration? configuration = null)
    {
        executor = new RouteExecutor(navigation, Svc.Data.GameData.DataPath.FullName, configuration);
    }

    public bool IsPathing => executor.IsExecuting;

    internal MappingCommand? CurrentCommand => executor.CurrentCommand;
    internal CoreTravelStep[] CurrentRouteSteps => executor.CurrentRouteSteps;
    internal int CurrentRouteStepIndex => executor.CurrentRouteStepIndex;
    internal TravelReport? ActiveReport { set => executor.ActiveReport = value; }
    internal Task PathToDiscoveryBoxAsync(uint territory, ExploreBox box, float radius, CancellationToken token) =>
        executor.PathToAreaAsync(territory, box.Center, radius, false, token, discovery: box);
    internal void RecordRouteActivity(string summary, string? detail = null) =>
        executor.RecordRouteActivity(summary, detail);

    public Task PathToAreaAsync(uint territoryId, Vector3 center, float radius, bool includeHeight, CancellationToken token = default, bool landAndDismount = false) =>
        executor.PathToAreaAsync(territoryId, center, radius, includeHeight, token, landAndDismount: landAndDismount);

    internal Task<bool> PathToVistaAsync(uint territory, Vector3 position, float radius, CancellationToken token) =>
        executor.PathToVistaAsync(territory, position, radius, token);

    internal Task<bool> VisitVistaAsync(Navigation.DiscoveryDestination vista, CancellationToken token, Func<bool>? canRecord = null) => executor.VisitVistaAsync(vista, token, canRecord);

    public Task PathToAsync(uint territoryId, Vector3 position, CancellationToken token = default, float maxGroundSnapDistance = 0) =>
        executor.PathToAsync(territoryId, position, token, maxGroundSnapDistance);

    internal Task<bool> TryApproachFishingStandAsync(uint territoryId, Vector3 position, CancellationToken token) =>
        executor.TryApproachFishingStandAsync(territoryId, position, token);

    internal Task<(bool ReachedDestination, uint TerritoryId, Vector3 Position)> PathToAllowPartialAsync(
        uint territoryId, Vector3 position, CancellationToken token) =>
        executor.PathToAllowPartialAsync(territoryId, position, token);

    internal Task PathToMapFlagAsync(uint territoryId, Vector3 position, int? ward, CancellationToken token) =>
        executor.PathToMapFlagAsync(territoryId, position, ward, token);

    public Task PathToHousingAsync(uint territoryId, Vector3 position, int ward, CancellationToken token = default, uint baseId = 0) =>
        executor.PathToHousingAsync(territoryId, position, ward, token, baseId);

    public Task PathToHousingWardAsync(uint territoryId, int ward, CancellationToken token = default) =>
        executor.PathToHousingWardAsync(territoryId, ward, token);

    internal Task EnterOwnedResidenceAsync(FFXIVClientStructs.FFXIV.Client.Game.EstateType type, CancellationToken token) =>
        executor.EnterOwnedResidenceAsync(type, token);

    internal Task EnterHousingAsync(uint territory, int ward, int plot, int room, CancellationToken token) =>
        executor.EnterHousingAsync(territory, ward, plot, room, token);

    internal Task TravelToVesperBayAsync(CancellationToken token) => executor.TravelToVesperBayAsync(token);

    public Task PathToHousingPlotAsync(uint territoryId, int ward, int plot, CancellationToken token = default) =>
        executor.PathToHousingPlotAsync(territoryId, ward, plot, token);

    public Task PathToTerritoryAsync(uint territoryId, CancellationToken token = default,
        WorldTravel.Runtime.TerritoryApproach? approach = null) =>
        executor.PathToTerritoryAsync(territoryId, token, approach);

    public Task PathToInteractableAsync(
        uint territoryId,
        Vector3 position,
        uint baseId,
        CancellationToken token = default,
        float range = 0) =>
        position == Vector3.Zero
            ? executor.PathToInteractableAsync(territoryId, baseId, token, range)
            : executor.PathToInteractableAsync(territoryId, position, baseId, token, range);

    public Task PathToInteractableAsync(uint territoryId, uint baseId, CancellationToken token = default, float range = 0) =>
        executor.PathToInteractableAsync(territoryId, baseId, token, range);

    internal bool InteractWithBaseId(uint baseId) => executor.TryInteractWithRouteTarget(baseId);

    public Task PathToAnyInteractableAsync(
        uint territoryId,
        Vector3 position,
        uint[] baseIds,
        CancellationToken token = default, float range = 0) =>
        executor.PathToAnyInteractableAsync(territoryId, position, baseIds, token, range);

    public Task PathToHousingInteractableAsync(
        uint territoryId,
        Vector3 position,
        uint baseId,
        int ward,
        CancellationToken token = default, float range = 0) =>
        executor.PathToHousingInteractableAsync(territoryId, position, baseId, ward, token, range);

    public Task PathToEnpcAsync(uint enpcId, CancellationToken token = default, float range = 0) =>
        executor.PathToEnpcAsync(enpcId, token, range);

    internal Task<WorldTravel.Connection[]> NetworkAsync(uint territory, CancellationToken token) => executor.NetworkAsync(territory,token);
    internal TravelPlace[] GetTravelPlaces() => executor.GetTravelPlaces();
    internal (uint BaseId, string Name, uint TerritoryId, Vector3 Position, Vector3 ApproachPosition)[] GetMenders() =>
        executor.GetMenders();

    internal Task PathToNearestMenderAsync(CancellationToken token, float range = 0) => executor.PathToNearestMenderAsync(token, range);
    internal Task<uint[]> GetTravelDestinationsAsync(uint territory, CancellationToken token) =>
        executor.GetTravelDestinationsAsync(territory, token);
    internal (int Nodes, int Edges) GetGraphSummary() => executor.GetGraphSummary();

    internal int CurrentHousingWard => executor.CurrentHousingWard;

    internal Task PathToNearestActorAsync(uint[] ids, ActorSearch kind, CancellationToken token, float range = 0) =>
        executor.PathToNearestActorAsync(ids, kind, token, range);

    internal Task<int> FindClosestDestinationAsync((uint TerritoryId, Vector3 Position)[] destinations, CancellationToken token) =>
        executor.FindClosestDestinationAsync(destinations, token);

    public Task<bool> CanReachAsync(uint territoryId, Vector3 position, CancellationToken token = default) =>
        executor.CanReachAsync(territoryId, position, token);

    public Task<CoreTravelStep[]> PreviewRouteAsync(uint territoryId, Vector3? position, CancellationToken token = default, Vector3? origin = null, int? ward = null) =>
        ward is not { } number ? executor.PreviewRouteAsync(territoryId, position, token, origin) :
        origin is { } start && position is { } goal ? executor.PreviewDistrictLegAsync(territoryId, start, goal, token) :
        executor.PreviewHousingAsync(territoryId, number, position, token);

    internal Task<bool> PreviewLandingAsync(Vector3 start, BenchmarkCase probe, CancellationToken token) =>
        executor.PreviewLandingAsync(start, probe, token);

    internal void UpdateConfiguration(MappingConfiguration configuration) => executor.UpdateConfiguration(configuration);

    internal Task StopRouteAsync(CancellationToken token) => executor.StopRouteAsync(token);

    internal Task WaitForCancelledTeleportAsync(CancellationToken token) => executor.WaitForCancelledTeleportAsync(token);

    internal Task LogRouteSnapshotAsync(string stage, CancellationToken token) => executor.LogRouteSnapshotAsync(stage, token);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        executor.Dispose();
    }
}
