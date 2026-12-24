using System;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation.NavVolume;

internal static class FlightBatch
{
    internal static async Task<T?> FirstAsync<T>(int count, int workers, Func<int, int, CancellationToken, T?> search,
        CancellationToken token, Func<T, float>? excess = null) where T : class
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        T? winner = null;
        float best = float.PositiveInfinity;
        var gate = new object();
        var next = -1;
        var tasks = new Task[Math.Min(count, workers)];
        for (int i = 0; i < tasks.Length; i++)
        {
            int slot = i;
            tasks[i] = Task.Run(async () =>
            {
                try
                {
                    if (slot != 0) await Task.Delay(20, stop.Token).ConfigureAwait(false);
                    while (!stop.IsCancellationRequested)
                    {
                        int index = Interlocked.Increment(ref next);
                        if (index >= count) break;
                        var result = search(slot, index, stop.Token);
                        if (result == null) continue;
                        float score = excess?.Invoke(result) ?? 0;
                        lock (gate)
                        {
                            if (score >= best) continue;
                            if (winner == null && score > .5f) stop.CancelAfter(25);
                            best = score;
                            winner = result;
                        }
                        if (score <= .5f) stop.Cancel();
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch
                {
                    stop.Cancel();
                    throw;
                }
            });
        }
        await Task.WhenAll(tasks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return winner;
    }
}
