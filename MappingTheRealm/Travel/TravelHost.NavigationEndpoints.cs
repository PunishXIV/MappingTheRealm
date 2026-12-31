using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using MappingTheRealm.Ipc;
using MappingTheRealm.Navigation;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);
using Address = (int Id, string Name, uint TerritoryId, System.Numerics.Vector3 Position, int? Ward);
using WalkableGrid = (System.Numerics.Vector2 Origin, int Size, float[] Heights);

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    private void BindNavigationEndpoints(IDalamudPluginInterface plugin)
    {
        var local = localNavigation;
        var mine = plugin.GetIpcProvider<bool>("MappingTheRealm.IsPathingForCaller");
        shutdown.PublishFunc(mine, () => RouteOwner is { } owner && owner == mine.GetContext()?.SourcePlugin?.InternalName);
        shutdown.PublishFunc(plugin.GetIpcProvider<bool>("MappingTheRealm.IsReady"), () =>
            !disposed && IsNavigatorReady && Svc.ClientState.IsLoggedIn && Svc.ClientState.TerritoryType != 0 && Svc.Objects.LocalPlayer != null &&
            !Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51]);
        shutdown.PublishFunc(plugin.GetIpcProvider<MeshStatus>("MappingTheRealm.GetMeshStatus"), local.MeshStatus);
        shutdown.PublishFunc(plugin.GetIpcProvider<bool>("MappingTheRealm.IsMoving"), () => local.IsPathRunning);
        shutdown.PublishFunc(plugin.GetIpcProvider<bool>("MappingTheRealm.IsPathfinding"), () => local.IsSearching);
        shutdown.PublishFunc(plugin.GetIpcProvider<string>("MappingTheRealm.GetNavigationStatus"), NavigationStatus);
        shutdown.PublishFunc(plugin.GetIpcProvider<bool>("MappingTheRealm.CanFly"), () =>
            Svc.Objects.LocalPlayer != null && TravelPlayer.CanFly);
        shutdown.PublishFunc(plugin.GetIpcProvider<Vector3, bool?>("MappingTheRealm.IsLandable"), point => local.IsLandable(Position(point)));
        shutdown.PublishFunc(plugin.GetIpcProvider<Vector3?>("MappingTheRealm.GetMapFlagPosition"), () =>
            MapUtils.ReadMapFlag() is { } flag && flag.Territory == Svc.ClientState.TerritoryType
                ? local.FindMapDestinationFloor(flag.Position) : null);
        shutdown.PublishFunc(plugin.GetIpcProvider<Vector3, float, float, Vector3?>("MappingTheRealm.GetNearestPointOnMesh"),
            (point, xz, y) => local.FindNearbyGround(Position(point), Extent(xz), Extent(y)));
        shutdown.PublishFunc(plugin.GetIpcProvider<Vector3, bool, float, Vector3?>("MappingTheRealm.GetFloor"),
            (point, unreachable, radius) => local.Floor(Position(point), unreachable, Extent(radius)));
        shutdown.PublishFunc(plugin.GetIpcProvider<Vector3, float, float, float, CancellationToken, Task<WalkableGrid?>>("MappingTheRealm.GetWalkableGrid"),
            async (center, radius, cellSize, rotation, token) =>
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
                return await local.WalkableGridAsync(Position(center), Extent(radius), Extent(cellSize), rotation, request.Token);
            });
        var groundChanged = plugin.GetIpcProvider<uint, Vector2, Vector2, object>("MappingTheRealm.GroundChanged");
        void AnnounceGround(uint territory, Vector2 min, Vector2 max)
        {
            try { groundChanged.SendMessage(territory, min, max); }
            catch (Exception error) { Svc.Log.Warning(error, "A GroundChanged subscriber failed"); }
        }
        local.GroundChanged += AnnounceGround;
        shutdown.Append(() => local.GroundChanged -= AnnounceGround);
        shutdown.PublishFunc(plugin.GetIpcProvider<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>("MappingTheRealm.CalculatePath"),
            async (from, to, fly, token) => (await QueryPathAsync(from, to, fly, token)).ToArray());
        shutdown.PublishFunc(plugin.GetIpcProvider<Vector3, Vector3, float, CancellationToken, Task<Vector3[]>>("MappingTheRealm.CalculateWalkingPath"),
            async (from, to, maxDrop, token) => (await QueryPathAsync(from, to, false, token, walkOnly: true, Extent(maxDrop))).ToArray());
        shutdown.PublishFunc(plugin.GetIpcProvider<Vector3, Vector3, bool, CancellationToken, Task<float?>>("MappingTheRealm.GetPathDistance"),
            async (from, to, fly, token) =>
            {
                var path = await QueryPathAsync(from, to, fly, token);
                return path.Count == 0 ? null : RouteLength.Measure(path, from, path[^1]);
            });

        var move = plugin.GetIpcProvider<Vector3, bool, Task>("MappingTheRealm.MoveTo");
        var follow = plugin.GetIpcProvider<Vector3[], bool, Task>("MappingTheRealm.MoveAlongPath");
        shutdown.PublishFunc(move, (point, fly) => Move(move.GetContext()?.SourcePlugin?.InternalName, [Position(point)], fly, true));
        shutdown.PublishFunc(follow, (points, fly) => Move(follow.GetContext()?.SourcePlugin?.InternalName,
            points.Select(Position).ToArray(), fly, false));
        var flag = plugin.GetIpcProvider<Task>("MappingTheRealm.PathToMapFlag");
        var address = plugin.GetIpcProvider<int, Task>("MappingTheRealm.PathToAddress");
        shutdown.PublishFunc(flag, () => GoToFlagAsync(flag.GetContext()?.SourcePlugin?.InternalName
            ?? throw new InvalidOperationException("Unknown caller.")));
        shutdown.PublishFunc(address, id => GoToAddressAsync(id, address.GetContext()?.SourcePlugin?.InternalName
            ?? throw new InvalidOperationException("Unknown caller.")));
        shutdown.PublishFunc(plugin.GetIpcProvider<Address[]>("MappingTheRealm.GetAddresses"), () =>
            configuration.Addresses.OrderBy(pair => pair.Key).Select(pair =>
                (pair.Key, pair.Value.Name, pair.Value.TerritoryId, pair.Value.Position, pair.Value.Ward)).ToArray());
        BindUnlockEndpoint(plugin);

        BindNearest(plugin.GetIpcProvider<uint[], MovementOptions?, Task>("MappingTheRealm.PathToNearestEnpc"), ActorSearch.Enpc);
        BindNearest(plugin.GetIpcProvider<uint[], MovementOptions?, Task>("MappingTheRealm.PathToNearestEobj"), ActorSearch.Eobj);
        BindNearest(plugin.GetIpcProvider<uint[], MovementOptions?, Task>("MappingTheRealm.PathToNearestInteractable"), ActorSearch.Interactable);
    }

    private void BindNearest(ICallGateProvider<uint[], MovementOptions?, Task> nearest, ActorSearch kind)
    {
        shutdown.PublishFunc(nearest, (ids, options) =>
        {
            var copy = ids.ToArray();
            return RunRouteAsync(nearest.GetContext()?.SourcePlugin?.InternalName, $"PathToNearest{kind}", FormatIds(copy),
                (nav, token) => nav.PathToNearestActorAsync(copy, kind, token, MovementOptions.ResolveInteractionRange(options)), options, new(Ids: copy));
        });
    }

    private Task Move(string? owner, Vector3[] points, bool fly, bool plan, Ipc.MovementOptions? options = null)
    {
        if (points.Length == 0) throw new ArgumentException("Supply at least one waypoint.", nameof(points));
        var territory = Svc.ClientState.TerritoryType;
        return RunRouteAsync(owner, plan ? "MoveTo" : "MoveAlongPath", points[^1].ToString(),
            (_, token) => localNavigation.FollowAsync(territory, points, fly, plan, token), options, new(territory, points[^1], Fly: fly, Points: points.ToArray()));
    }

    private async Task<List<Vector3>> QueryPathAsync(Vector3 from, Vector3 to, bool fly, CancellationToken token, bool walkOnly = false, float maxDrop = 0)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        return await localNavigation.Pathfind(Position(from), Position(to), fly, request.Token, walkOnly: walkOnly, maxDrop: maxDrop);
    }

    private string NavigationStatus()
    {
        if (Stopping) return "Stopping";
        if (localNavigation.IsPathRunning) return Svc.Condition[ConditionFlag.InFlight] ? "Flying" : "Walking";
        if (localNavigation.IsSearching) return "Pathfinding";
        if (!IsPathing) return "Idle";
        if (!localNavigation.IsReady) return "WaitingForMesh";
        return UiCurrentCommand?.Type switch
        {
            MappingCommandType.Teleport => "Teleporting",
            MappingCommandType.WaitForTerritory => "WaitingForTerritory",
            null or MappingCommandType.None => "Planning",
            var type => type.ToString()!
        };
    }

    private static Vector3 Position(Vector3 p) => float.IsFinite(p.X) && float.IsFinite(p.Y) && float.IsFinite(p.Z)
        ? p : throw new ArgumentOutOfRangeException(nameof(p));

    private static float Extent(float range) => float.IsFinite(range) && range >= 0
        ? range : throw new ArgumentOutOfRangeException(nameof(range));
}
