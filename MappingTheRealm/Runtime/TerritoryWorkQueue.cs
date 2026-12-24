using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal sealed class TerritoryWorkQueue(Func<Func<Task>, Task> dispatch, Action<Exception> report)
{
    private sealed class Ticket : TaskCompletionSource
    {
        internal Ticket() : base(TaskCreationOptions.RunContinuationsAsynchronously) { }
        internal Ticket? Previous, Next;
    }

    private readonly object gate = new();
    private Ticket? first, last;
    private bool occupied;
    private int searches, requests, running;
    private long lastTicks = -1;
    internal int Running => Volatile.Read(ref running);
    internal int Waiting => Math.Max(0, Volatile.Read(ref requests) - Running);
    internal double LastMilliseconds => Interlocked.Read(ref lastTicks) is var ticks && ticks >= 0
        ? TimeSpan.FromTicks(ticks).TotalMilliseconds : -1;

    internal int Searches => Volatile.Read(ref searches);

    internal Task<T> Search<T>(Func<CancellationToken, Task<T>> work, CancellationToken territory, CancellationToken caller,
        bool worker = false)
        => Run(work, true, territory, caller, worker: worker);

    internal Task<T> Exclusive<T>(Func<CancellationToken, Task<T>> work, CancellationToken territory, CancellationToken caller)
        => Run(work, false, territory, caller, measure: true);

    internal Task<T> Worker<T>(Func<CancellationToken, T> work, CancellationToken territory, CancellationToken caller)
        => Run(token => Task.Run(() => work(token), token), false, territory, caller, measure: true, worker: true);

    internal void Post(Func<CancellationToken, Task> work, CancellationToken token = default)
        => _ = ObserveAsync(work, token);

    private async Task ObserveAsync(Func<CancellationToken, Task> work, CancellationToken token)
    {
        try
        {
            await Run(async cancel =>
            {
                await work(cancel);
                return true;
            }, false, token, default);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { report(ex); }
    }

    private async Task<T> Run<T>(Func<CancellationToken, Task<T>> work, bool search,
        CancellationToken territory, CancellationToken caller, bool measure = false, bool worker = false)
    {
        using var linked = caller.CanBeCanceled && territory.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(territory, caller) : null;
        var token = linked?.Token ?? (caller.CanBeCanceled ? caller : territory);
        token.ThrowIfCancellationRequested();

        var ticket = Reserve();
        if (search) Interlocked.Increment(ref searches);
        if (measure || search) Interlocked.Increment(ref requests);
        try
        {
            if (ticket != null)
                await ticket.Task.WaitAsync(token).ConfigureAwait(false);

            T result = default!;
            async Task Execute()
            {
                token.ThrowIfCancellationRequested();
                if (!measure && !search)
                {
                    result = await work(token);
                    return;
                }
                Volatile.Write(ref running, 1);
                var start = Stopwatch.GetTimestamp();
                try { result = await work(token).ConfigureAwait(false); }
                finally
                {
                    Interlocked.Exchange(ref lastTicks, Stopwatch.GetElapsedTime(start).Ticks);
                    Volatile.Write(ref running, 0);
                }
            }
            await (worker ? Execute() : dispatch(Execute)).ConfigureAwait(false);
            return result;
        }
        finally
        {
            if (measure || search) Interlocked.Decrement(ref requests);
            if (search) Interlocked.Decrement(ref searches);
            Leave(ticket);
        }
    }

    private Ticket? Reserve()
    {
        lock (gate)
        {
            if (!occupied)
            {
                occupied = true;
                return null;
            }

            var ticket = new Ticket { Previous = last };
            if (last == null) first = ticket;
            else last.Next = ticket;
            last = ticket;
            return ticket;
        }
    }

    private void Leave(Ticket? ticket)
    {
        Ticket next;
        lock (gate)
        {
            if (ticket != null && (ticket == first || ticket.Previous != null))
            {
                Unlink(ticket);
                return;
            }
            if (first == null)
            {
                occupied = false;
                return;
            }

            next = first;
            Unlink(next);
        }
        next.SetResult();
    }

    private void Unlink(Ticket ticket)
    {
        if (ticket.Previous == null) first = ticket.Next;
        else ticket.Previous.Next = ticket.Next;
        if (ticket.Next == null) last = ticket.Previous;
        else ticket.Next.Previous = ticket.Previous;
        ticket.Previous = ticket.Next = null;
    }
}
