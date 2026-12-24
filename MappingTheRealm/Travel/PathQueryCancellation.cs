using System;
using System.Linq;
using System.Threading;

namespace MappingTheRealm;

internal struct PathQueryOrigin
{
    private uint territory;
    private string? layout;

    internal void Check(uint current, string? readyLayout)
    {
        if (territory == 0) territory = current;
        if (current != 0 && current != territory)
            throw new InvalidOperationException("The territory changed during local pathfinding.");
        if (readyLayout == null) return;
        layout ??= readyLayout;
        if (layout != readyLayout)
            throw new InvalidOperationException("The layout changed during local pathfinding.");
    }
}

internal static class PathQueryCancellation
{
    internal static bool IsCancellation(Exception exception) => exception is OperationCanceledException ||
        (exception is AggregateException aggregate &&
         aggregate.Flatten().InnerExceptions is { Count: > 0 } causes &&
         causes.All(cause => cause is OperationCanceledException));

    internal static Exception ForRoute(Exception exception, CancellationToken routeToken) =>
        routeToken.IsCancellationRequested
            ? new OperationCanceledException("The route was stopped during a local navigation query.", exception, routeToken)
            : new InvalidOperationException("local navigation cancelled a path query while the route was still active.", exception);
}
