using MappingTheRealm.Ground;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed record TransferTotals(int Drop, int Jump, int Walk, int Standing, int Sprint, int Links)
{
    internal int Jumps => Jump + Walk + Standing + Sprint;

    internal static TransferTotals Count(NavWorld world)
    {
        System.Span<int> counts = stackalloc int[(int)TransferKind.Link + 1];
        counts.Clear();
        foreach (var tile in world.Tiles)
            foreach (var kind in tile.Transfers.Kind)
                if ((int)kind < counts.Length) counts[(int)kind]++;
        return new(counts[0], counts[1], counts[2], counts[3], counts[4], counts[5]);
    }
}

internal readonly record struct GroundStatistics(string File, int Workers, int Reused, int TransfersOnly,
    int Rebuilt, int Failed, bool WithJumps, TransferTotals? Transfers);

public sealed partial class GroundMeshManager
{
    internal object? GenerationId => session?.GenerationId;
    internal bool HasArchive => session is { CacheFinished: true, Total: > 0 };
    internal GroundArchive? Archive => session is { CacheFinished: true, Total: > 0 } s
        ? new(s.CacheFile, s.Territory, s.State.Hash, s.SceneHash, s.WithJumps, s.Reachable, s.Store?.Count ?? s.Total)
        : null;

    internal GroundStatistics Statistics
    {
        get
        {
            if (session is not { } s) return default;
            lock (s.Gate)
                return new(s.CacheFile, s.WalkReadySeconds >= 0 ? s.JumpWorkers : s.Workers, s.ReusedAll, s.MeshOnly, s.Rebuilt,
                    s.Failed.Count, s.WithJumps, s.Totals);
        }
    }
}
