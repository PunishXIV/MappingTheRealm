using System.Buffers;
using System.Numerics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Ground.Build;

public sealed class Connectivity
{
    public static readonly (int di, int dj)[] Directions = [(1, 0), (-1, 0), (0, 1), (0, -1)];

    public int[] Link { get; }
    public int[] Region { get; }
    public int RegionCount { get; }
    public int DroppedRegions { get; private init; }

    private Connectivity(int[] link, int[] region, int regionCount) => (Link, Region, RegionCount) = (link, region, regionCount);

    public static Connectivity Build(SampleGrid grid, BodyQueries body, BodyParams bodyParams, BuilderSettings settings, int maxParallelism = -1,
        CancellationToken cancel = default) => Build(grid, body, bodyParams, settings, maxParallelism, null, null, cancel);

    internal static Connectivity Build(SampleGrid grid, BodyQueries body, BodyParams bodyParams, BuilderSettings settings, int maxParallelism,
        int[]? moveTarget, bool[]? moveFree, CancellationToken cancel)
    {
        var link = new int[grid.SampleCount * 4];
        Array.Fill(link, -1);
        var size = grid.Size;
        Parallel.For(0, size, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = maxParallelism }, j =>
        {
            var scratch = new List<float>();
            for (var i = 0; i < size; i++)
            {
                var c = j * size + i;
                if (i + 1 < size)
                    LinkColumns(grid, body, bodyParams, link, c, c + 1, 0, 1, scratch, moveTarget, moveFree);
                if (j + 1 < size)
                    LinkColumns(grid, body, bodyParams, link, c, c + size, 2, 3, scratch, moveTarget, moveFree);
            }
        });
        var (region, count) = GrowRegions(grid, link);
        var grown = count;
        if (settings.DropInsideSolids)
            (region, count) = DropRegionsInsideSolids(grid, body, bodyParams, settings.InsideSolidReach, region, count);
        return new(link, region, count) { DroppedRegions = grown - count };
    }

    private static void LinkColumns(SampleGrid grid, BodyQueries body, BodyParams bodyParams, int[] link, int a, int b, int dir, int back,
        List<float> scratch, int[]? moveTarget, bool[]? moveFree)
    {
        var known = grid.KnownTarget;
        for (var s = grid.ColumnStart[a]; s < grid.ColumnStart[a + 1]; s++)
        {
            if (!grid.Walkable[s])
                continue;
            var best = -1;
            var bestDh = float.MaxValue;
            for (var t = grid.ColumnStart[b]; t < grid.ColumnStart[b + 1]; t++)
            {
                var dh = MathF.Abs(grid.Height[t] - grid.Height[s]);
                if (grid.Walkable[t] && dh <= bodyParams.StepHeight && dh < bestDh)
                    (best, bestDh) = (t, dh);
            }
            if (best < 0 || link[best * 4 + back] >= 0)
                continue;
            var slot = s * 2 + (dir >> 1);
            var free = known != null && known[slot] == best ? grid.KnownFree![slot] : MoveFree(grid, body, bodyParams, s, best, scratch);
            if (moveTarget != null)
                (moveTarget[slot], moveFree![slot]) = (best, free);
            if (!free)
                continue;
            link[s * 4 + dir] = best;
            link[best * 4 + back] = s;
        }
    }

    private const float SubStep = 0.05f;

    private static bool MoveFree(SampleGrid grid, BodyQueries body, BodyParams bodyParams, int s, int t, List<float> scratch)
    {
        var p = grid.Position(s);
        var q = grid.Position(t);
        if (body.Clear((p + q) * 0.5f, grid.Spacing * 0.5f + MathF.Abs(q.Y - p.Y) * 0.5f))
            return true;
        return Walk(body, bodyParams, p, q, scratch, grid.Bridge[t]) && Walk(body, bodyParams, q, p, scratch, grid.Bridge[s]);
    }

    internal static bool CanWalkBridge(BodyQueries body, BodyParams bodyParams, Vector3 ground, Vector3 bridge, List<float> scratch)
        => Walk(body, bodyParams, ground, bridge, scratch, true) && Walk(body, bodyParams, bridge, ground, scratch, false);

    private static bool Walk(BodyQueries body, BodyParams bodyParams, Vector3 from, Vector3 to, List<float> scratch, bool bridgeDestination,
        bool requireSupport = false)
    {
        var steps = Math.Max(1, (int)MathF.Ceiling(new Vector2(to.X - from.X, to.Z - from.Z).Length() / SubStep));
        var feet = from;
        for (var k = 1; k <= steps; k++)
        {
            var next = new Vector3(from.X + (to.X - from.X) * k / steps, feet.Y, from.Z + (to.Z - from.Z) * k / steps);
            if (!body.SweepClear(feet, next))
                return false;
            var supported = body.HighestSupport(next, bodyParams.StepHeight, out var h);
            if (requireSupport && !supported) return false;
            if (requireSupport && !body.Clear(next with { Y = h })) return false;
            feet = supported || body.HeldPastEdge(next, scratch, out h)
                || (bridgeDestination && body.HeldPastEdgeWithoutSteep(next, scratch, out h))
                ? next with { Y = h } : next;
        }
        return MathF.Abs(feet.Y - to.Y) <= 0.02f;
    }

    internal static bool SupportedWalk(BodyQueries body, BodyParams bp, Vector3 a, Vector3 b, List<float> scratch) =>
        Walk(body, bp, a, b, scratch, false, requireSupport: true) && Walk(body, bp, b, a, scratch, false, requireSupport: true);

    private static (int[] region, int count) DropRegionsInsideSolids(SampleGrid grid, BodyQueries body, BodyParams bodyParams, float reach, int[] region, int count)
    {
        var members = new List<int>[count];
        for (var r = 0; r < count; r++)
            members[r] = [];
        for (var s = 0; s < grid.SampleCount; s++)
            if (region[s] >= 0)
                members[region[s]].Add(s);
        var remap = new int[count];
        var kept = 0;
        for (var r = 0; r < count; r++)
        {
            var m = members[r];
            var probes = Math.Min(5, m.Count);
            var inside = true;
            for (var k = 0; k < probes && inside; k++)
            {
                var s = m[probes == 1 ? 0 : k * (m.Count - 1) / (probes - 1)];
                inside = body.InsideSolid(grid.Position(s) + new Vector3(0, bodyParams.CenterHeight, 0), reach);
            }
            remap[r] = inside ? -1 : kept++;
        }
        if (kept == count)
            return (region, count);
        for (var s = 0; s < grid.SampleCount; s++)
            if (region[s] >= 0)
                region[s] = remap[region[s]];
        return (region, kept);
    }

    private static (int[] region, int count) GrowRegions(SampleGrid grid, int[] link)
    {
        var region = new int[grid.SampleCount];
        Array.Fill(region, -1);
        var columnSample = ArrayPool<int>.Shared.Rent(grid.ColumnCount);
        var columnStamp = ArrayPool<int>.Shared.Rent(grid.ColumnCount);
        Array.Fill(columnStamp, -1, 0, grid.ColumnCount);
        var queue = new Queue<int>();
        var count = 0;
        for (var seed = 0; seed < grid.SampleCount; seed++)
        {
            if (!grid.Walkable[seed] || region[seed] >= 0)
                continue;
            var id = count++;
            Claim(seed);
            while (queue.Count > 0)
            {
                var s = queue.Dequeue();
                for (var d = 0; d < 4; d++)
                {
                    var t = link[s * 4 + d];
                    if (t >= 0 && region[t] < 0 && CanJoin(t))
                        Claim(t);
                }
            }

            void Claim(int s)
            {
                region[s] = id;
                var c = grid.SampleColumn[s];
                columnStamp[c] = id;
                columnSample[c] = s;
                queue.Enqueue(s);
            }

            bool CanJoin(int t)
            {
                var c = grid.SampleColumn[t];
                if (columnStamp[c] == id)
                    return false;
                var (i, j) = (c % grid.Size, c / grid.Size);
                for (var d = 0; d < 4; d++)
                {
                    var (ni, nj) = (i + Directions[d].di, j + Directions[d].dj);
                    if (ni < 0 || nj < 0 || ni >= grid.Size || nj >= grid.Size)
                        continue;
                    var nc = nj * grid.Size + ni;
                    if (columnStamp[nc] == id && link[t * 4 + d] != columnSample[nc])
                        return false;
                }
                return true;
            }
        }
        ArrayPool<int>.Shared.Return(columnSample);
        ArrayPool<int>.Shared.Return(columnStamp);
        return (region, count);
    }
}
