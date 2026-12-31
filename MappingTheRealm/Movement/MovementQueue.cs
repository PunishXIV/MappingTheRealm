using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Navigation.Movement;
using static MappingTheRealm.Navigation.Movement.RouteDelivery;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

public sealed class MovementQueue : IDisposable, IReceiver
{
    private readonly TerritoryNavigation territory;
    private readonly RouteFollower follower;
    private readonly RouteDelivery delivery;

    public bool TaskInProgress => delivery.Active;

    public MovementQueue(TerritoryNavigation manager, RouteFollower follow)
    {
        territory = manager;
        follower = follow;
        delivery = new(Plan);
        follower.OnStuck += OnStuck;
        follower.OnRepath += OnRepath;
        territory.OnTilesRebuilt += OnTilesRebuilt;
    }

    public void Dispose()
    {
        follower.OnStuck -= OnStuck;
        follower.OnRepath -= OnRepath;
        territory.OnTilesRebuilt -= OnTilesRebuilt;
        delivery.Close();
    }

    internal int FailureCount { get; private set; }
    internal string? LastFailure
    {
        get;
        private set
        {
            field = value;
            FailureCount++;
        }
    }
    internal string? LastEvent { get; private set; }

    public void Stop()
    {
        if (delivery.Closed) return;
        LastEvent = "Local stop requested";
        NavigationRecording.Active?.Record(LastEvent);
        var previous = follower.Waypoints;
        try
        {
            delivery.Cancel();
        }
        finally
        {
            if (ReferenceEquals(previous, follower.Waypoints)) follower.Stop();
        }
    }

    private readonly StallRetries stallRetries = new();
    private bool rideAround;
    private bool openGates;

    private void OnStuck(Vector3 dest, bool fly, float range)
    {
        LastEvent = "Stuck";
        NavigationRecording.Active?.Record(LastEvent, $"At {Svc.Objects.LocalPlayer?.Position} on the way to {dest}");
        if (NavigationPreferences.Current.Movement.RetryOnStall && Svc.Objects.LocalPlayer is { } player &&
            stallRetries.TryAgain(player.Position))
            MoveTo(dest, fly, range, true);
    }

    private void OnRepath(Vector3 dest, bool fly, float range)
    {
        LastEvent = "Replan requested";
        NavigationRecording.Active?.Record(LastEvent, $"{dest}");
        var request = new Request(dest, fly ? Mode.Fly : Mode.Walk, range);
        if (!delivery.Defer(request)) Start(request, true);
    }

    private void OnTilesRebuilt(IReadOnlyList<(Vector2 Min, Vector2 Max)> tiles, IReadOnlyList<Vector3> changes) =>
        delivery.RecordRebuild(tiles);

    public void Update()
    {
        if (!delivery.NeedsUpdate) return;
        if (delivery.Deliver(this, out var preserveRecovery, territory.Ground?.CollisionVersion(), Environment.TickCount64,
                territory.UpdatingGate) is { } retry)
        {
            if (retry.GateDeadline != 0) NavigationRecording.Active?.Record("Retrying after ground update");
            Start(retry, preserveRecovery);
        }
        else if (delivery.Active)
            territory.ExpediteGateCheck();
    }

    void IReceiver.Completed() => Svc.Log.Information("Pathfinding complete");

    void IReceiver.Follow(List<Waypoint> route, bool planar, float range, bool canRetry, bool resetRecovery)
    {
        if (resetRecovery) follower.BeginNewMove(openGates);
        LastEvent = route.Count == 0 ? "Empty route" : "Route accepted";
        NavigationRecording.Active?.Record(LastEvent, $"{route.Count} points");
        if (route.Count == 0) LastFailure = "No route found";
        if (route is GroundRoute { ArrivalYaw: not null }) canRetry = false;
        follower.Move(route, planar, range, canRetry);
    }

    void IReceiver.MissingJump(Vector3 destination)
    {
        LastFailure = $"No jump to {destination} found";
        Svc.Log.Error(LastFailure);
    }

    void IReceiver.Revalidate(IReadOnlyList<(Vector2 Min, Vector2 Max)> tiles) => follower.CheckRebuiltTiles(tiles, []);

    void IReceiver.Failed(Exception error)
    {
        LastFailure = error.GetBaseException().Message;
        NavigationRecording.Active?.Record("Planning failed", error.GetBaseException().GetType().Name);
        Svc.Chat.Print(L.F($"[{Svc.PluginInterface.Manifest.Name}] Failed to find path"));
        Svc.Log.Error(error, "Failed to find path");
    }

    public bool MoveTo(Vector3 dest, bool fly, float range = 0, bool repath = false, bool openGates = false) =>
        Start(new(dest, fly ? Mode.Fly : Mode.Walk, range) { OpenGates = openGates && !fly }, repath);

    internal bool DropTo(Vector3 dest) => Start(new(dest, Mode.Walk, 0) { Direct = true, OpenGates = true }, false);

    internal bool RideAround(Vector3 position) => Start(new(position, Mode.RideAround, 0), false);

    public bool JumpTo(Vector3 dest) => Start(new(dest, Mode.Jump, 0), false);

    internal bool FollowDirect(List<Waypoint> route, bool planar, bool canRetry = false)
    {
        if (!delivery.TakeOver()) return false;
        rideAround = false;
        openGates = false;
        stallRetries.Reset();
        follower.BeginNewMove();
        follower.Move(route, planar, 0, canRetry);
        return true;
    }

    private bool Start(Request request, bool repath)
    {
        delivery.DiscardRetired();
        if (delivery.Closed) return false;
        if (TaskInProgress)
        {
            Svc.Log.Error("Pathfinding task is in progress...");
            return false;
        }

        if (repath) follower.PreserveTransferAttempts();
        else
        {
            stallRetries.Reset();
            rideAround = request.Mode == Mode.RideAround;
            openGates = request.OpenGates;
            follower.BeginNewMove(openGates);
        }

        var ground = request is { Mode: Mode.Walk, Direct: false } && territory.HasDutyGates
            ? territory.Ground?.CollisionVersion() : null;
        delivery.Begin(request, territory.CurrentLoadToken, repath, ground);
        return true;
    }

    private Task<List<Waypoint>> Plan(Request request, CancellationToken token) =>
        territory.PlanOnFreshCollision(() => PlanRoute(request, token), token);

    private Task<List<Waypoint>> PlanRoute(Request request, CancellationToken token)
    {
        delivery.ForgetRebuilds();
        var (dest, mode, range) = request;
        if (mode == Mode.Jump)
        {
            var sprintReady = GroundMovement.SprintReady();
            Svc.Log.Info($"Queueing jump-to {dest:f3}");
            return territory.QueryGroundJump(Svc.Objects.LocalPlayer?.Position ?? default, dest, sprintReady, token);
        }

        var fly = mode == Mode.Fly;
        var tolerance = range > 0 ? $" within {range}y" : "";
        Svc.Log.Info($"Queueing {(fly ? "fly" : "move")}-to {dest:f3}{tolerance}");
        NavigationRecording.Active?.Record("Movement request", $"{mode} {Svc.Objects.LocalPlayer?.Position} -> {dest}{tolerance}");
        var excluded = follower.SnapshotFailedTransfers();
        return territory.QueryOwnGroundPath(Svc.Objects.LocalPlayer?.Position ?? default, dest, fly, range,
            excluded.Snapshot, excluded.Transfers, excluded.RetryFailedTransfer, excluded.Exhausted, token, rideAround: rideAround,
            approachGate: mode == Mode.Walk && range == 0 && !openGates && territory.HasDutyGates, useJumps: follower.UseJumps,
            jumpsRequested: follower.JumpsRequested, openGates: openGates);
    }

    internal async Task<GroundRoute?> PlanFacingWalk(Vector3 destination, float yaw, CancellationToken token)
    {
        var from = Svc.Objects.LocalPlayer?.Position ?? throw new InvalidOperationException("Local player is unavailable.");
        var result = await territory.QueryFacingWalk(from, destination, token);
        if (result is not GroundRoute { Count: > 0 } path || Vector2.DistanceSquared(
                new(path[^1].Position.X, path[^1].Position.Z), new(destination.X, destination.Z)) > 0.0001f ||
            MathF.Abs(path[^1].Position.Y - destination.Y) > GroundRoute.ArrivalHeightTolerance)
            return null;
        path[^1] = path[^1] with { Position = destination };
        path.ArrivalYaw = yaw;
        return path;
    }
}
