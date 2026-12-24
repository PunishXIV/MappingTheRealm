using System.Diagnostics;
using System.Numerics;
using MappingTheRealm.Ground.Search;

namespace MappingTheRealm.Ground.Build;

public static class PerchFilter
{
    public sealed record Result(int Candidates, int RestoredSeed, int RestoredPairwise, int RestoredShortcut, int Junk,
        int RemovedDrop, int RemovedJump, int RemovedWalkJump, int RemovedStandingJump, int RemovedSprintJump,
        int Searches, int NodeLimitHits, double WallSeconds, double CpuSeconds);
    private const int SearchNodeLimit = 150_000;
    private readonly record struct Link(int From, int To, int Tile, int Index, long FromPoly, long ToPoly);
    private readonly record struct CheckedPair(Vector3 A, Vector3 B);

    private sealed class Filter(bool[][] removed)
    {
        public bool Allows(int tile, int index) => !removed[tile][index];
    }

    private sealed class PairBatch(NavWorld world, Func<int, int, bool> allowed, int workers)
    {
        private readonly record struct Route(bool Found, bool Limit, double Length);
        private struct Pair
        {
            public long Key;
            public long From, To;
            public Vector3 A, B;
            public Route Full;
            public bool Kept, Limited, CachedFull, CachedKept;
        }

        private readonly Dictionary<long, Route> before = [];
        private readonly Dictionary<long, bool> after = [];
        private readonly PolyanyaSearch[] searches = Enumerable.Range(0, workers).Select(_ => new PolyanyaSearch(SearchNodeLimit) { UseNarrowWalks = false, Detail = PolyanyaSearch.ResultDetail.Length }).ToArray();
        private readonly Pair[] pending = new Pair[workers == 1 ? 1 : 128];
        private int count, next;
        public int Searches { get; private set; }
        public int NodeHits { get; private set; }

        public void Invalidate() => after.Clear();

        public bool Add(long key, long from, long to, Vector3 a, Vector3 b)
        {
            ref var pair = ref pending[count++];
            pair = new() { Key = key, From = from, To = to, A = a, B = b };
            pair.CachedFull = before.TryGetValue(key, out pair.Full);
            pair.CachedKept = after.TryGetValue(key, out pair.Kept);
            return count < pending.Length || Flush();
        }

        private void Work(int worker)
        {
            var search = searches[worker];
            int i;
            while ((i = Interlocked.Increment(ref next)) < count)
            {
                ref var pair = ref pending[i];
                if (!pair.CachedFull)
                {
                    var path = search.Find(world, pair.A, pair.From, pair.B, pair.To, null);
                    pair.Full = new(path.Found, path.Stats.NodeLimitHit, path.Length);
                }
                if (pair.Full.Found && !pair.Full.Limit && !pair.CachedKept)
                {
                    var bound = pair.Full.Length + 6;
                    var kept = search.Find(world, pair.A, pair.From, pair.B, pair.To, allowed, bound);
                    pair.Limited = kept.Stats.NodeLimitHit;
                    pair.Kept = kept.Found && !pair.Limited && kept.Length <= bound;
                }
                if (!pair.Kept)
                {
                    Interlocked.Exchange(ref next, count);
                    return;
                }
            }
        }

        public bool Flush()
        {
            if (count == 0) return true;
            next = -1;
            if (count < 8 || searches.Length == 1) Work(0);
            else Parallel.For(0, searches.Length, Work);
            var length = count;
            count = 0;
            for (var i = 0; i < length; i++)
            {
                ref var pair = ref pending[i];
                if (!pair.CachedFull)
                {
                    Searches++;
                    if (pair.Full.Limit) NodeHits++;
                    before[pair.Key] = pair.Full;
                }
                if (!pair.Full.Found || pair.Full.Limit) return false;
                if (!pair.CachedKept)
                {
                    Searches++;
                    if (pair.Limited) NodeHits++;
                    after[pair.Key] = pair.Kept;
                }
                if (!pair.Kept) return false;
            }
            return true;
        }
    }

    public static Result Run(List<(int X, int Z, NavTile? Tile)> output, IReadOnlyList<Vector3>? seeds, int workers = 1)
    {
        var wall = Stopwatch.StartNew();
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var tiles = new List<((int X, int Z) Tile, NavTile Mesh)>();
        for (var i = 0; i < output.Count; i++)
            if (output[i].Tile is { } mesh) tiles.Add(((output[i].X, output[i].Z), mesh));
        if (tiles.Count == 0) return new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, wall.Elapsed.TotalSeconds, (process.TotalProcessorTime - cpu).TotalSeconds);
        var builder = new WorldBuilder(new BuilderSettings().SeamHeightTolerance);
        builder.Add(tiles);
        var world = builder.World!;
        var pieces = new WalkingPieces(world, includeWalks: false);
        var count = pieces.PieceCount;
        var minX = new float[count]; var maxX = new float[count];
        var minZ = new float[count]; var maxZ = new float[count];
        var area = new double[count];
        Array.Fill(minX, float.PositiveInfinity); Array.Fill(minZ, float.PositiveInfinity);
        Array.Fill(maxX, float.NegativeInfinity); Array.Fill(maxZ, float.NegativeInfinity);
        var incoming = new List<int>[count]; var outgoing = new List<int>[count];
        var links = new List<Link>();
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var tile = world.Tiles[t];
            var transfers = tile.Transfers;
            for (var p = 0; p < tile.PolyCount; p++)
            {
                var from = pieces.PieceOf(PolyRef.Make(t, p));
                double twice = 0;
                for (var e = tile.PolyStart[p]; e < tile.PolyStart[p + 1]; e++)
                {
                    var next = e + 1 < tile.PolyStart[p + 1] ? e + 1 : tile.PolyStart[p];
                    var a = tile.PolyVerts[e]; var b = tile.PolyVerts[next];
                    minX[from] = MathF.Min(minX[from], tile.X[a]); maxX[from] = MathF.Max(maxX[from], tile.X[a]);
                    minZ[from] = MathF.Min(minZ[from], tile.Z[a]); maxZ[from] = MathF.Max(maxZ[from], tile.Z[a]);
                    twice += (double)tile.X[a] * tile.Z[b] - (double)tile.X[b] * tile.Z[a];
                }
                area[from] += Math.Abs(twice) / 2;
                for (var i = transfers.PolyStart[p]; i < transfers.PolyStart[p + 1]; i++)
                {
                    var landingTile = world.LandingTile[t][i];
                    if (landingTile < 0) throw new InvalidDataException($"Unresolved transfer {tile.Id}/{i}");
                    var to = pieces.PieceOf(PolyRef.Make(landingTile, transfers.LandingPoly[i]));
                    var index = links.Count;
                    links.Add(new Link(from, to, t, i, PolyRef.Make(t, p), PolyRef.Make(landingTile, transfers.LandingPoly[i])));
                    (outgoing[from] ??= new List<int>()).Add(index);
                    (incoming[to] ??= new List<int>()).Add(index);
                }
            }
        }
        var large = new bool[count]; var junk = new bool[count];
        for (var p = 0; p < count; p++)
        {
            var extent = MathF.Max(maxX[p] - minX[p], maxZ[p] - minZ[p]);
            large[p] = extent >= 5;
            junk[p] = extent < 1 && area[p] < 1;
        }
        var possible = new bool[count];
        for (var i = 0; i < links.Count; i++) if (large[links[i].From]) possible[links[i].To] = true;
        var candidates = 0;
        for (var p = 0; p < count; p++)
        {
            junk[p] &= possible[p];
            if (junk[p]) candidates++;
        }
        var restoredSeed = 0;
        if (seeds is not null)
        {
            for (var i = 0; i < seeds.Count; i++)
                if (builder.Locator!.Nearest(seeds[i], new Vector2(3), 3, out var poly, out var near)
                    && Vector3.Distance(seeds[i], near) <= 3)
                {
                    var p = pieces.PieceOf(poly);
                    if (junk[p]) { junk[p] = false; restoredSeed++; }
                }
        }
        var restoredPairwise = RestorePairwise(links, outgoing, junk);
        var removed = new bool[world.Tiles.Count][];
        for (var t = 0; t < removed.Length; t++) removed[t] = new bool[world.Tiles[t].Transfers.Count];
        SetRemoved(links, junk, removed);
        var filter = new Filter(removed);
        var batch = new PairBatch(world, filter.Allows, Math.Clamp(workers, 1, 4));
        var queue = new int[count]; var reverseSeen = new int[count]; var forwardSeen = new int[count];
        var entries = new List<int>(); var exits = new List<int>(); var checkedPairs = new List<CheckedPair>();
        var pairCells = new Dictionary<long, int>(); var pairNext = new List<int>();
        var restoredShortcut = 0; var stamps = 0;
        var dirty = (bool[])junk.Clone();
        for (var round = 0; ; round++)
        {
        for (var pass = 1; ; pass++)
        {
            var changed = false;
            for (var p = 0; p < count; p++)
            {
                if (!junk[p] || !dirty[p]) continue;
                dirty[p] = false;
                entries.Clear(); exits.Clear(); checkedPairs.Clear(); pairCells.Clear(); pairNext.Clear();
                var stamp = ++stamps;
                reverseSeen[p] = stamp; queue[0] = p;
                var tail = 1;
                for (var head = 0; head < tail; head++)
                {
                    var at = queue[head];
                    if (incoming[at] is not { } adjacent) continue;
                    for (var i = 0; i < adjacent.Count; i++)
                    {
                        var index = adjacent[i]; var from = links[index].From;
                        if (!junk[from]) { entries.Add(index); continue; }
                        if (reverseSeen[from] == stamp) continue;
                        reverseSeen[from] = stamp; queue[tail++] = from;
                    }
                }
                forwardSeen[p] = stamp; queue[0] = p; tail = 1;
                for (var head = 0; head < tail; head++)
                {
                    var at = queue[head];
                    if (outgoing[at] is not { } adjacent) continue;
                    for (var i = 0; i < adjacent.Count; i++)
                    {
                        var index = adjacent[i]; var to = links[index].To;
                        if (!junk[to]) { exits.Add(index); continue; }
                        if (forwardSeen[to] == stamp) continue;
                        forwardSeen[to] = stamp; queue[tail++] = to;
                    }
                }
                var restore = false;
                for (var i = 0; i < entries.Count && !restore; i++)
                {
                    var entry = links[entries[i]];
                    var a = world.Tiles[entry.Tile].Transfers.Takeoff[entry.Index];
                    for (var j = 0; j < exits.Count; j++)
                    {
                        var exit = links[exits[j]];
                        var b = world.Tiles[exit.Tile].Transfers.Landing[exit.Index];
                        var (cx, cy, cz) = ((int)MathF.Floor(a.X * 2), (int)MathF.Floor(a.Y * 2), (int)MathF.Floor(a.Z * 2));
                        var duplicate = false;
                        for (var dx = -1; dx <= 1 && !duplicate; dx++)
                            for (var dy = -1; dy <= 1 && !duplicate; dy++)
                                for (var dz = -1; dz <= 1 && !duplicate; dz++)
                                    if (pairCells.TryGetValue(Cell(cx + dx, cy + dy, cz + dz), out var k))
                                        for (; k >= 0; k = pairNext[k])
                                            if (Vector3.DistanceSquared(a, checkedPairs[k].A) <= .25f
                                                && Vector3.DistanceSquared(b, checkedPairs[k].B) <= .25f)
                                            { duplicate = true; break; }
                        if (duplicate) continue;
                        var cell = Cell(cx, cy, cz);
                        pairNext.Add(pairCells.TryGetValue(cell, out var head) ? head : -1);
                        pairCells[cell] = checkedPairs.Count;
                        checkedPairs.Add(new CheckedPair(a, b));
                        var key = ((long)entries[i] << 32) | (uint)exits[j];
                        if (!batch.Add(key, entry.FromPoly, exit.ToPoly, a, b)) { restore = true; break; }
                    }
                }
                if (!restore && batch.Flush()) continue;
                MarkChains(p, links, incoming, outgoing, junk, dirty, queue, reverseSeen, ++stamps);
                batch.Invalidate();
                junk[p] = false; restoredShortcut++; changed = true;
                if (incoming[p] is { } enters)
                    for (var i = 0; i < enters.Count; i++)
                    {
                        var link = links[enters[i]];
                        removed[link.Tile][link.Index] = junk[link.From] || junk[link.To];
                    }
                if (outgoing[p] is { } leaves)
                    for (var i = 0; i < leaves.Count; i++)
                    {
                        var link = links[leaves[i]];
                        removed[link.Tile][link.Index] = junk[link.From] || junk[link.To];
                    }
            }
            if (!changed) break;
        }
            var chained = RestorePairwise(links, outgoing, junk);
            if (chained == 0) break;
            restoredPairwise += chained;
            SetRemoved(links, junk, removed);
            Array.Copy(junk, dirty, count);
            batch.Invalidate();
        }
        if (RestorePairwise(links, outgoing, (bool[])junk.Clone()) != 0)
            throw new InvalidDataException("Perch shortcut pass broke pairwise reachability");
        var cutKind = new int[Enum.GetValues<TransferKind>().Length];
        for (var i = 0; i < links.Count; i++)
        {
            var link = links[i];
            if (removed[link.Tile][link.Index]) cutKind[(int)world.Tiles[link.Tile].Transfers.Kind[link.Index]]++;
        }
        var byId = new Dictionary<int, int>(tiles.Count);
        for (var i = 0; i < output.Count; i++) if (output[i].Tile is { } tile) byId.Add(tile.Id, i);
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var tile = world.Tiles[t]; var old = tile.Transfers;
            var kept = new List<(int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly,
                Vector2 Direction, TransferKind Kind, float Cost, float FromRest)>(old.Count);
            for (var p = 0; p < tile.PolyCount; p++)
                for (var i = old.PolyStart[p]; i < old.PolyStart[p + 1]; i++)
                    if (!removed[t][i]) kept.Add((p, old.Takeoff[i], old.Landing[i], old.LandingTile[i], old.LandingPoly[i],
                        old.Direction[i], old.Kind[i], old.Cost[i], old.Rest[i]));
            if (kept.Count == old.Count) continue;
            var at = byId[tile.Id];
            output[at] = (output[at].X, output[at].Z, tile.WithTransfers(TileTransfers.Group(tile.PolyCount, kept)));
        }
        var remaining = 0;
        for (var p = 0; p < count; p++) if (junk[p]) remaining++;
        return new(candidates, restoredSeed, restoredPairwise, restoredShortcut, remaining,
            cutKind[(int)TransferKind.Drop], cutKind[(int)TransferKind.Jump], cutKind[(int)TransferKind.WalkJump],
            cutKind[(int)TransferKind.StandingJump], cutKind[(int)TransferKind.SprintJump], batch.Searches, batch.NodeHits,
            wall.Elapsed.TotalSeconds, (process.TotalProcessorTime - cpu).TotalSeconds);
    }

    private static void MarkChains(int p, List<Link> links, List<int>[] incoming, List<int>[] outgoing, bool[] junk, bool[] dirty,
        int[] queue, int[] seen, int stamp)
    {
        for (var direction = 0; direction < 2; direction++)
        {
            var adjacency = direction == 0 ? incoming : outgoing;
            seen[p] = stamp; queue[0] = p;
            var tail = 1;
            for (var head = 0; head < tail; head++)
            {
                if (adjacency[queue[head]] is not { } adjacent) continue;
                for (var i = 0; i < adjacent.Count; i++)
                {
                    var next = direction == 0 ? links[adjacent[i]].From : links[adjacent[i]].To;
                    if (!junk[next] || seen[next] == stamp) continue;
                    seen[next] = stamp; dirty[next] = true; queue[tail++] = next;
                }
            }
            stamp = -stamp;
        }
    }

    private static long Cell(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (uint)(z & 0x1FFFFF);

    private static void SetRemoved(List<Link> links, bool[] junk, bool[][] removed)
    {
        for (var i = 0; i < links.Count; i++)
        {
            var link = links[i];
            removed[link.Tile][link.Index] = junk[link.From] || junk[link.To];
        }
    }

    private static int RestorePairwise(List<Link> links, List<int>[] outgoing, bool[] junk)
    {
        var count = junk.Length;
        var normal = new bool[count]; var parent = new int[count]; var queue = new int[count];
        var restored = 0;
        while (true)
        {
            var changed = false;
            for (var x = 0; x < count; x++)
            {
                if (junk[x] || outgoing[x] is not { } first) continue;
                var entersJunk = false;
                for (var i = 0; i < first.Count; i++) if (junk[links[first[i]].To]) { entersJunk = true; break; }
                if (!entersJunk) continue;
                Array.Clear(normal); normal[x] = true; queue[0] = x;
                var tail = 1;
                for (var head = 0; head < tail; head++)
                {
                    var edges = outgoing[queue[head]];
                    if (edges is null) continue;
                    for (var i = 0; i < edges.Count; i++)
                    {
                        var to = links[edges[i]].To;
                        if (!junk[to] && !normal[to]) { normal[to] = true; queue[tail++] = to; }
                    }
                }
                Array.Fill(parent, -1); parent[x] = x; queue[0] = x; tail = 1;
                for (var head = 0; head < tail; head++)
                {
                    var from = queue[head]; var edges = outgoing[from];
                    if (edges is null) continue;
                    for (var i = 0; i < edges.Count; i++)
                    {
                        var to = links[edges[i]].To;
                        if (parent[to] >= 0) continue;
                        parent[to] = from;
                        if (junk[to]) { queue[tail++] = to; continue; }
                        if (normal[to]) continue;
                        for (var at = from; at != x; at = parent[at]) { junk[at] = false; restored++; }
                        changed = true; break;
                    }
                }
            }
            if (!changed) return restored;
        }
    }
}
