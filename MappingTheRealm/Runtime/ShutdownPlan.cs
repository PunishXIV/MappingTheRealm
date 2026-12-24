using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;

namespace MappingTheRealm;

internal sealed class ShutdownPlan : IDisposable
{
    private List<Action>? steps = [];

    internal void Append(Action release) => steps!.Add(release);
    internal void Prepend(Action release) => steps!.Insert(0, release);

    internal T Own<T>(T service) where T : class, IDisposable
    {
        Prepend(service.Dispose);
        return service;
    }

    internal void Rollback(Exception startupFailure)
    {
        try { Dispose(); }
        catch (Exception cleanupFailure) { startupFailure.Data[this] = cleanupFailure; }
    }

    public void Dispose()
    {
        var pending = Interlocked.Exchange(ref steps, null);
        if (pending == null)
            return;

        List<Exception>? failures = null;
        foreach (var release in pending)
        {
            try { release(); }
            catch (Exception error) { (failures ??= []).Add(error); }
        }
        if (failures is { Count: 1 })
            ExceptionDispatchInfo.Throw(failures[0]);
        if (failures != null)
            throw new AggregateException(failures);
    }
}
