using System;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal sealed class TerritoryLoad : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private int completed;
    private int total;

    public TerritoryLoad() => Token = lifetime.Token;
    public CancellationToken Token { get; }

    public float Progress
    {
        get
        {
            int count = Volatile.Read(ref total);
            return count == 0 ? -1 : .99f * Volatile.Read(ref completed) / count;
        }
    }

    public void Start(int tiles = 1) => Volatile.Write(ref total, tiles);

    public void TileFinished()
    {
        Token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref completed);
    }

    public async Task PrepareAsync<T>(Func<T> prepare, Action<T> publish)
    {
        var result = await Task.Run(prepare, Token);
        Token.ThrowIfCancellationRequested();
        publish(result);
    }

    internal bool Finished { get; private set; }
    public void Finish()
    {
        Finished = true;
        Volatile.Write(ref total, 0);
    }
    public void Cancel() => lifetime.Cancel();
    public void Dispose() => lifetime.Dispose();
}
