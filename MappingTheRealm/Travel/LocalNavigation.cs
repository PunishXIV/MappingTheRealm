using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Dalamud.Game.ClientState.Objects.Enums;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.Ground;
using MappingTheRealm.IO;
using MappingTheRealm.Navigation;
using MappingTheRealm.Navigation.Movement;

namespace MappingTheRealm;

internal sealed class LocalNavigation(TerritoryNavigation manager, RouteFollower follower, MovementQueue movement)
{
    internal Navigation.Terrain.GroundMeshManager? Ground => manager.Ground;
    internal object AvoidanceAreas => manager.Restrictions;
    internal bool IsCurrent(MeasuredPath path) =>
        ReferenceEquals(path.Scene, manager.CurrentMap) && path.Route is not GroundRoute { Retired: true } &&
        (path.Route is not GroundRoute { Snapshot: { } snapshot } ||
            ReferenceEquals(snapshot, manager.Ground?.WalkSnapshot(manager.CurrentKey)));
    internal bool HasLandingRoom(Vector3 point) =>
        Ground?.Collision(new Geometry.Aabb(point, point).Expand(3))?.HasLandingRoom(point) == true;
    internal bool IsSwimSurface(Vector3 point) =>
        Ground?.Collision(new Geometry.Aabb(point, point).Expand(2)) is { } body &&
        Transfers.TransferGenerator.InWater(body, point);
    internal (Navigation.Terrain.MeshSnapshot Mesh, Scene.DiveRanges Water)? DiveScene() =>
        manager.Dive is { Count: > 0 } water && manager.CurrentGround is { } mesh ? (mesh, water) : null;

    internal bool IsDivePosition(Vector3 position) => manager.Dive?.Divable(position) == true;
    internal IReadOnlyList<ExitBox> ExitBoxes => manager.CurrentMap?.ExitRanges ?? [];
    internal bool IsSubmergedLand(Vector3 position) => manager.Dive?.IsSubmergedLand(position) == true;

    public bool IsReady => manager.CurrentMap != null;
    internal void CheckMeshWait(ref DateTime started, string? destination = null)
    {
        if (MeshWaitFailure(ref started, DateTime.UtcNow, destination) is { } error)
            throw error;
    }

    internal Exception? MeshWaitFailure(ref DateTime started, DateTime now, string? destination = null) =>
        manager.CacheMiss ? new InvalidOperationException("No matching zone cache. Use /mtr reload to build it or enable automatic building.") :
        TeleportTiming.MeshWaitFailure(ref started, now, manager.LoadState == BuildState.Failed,
            manager.LoadState == BuildState.Busy || manager.Ground?.GenerationState == BuildState.Busy, destination,
            !NavigationPreferences.Current.AutoLoad && manager.CurrentKey.Length == 0 && !manager.LayoutDeferred);

    internal Task<int> RefreshCollision(string reason, CancellationToken token) => manager.RefreshCollision(reason, token);

    internal bool IsSearching => movement.TaskInProgress || manager.PathfindInProgress;

    internal (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress) MeshStatus()
    {
        var territory = Svc.ClientState.TerritoryType;
        var ground = manager.Ground;
        var current = IsReady && manager.IsCurrentMeshReady;
        var walk = current && ground?.WalkSnapshot(manager.CurrentKey)?.Territory == territory;
        var flight = current && manager.Query?.VolumeQuery != null;
        var jumps = walk && ground!.JumpsReady;
        if (manager.LoadState == BuildState.Busy)
            return (territory, walk, flight, jumps, true, manager.LoadTaskProgress);
        if (ground?.GenerationState != BuildState.Busy)
            return (territory, walk, flight, jumps, false, current && ground?.GenerationState != BuildState.Failed ? 1f : -1f);
        var progress = ground.Progress;
        var completed = walk ? progress.Done : progress.Meshed;
        return (territory, walk, flight, jumps, true, progress.Total > 0 ? (float)completed / progress.Total : -1f);
    }

    internal Vector3? Floor(Vector3 point, bool allowUnreachable, float radius) =>
        manager.FindPointOnFloor(point, radius, allowUnreachable);

    internal event Action<uint, Vector2, Vector2> GroundChanged
    {
        add => manager.GroundChanged += value;
        remove => manager.GroundChanged -= value;
    }

    internal async Task<(Vector2 Origin, int Size, float[] Heights)?> WalkableGridAsync(Vector3 center, float radius, float cellSize,
        float rotation, CancellationToken token)
    {
        var half = MathF.Ceiling(radius / cellSize);
        if (!(half is > 0 and <= 512))
            throw new ArgumentOutOfRangeException(nameof(cellSize), "The grid must be between 1 and 1024 cells across.");
        if (!float.IsFinite(rotation))
            throw new ArgumentOutOfRangeException(nameof(rotation));
        if (manager.CurrentGround is not { } mesh)
            return null;
        var size = 2 * (int)half;
        var origin = new PointLocator.SampleFrame(new(center.X, center.Z), rotation).World(-half * cellSize, -half * cellSize);
        var frame = new PointLocator.SampleFrame(origin, rotation);
        return (origin, size, await Task.Run(() => mesh.Locator.SampleFloors(frame, size, cellSize, center.Y, token), token));
    }

    internal bool? IsLandable(Vector3 point) =>
        IsReady && manager.IsCurrentMeshReady && manager.GroundLanding()?.Invoke(point) is { Known: true } result ? result.Point != null : null;

    internal Task<MeasuredPath?> FirstFlightAsync(Vector3 start, Vector3[] goals, CancellationToken token) =>
        manager.FirstFlightAsync(start, goals, token);
    internal Vector3? DiveVistaGoal(Vector3 center, float radius)
    {
        if (!manager.IsCurrentMeshReady || manager.Dive is not { } water || !water.Divable(center)) return null;
        var volume = manager.CurrentMap?.Volume ?? throw new InvalidOperationException("The dive volume is unavailable.");
        return Navigation.NavVolume.VoxelSearch.OpenPointInSphere(volume, center, radius, water.Divable)
            ?? throw new InvalidOperationException("No open water was found inside the vista.");
    }

    internal bool CanSampleArea(uint territory) => IsReady &&
        (manager.Ground is not { } ground || !NavigationPreferences.Current.GroundMeshWanted(territory) ||
         ground.WalkSnapshot(manager.CurrentKey)?.Territory == territory || ground.GenerationState == BuildState.Failed);

    internal void SetVistaTargets(Vector3[]? targets) => manager.VistaTargets = targets;

    internal void SetVistaCrossing(Navigation.Terrain.GroundRoutes.GroundCrossing? crossing) =>
        manager.ActiveVistaCrossing = crossing;

    internal async Task<Navigation.Terrain.GroundRoutes.VistaLanding[]?> VistaLandings(Vector3[] targets, Vector4 area, bool jumpsRequested, CancellationToken token)
    {
        var map = manager.CurrentMap;
        var building = manager.Ground?.GenerationState == BuildState.Busy;
        var result = await manager.VistaLandings(targets, area, jumpsRequested, token).ConfigureAwait(false);
        if (!building || result is null || result is [{ Crossing: null }, ..]) return result;
        while (ReferenceEquals(map, manager.CurrentMap) && manager.Ground?.GenerationState == BuildState.Busy)
            await Task.Delay(250, token).ConfigureAwait(false);
        if (!ReferenceEquals(map, manager.CurrentMap))
            throw new InvalidOperationException("The map changed while building the vista approach.");
        return await manager.VistaLandings(targets, area, jumpsRequested, token).ConfigureAwait(false);
    }

    public bool IsPathRunning => follower.Waypoints.Count != 0;
    internal bool StoppedByInput => follower.StoppedByInput;
    internal bool UseJumps { set => follower.UseJumps = value; }
    internal bool JumpsRequested { set => follower.JumpsRequested = value; }
    internal bool WaitingForSprint => follower.WaitingForSprint;
    public bool IsSimplePathfindInProgress => movement.TaskInProgress;

    internal string DescribeRouteCache()
    {
        var archive = manager.Ground?.Archive;
        var ground = archive != null && archive.Territory == Svc.ClientState.TerritoryType
            ? $"{Path.GetFileName(archive.FileName)}, scene {archive.Scene:X16}, transfers {archive.JumpScene:X16}"
            : "No ready ground archive";
        return $"Layout: {manager.CurrentKey}\n" +
            $"Ground: {ground} (writer format {ZoneFile.Format}, builder {BuilderHash.Version})\n" +
            $"Flight: {Path.GetFileName(manager.FlightFile) ?? "No flight archive"} (format {TerritoryMap.Version}, customization {manager.CurrentMap?.CustomizationVersion})";
    }

    public Vector3? FindMapFlagFloor(Vector3 position) => FindLandableFloor(position with { Y = 1024f }, 5f);
    internal Vector3? FindMapDestinationFloor(Vector3 position, bool allowUnreachable = false) =>
        manager.FindMapDestinationFloor(position, allowUnreachable, follower.JumpsRequested);

    internal async Task<bool> WaitForLandingMeshAsync(uint territory, CancellationToken token)
    {
        var mesh = manager.Ground?.WalkSnapshot(manager.CurrentKey) ??
            await Svc.Framework.Run(() => manager.WalkSnapshotAsync(token, stopOnFailure: true), token).ConfigureAwait(false);
        return mesh != null && WorldTravel.TerritoryAccess.AreEquivalent(mesh.Territory, territory);
    }

    internal Vector3? FindLandableFloor(Vector3 position, float halfExtentXZ) =>
        manager.FindPointOnFloor(position, halfExtentXZ, allowUnreachable: false, jumpsRequested: follower.JumpsRequested);
    internal Vector3? FindWalkableInteractionPoint(Vector3 from, Vector3 target) =>
        Ground?.WalkSnapshot(manager.CurrentKey) is { } mesh
            ? Navigation.Terrain.GroundRoutes.WalkableInteractionPoint(mesh.World, mesh.Locator, from, target, WalkingPathValidation.ApproachHeight)
            : null;

    internal Vector3? FindNearbyGround(Vector3 position, float halfExtentXZ = 0.75f, float halfExtentY = 1.5f) =>
        manager.FindNearestPointOnMesh(position, halfExtentXZ, halfExtentY);

    public bool PathfindAndMoveTo(Vector3 destination, bool fly, bool rideAround = false) =>
        rideAround ? movement.RideAround(destination) : movement.MoveTo(destination, fly);
    public void StopMovement() => movement.Stop();
    public bool MoveTo(Vector3 destination, bool fly) => MoveTo([destination], fly);

    public bool MoveTo(List<Vector3> waypoints, bool fly, bool retry = true) =>
        StartPath(waypoints, fly, retry && waypoints is MeasuredPath);

    private bool StartPath(List<Vector3> waypoints, bool fly, bool retry)
    {
        if (movement.TaskInProgress || !IsReady || waypoints.Count == 0) return false;
        List<Waypoint> route;
        if (waypoints is MeasuredPath measured)
        {
            if (!IsCurrent(measured)) return false;
            route = measured.Route;
            if (!measured.Apply()) return false;
        }
        else
            route = waypoints.ConvertAll(static point => new Waypoint(point));
        return movement.FollowDirect(route, !fly, retry) && follower.Follows(route);
    }

    internal async Task FollowNpcAsync(uint baseId, float minDistance, float maxDistance, CancellationToken token,
        ulong objectId = 0, bool approach = false)
    {
        if (objectId == 0) ArgumentOutOfRangeException.ThrowIfZero(baseId);
        var range = new FollowRange(minDistance, maxDistance);
        var territory = await Svc.Framework.RunOnFrameworkThread(() => Svc.ClientState.TerritoryType).WaitAsync(token);
        ulong? instance = null;
        Vector3 playerPosition = default;

        Vector3? Target()
        {
            token.ThrowIfCancellationRequested();
            if (territory != Svc.ClientState.TerritoryType || Svc.Objects.LocalPlayer is not { } player)
                throw new InvalidOperationException("The player left the follow territory.");

            playerPosition = player.Position;
            Vector3? nearest = null;
            ulong? selected = null;
            var distance = float.PositiveInfinity;
            foreach (var obj in Svc.Objects)
            {
                if (objectId != 0 ? obj.GameObjectId != objectId :
                    obj.BaseId != baseId || obj.ObjectKind is not (ObjectKind.EventNpc or ObjectKind.BattleNpc)) continue;
                var d = Vector3.Distance(playerPosition, obj.Position);
                if (obj.GameObjectId != instance && d >= distance) continue;
                nearest = obj.Position;
                selected = obj.GameObjectId;
                distance = d;
                if (obj.GameObjectId == instance) break;
            }
            if (objectId != 0 && selected == null)
            {
                if (IsPathRunning) movement.Stop();
                throw new RouteFailure("TargetNotLoaded", $"Object {objectId} is no longer loaded.");
            }
            instance = selected;
            return range.Pursue(distance) ? nearest : null;
        }

        while (true)
        {
            if (await Svc.Framework.RunOnFrameworkThread(Target).WaitAsync(token) is not { } goal)
            {
                if (approach) return;
                await Task.Delay(100, token);
                continue;
            }

            await FollowAsync(territory, [goal], false, true, token,
                () => Target() is not { } current || FollowRange.ShouldReplan(playerPosition, goal, current));
            await Task.Delay(50, token);
        }
    }

    internal async Task FollowAsync(uint territory, Vector3[] points, bool fly, bool plan, CancellationToken token,
        Func<bool>? stopEarly = null)
    {
        Vector3 Origin()
        {
            token.ThrowIfCancellationRequested();
            if (territory != Svc.ClientState.TerritoryType || !IsReady || !manager.IsCurrentMeshReady || Svc.Objects.LocalPlayer is not { } player)
                throw new InvalidOperationException("The local map or player is no longer available.");
            return player.Position;
        }

        var start = await Svc.Framework.RunOnFrameworkThread(Origin).WaitAsync(token);
        var path = plan ? await Pathfind(start, points[0], fly, token, walkOnly: !fly && !follower.UseJumps, jumpsRequested: follower.JumpsRequested) : new List<Vector3>(points);
        var cursor = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            Origin();
            if (stopEarly?.Invoke() == true) return null;
            if (path.Count == 0) throw new RouteFailure("NoRoute", "No local path reaches the target.");
            if (IsPathRunning || !StartPath(path, fly, false))
                throw new InvalidOperationException("Could not start the local path.");
            follower.Cursor.AllowStallRetry = false;
            return follower.Cursor;
        }).WaitAsync(token);

        if (cursor is null) return;
        while (await Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            if (cursor.Count == 0) return false;
            if (territory != Svc.ClientState.TerritoryType && ReferenceEquals(cursor, follower.Cursor))
                movement.Stop();
            if (!ReferenceEquals(cursor, follower.Cursor))
                throw new InvalidOperationException(StoppedByInput
                    ? "Movement input stopped the path (\"Cancel on manual movement\" is on)." : "Local movement ended before arrival.");
            if (stopEarly?.Invoke() != true) return true;
            movement.Stop();
            return false;
        }).WaitAsync(token))
            await Task.Delay(50, token);
    }

    public async Task<List<Vector3>> Pathfind(Vector3 from, Vector3 to, bool fly, CancellationToken cancellationToken,
        uint exitRangeId = 0, bool walkOnly = false, bool toInteraction = false, float maxDrop = 0,
        bool jumpsRequested = false, float interactionHeight = WalkingPathValidation.ApproachHeight)
    {
        var origin = new PathQueryOrigin();
        DateTime meshWait = default;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var pending = await Svc.Framework.RunOnFrameworkThread<Task<List<Vector3>>?>(RouteMetrics.Timed<Task<List<Vector3>>?>(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var scene = manager.CurrentMap;
                    origin.Check(Svc.ClientState.TerritoryType, scene == null ? null : manager.CurrentKey);
                    if (scene == null) CheckMeshWait(ref meshWait);
                    return scene == null ? null : Measure(scene);
                })).WaitAsync(cancellationToken).ConfigureAwait(false);
                if (pending != null)
                {
                    var path = await pending.ConfigureAwait(false);
                    if (path is MeasuredPath { Route: GroundRoute { SprintIsLastResort: true } } && SprintWaitFilter.Skip()) path = [];
                    RouteMetrics.Current.Value?.Search(path.Count != 0);
                    return path;
                }
            }
            catch (Exception ex) when (PathQueryCancellation.IsCancellation(ex))
            {
                if (cancellationToken.IsCancellationRequested ||
                    await Svc.Framework.RunOnFrameworkThread(() => IsReady).WaitAsync(cancellationToken).ConfigureAwait(false))
                    throw PathQueryCancellation.ForRoute(ex, cancellationToken);
            }
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        async Task<List<Vector3>> Measure(object scene)
        {
            var pending = toInteraction ? manager.QueryInteractionPath(from, to, exitRangeId, cancellationToken, interactionHeight) :
                walkOnly && maxDrop > 0 && exitRangeId == 0 ? manager.QueryWalkingPath(from, to, maxDrop, cancellationToken) :
                exitRangeId == 0 && !walkOnly ? manager.QueryOwnGroundPath(from, to, fly, cancel: cancellationToken, jumpsRequested: jumpsRequested) :
                manager.QueryPath(from, to, flying: exitRangeId != 0, externalCancel: cancellationToken, exitRangeId: exitRangeId);
            var route = await pending.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new MeasuredPath(route, scene);
        }
    }
}
