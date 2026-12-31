using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation.Movement;

internal sealed class RouteDelivery(Func<RouteDelivery.Request, CancellationToken, Task<List<Waypoint>>> plan)
{
    internal enum Mode { Walk, Fly, Jump, RideAround }
    internal readonly record struct Request(Vector3 Destination, Mode Mode, float Range)
    {
        internal long GateDeadline { get; init; }
        internal bool Direct { get; init; }
        internal bool OpenGates { get; init; }
    }
    internal readonly record struct Pending(Request Request, Task<List<Waypoint>> Path, CancellationTokenSource Cancellation);

    internal interface IReceiver
    {
        void Completed();
        void Follow(List<Waypoint> route, bool planar, float range, bool canRetry, bool resetRecovery);
        void MissingJump(Vector3 destination);
        void Revalidate(IReadOnlyList<(Vector2 Min, Vector2 Max)> tiles);
        void Failed(Exception error);
    }

    private readonly List<(Vector2 Min, Vector2 Max)> rebuilt = [];
    private CancellationTokenSource? owner;
    private CancellationToken load;
    private Task<List<Waypoint>>? path;
    private Request request;
    private Request? retry;
    private int revision;
    private bool replanning;
    private object? groundVersion;

    internal bool Closed { get; private set; }
    internal bool Active => owner != null;
    internal bool NeedsUpdate => path is { } pending && (pending.IsCompleted || load.IsCancellationRequested);
    internal bool Owns(Pending delivery) => owner == delivery.Cancellation;
    internal IReadOnlyList<(Vector2 Min, Vector2 Max)> Rebuilt => rebuilt;

    internal void Begin(Request next, CancellationToken territory, bool replan = false, object? groundVersion = null)
    {
        ObjectDisposedException.ThrowIf(Closed, this);
        if (Active) throw new InvalidOperationException("A route is already pending.");
        ++revision;
        var cancellation = new CancellationTokenSource();
        owner = cancellation;
        load = territory;
        request = next;
        this.groundVersion = groundVersion;
        replanning = replan;
        Task<List<Waypoint>> planned;
        try
        {
            planned = plan(next, cancellation.Token);
        }
        catch
        {
            if (owner == cancellation) Detach();
            cancellation.Dispose();
            throw;
        }

        if (owner == cancellation)
            path = planned;
        else
        {
            cancellation.Dispose();
            Observe(planned);
        }
    }

    internal bool DiscardRetired()
    {
        if (!load.IsCancellationRequested) return false;
        Cancel();
        return true;
    }

    internal Request? Deliver(IReceiver receiver, out bool preserveRecovery, object? currentGround = null, long now = 0,
        bool updatingGate = false)
    {
        preserveRecovery = true;
        if (DiscardRetired()) return null;
        if (groundVersion != null && currentGround != null && retry == null &&
            path is { IsCompletedSuccessfully: true, Result.Count: 0 })
        {
            if (request.GateDeadline == 0) request = request with { GateDeadline = now + 6000 };
            var changed = !ReferenceEquals(groundVersion, currentGround);
            if (now < request.GateDeadline || (updatingGate || changed) && now < request.GateDeadline + 6000)
            {
                if (!changed) return null;
                retry = request;
                return Finish(Claim());
            }
        }
        var current = Claim();
        Request? next;
        try
        {
            receiver.Completed();
            if (!Owns(current) || load.IsCancellationRequested) return null;

            var route = current.Path.Result;
            var move = current.Request;
            var retired = route is GroundRoute { Retired: true };
            if (retired)
            {
                preserveRecovery = replanning;
                if (!replanning || !retry.HasValue) retry = move;
            }
            else if (move.Mode == Mode.Jump && route.Count == 0)
                receiver.MissingJump(move.Destination);
            else
            {
                var straight = move.Direct && route.Count == 0;
                if (straight) route = [new(move.Destination)];
                var superseded = !replanning && retry.HasValue;
                if (superseded) retry = null;
                receiver.Follow(route, move.Mode != Mode.Fly, move.Range, move.Mode != Mode.Jump && !straight, superseded);
            }

            if (!retired && Owns(current) && !load.IsCancellationRequested && rebuilt.Count != 0)
                receiver.Revalidate(rebuilt);
        }
        catch (Exception error)
        {
            receiver.Failed(error);
        }
        finally
        {
            next = Finish(current);
        }
        return next;
    }

    internal Pending Claim()
    {
        if (path is not { IsCompleted: true } completed || owner == null)
            throw new InvalidOperationException("No route is ready.");
        path = null;
        return new(request, completed, owner);
    }

    internal void RecordRebuild(IReadOnlyList<(Vector2 Min, Vector2 Max)> tiles)
    {
        if (Active) rebuilt.AddRange(tiles);
    }

    internal void ForgetRebuilds() => rebuilt.Clear();

    internal bool Defer(Request request)
    {
        if (!Active) return false;
        retry = request;
        return true;
    }

    internal Request? Finish(Pending delivered)
    {
        if (delivered.Path.IsFaulted) _ = delivered.Path.Exception;
        delivered.Path.Dispose();
        delivered.Cancellation.Dispose();
        return Owns(delivered) ? Detach() : null;
    }

    internal void Close()
    {
        Closed = true;
        Cancel();
    }

    internal void Cancel() => TakeOver();

    internal bool TakeOver()
    {
        var current = ++revision;
        if (owner is not { } cancellation) return !Closed;
        var abandoned = path;
        Detach();
        try
        {
            cancellation.Cancel();
        }
        finally
        {
            if (abandoned != null)
            {
                cancellation.Dispose();
                Observe(abandoned);
            }
        }
        return !Closed && current == revision;
    }

    private static void Observe(Task<List<Waypoint>> task)
    {
        if (task.IsCompleted)
            _ = task.Exception;
        else
            _ = task.ContinueWith(static completed => { _ = completed.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private Request? Detach()
    {
        var next = load.IsCancellationRequested ? null : retry;
        owner = null;
        groundVersion = null;
        load = default;
        path = null;
        rebuilt.Clear();
        retry = null;
        return next;
    }
}
