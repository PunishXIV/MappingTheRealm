using System;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal enum MeshWork { Loading, Updating, Building }

internal static class MeshActivity
{
    internal static float ZoneProgress(float flight, int meshed, float transfers, int total, bool ground, bool jumps)
    {
        flight = Math.Clamp(flight, 0, 1);
        if (!ground) return flight;
        var tiles = total > 0 ? (float)meshed / total : 0;
        return jumps ? (flight + tiles + transfers) / 3 : (flight + tiles) / 2;
    }

    internal static int BuildPercent(float zone, int completed = 0, int queued = 0) =>
        Math.Clamp((int)(100 * (completed + zone) / (completed + queued + 1)), 0, 99);

    internal static MeshWork Flight(int? changed, int total) => changed switch
    {
        0 => MeshWork.Loading,
        int count when count < total => MeshWork.Updating,
        _ => MeshWork.Building
    };

    internal static MeshWork Ground(bool loading, bool hasCache, bool changed, bool live)
    {
        if (live) return MeshWork.Updating;
        if (loading) return MeshWork.Loading;
        if (!hasCache) return MeshWork.Building;
        return changed ? MeshWork.Updating : MeshWork.Loading;
    }
}

internal sealed class TerritoryLoad : IDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private int completed;
    private int total;

    public TerritoryLoad(bool cacheOnly = false)
    {
        CacheOnly = cacheOnly;
        Token = lifetime.Token;
    }

    internal bool CacheOnly { get; }
    internal bool CacheMiss { get; private set; }
    internal bool CanBuild()
    {
        if (!CacheOnly || Finished) return true;
        CacheMiss = true;
        return false;
    }
    public CancellationToken Token { get; }

    public float Progress
    {
        get
        {
            int count = Volatile.Read(ref total);
            return count == 0 ? -1 : .99f * Volatile.Read(ref completed) / count;
        }
    }

    internal volatile MeshWork Work;

    public void Start(int tiles = 1, MeshWork work = MeshWork.Loading)
    {
        Work = work;
        Volatile.Write(ref total, tiles);
    }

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
