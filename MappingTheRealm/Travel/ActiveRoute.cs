using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm;

internal class RouteFailure(string code, string message) : InvalidOperationException(message)
{
    internal string Code { get; } = code;
}

internal sealed class RouteQueue
{
    private readonly List<ActiveRoute> routes = [];

    internal ActiveRoute? Current { get { lock (routes) return routes.FirstOrDefault(); } }

    internal Task Enqueue(ActiveRoute next, bool replace, bool wait)
    {
        ActiveRoute[] replaced;
        lock (routes)
        {
            next.Cancellation.Token.ThrowIfCancellationRequested();
            if (routes.Count > 0 && !wait && !(replace && routes.All(r => r.Owner == next.Owner)))
                throw new RouteFailure("Busy", "MappingTheRealm is already executing a route.");
            replaced = replace ? routes.Where(r => r.Owner == next.Owner).Reverse().ToArray() : [];
            routes.Add(next);
            if (routes.Count == 1) next.Ready.TrySetResult();
        }
        foreach (var route in replaced) route.Cancel();
        return next.Ready.Task.WaitAsync(next.Cancellation.Token);
    }

    internal void Release(ActiveRoute route)
    {
        lock (routes)
        {
            var first = routes.Count > 0 && ReferenceEquals(routes[0], route);
            routes.Remove(route);
            route.Finished.TrySetResult();
            if (first && routes.Count > 0) routes[0].Ready.TrySetResult();
        }
    }

    internal Task StopAsync(string owner)
    {
        ActiveRoute[] owned;
        lock (routes) owned = routes.Where(r => r.Owner == owner).Reverse().ToArray();
        return Task.WhenAll(owned.Select(r => r.StopAsync(owner)));
    }

    internal void StopAll()
    {
        ActiveRoute[] snapshot;
        lock (routes) snapshot = routes.AsEnumerable().Reverse().ToArray();
        foreach (var route in snapshot) route.Cancel();
    }
}

internal sealed record ActiveRoute(string Owner, CancellationTokenSource Cancellation)
{
    internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal async Task<T> RunAsync<T>(Func<bool, Task> pauseAutomation, Func<Task<T>> execute)
    {
        Cancellation.Token.ThrowIfCancellationRequested();
        try
        {
            await pauseAutomation(true);
            Cancellation.Token.ThrowIfCancellationRequested();
            return await execute();
        }
        finally
        {
            await pauseAutomation(false);
        }
    }

    internal Task StopAsync(string? caller)
    {
        if (caller != Owner) return Task.CompletedTask;
        Cancel();
        return Finished.Task;
    }

    internal void Cancel()
    {
        try { Cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
