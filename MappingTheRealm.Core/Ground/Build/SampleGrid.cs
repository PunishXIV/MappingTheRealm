using System.Buffers;
using System.Numerics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Ground.Build;

public sealed record BuilderSettings(
    float TileSize = 64,
    float Spacing = 0.25f,
    float RefineTolerance = 0.01f,
    float SimplifyTolerance = 0.15f,
    float WallInset = 0.08f,
    float MaxRise = 1.40f,
    float SeamHeightTolerance = 0.56f,
    float SeamHeightError = 0.05f,
    bool DropInsideSolids = true,
    float InsideSolidReach = 16,
    bool Transfers = false)
{
    public int Size => (int)MathF.Round(TileSize / Spacing);

    public float SoupMargin => MathF.Max(2, InsideSolidReach);
}

public sealed class SampleGrid
{
    public int TileX { get; }
    public int TileZ { get; }
    public int Size { get; }
    public float Spacing { get; }
    public float MinX { get; }
    public float MinZ { get; }
    public int[] ColumnStart { get; }
    public float[] Height { get; }
    public bool[] Walkable { get; }
    public bool[] Bridge { get; }
    public Vector2[] Offset { get; }
    public int[] SampleColumn { get; }
    internal int[]? KnownTarget { get; }
    internal bool[]? KnownFree { get; }

    public int SampleCount => Height.Length;
    public int ColumnCount => Size * Size;

    private SampleGrid(int tileX, int tileZ, int size, float spacing, float minX, float minZ, int[] columnStart, float[] height, bool[] walkable,
        Vector2[] offset, bool[] bridge, int[]? knownTarget = null, bool[]? knownFree = null)
    {
        (TileX, TileZ, Size, Spacing, MinX, MinZ) = (tileX, tileZ, size, spacing, minX, minZ);
        (ColumnStart, Height, Walkable, Offset, Bridge) = (columnStart, height, walkable, offset, bridge);
        (KnownTarget, KnownFree) = (knownTarget, knownFree);
        SampleColumn = new int[height.Length];
        for (var c = 0; c < columnStart.Length - 1; c++)
            for (var s = columnStart[c]; s < columnStart[c + 1]; s++)
                SampleColumn[s] = c;
    }

    internal SampleGrid WithoutKnownMoves() => new(TileX, TileZ, Size, Spacing, MinX, MinZ, ColumnStart, Height, Walkable, Offset, Bridge);

    public float CellX(int i) => MinX + (i + 0.5f) * Spacing;
    public float CellZ(int j) => MinZ + (j + 0.5f) * Spacing;
    public Vector3 Position(int sample)
    {
        var c = SampleColumn[sample];
        return new(CellX(c % Size) + Offset[sample].X, Height[sample], CellZ(c / Size) + Offset[sample].Y);
    }

    public static SampleGrid Build(BodyQueries body, BodyParams bodyParams, BuilderSettings settings, int tileX, int tileZ,
        float yMin, float yMax, int maxParallelism = -1, CancellationToken cancel = default) =>
        BuildForTile(body, bodyParams, settings, tileX, tileZ, yMin, yMax, maxParallelism, cancel).Grid;

    internal static (SampleGrid Grid, Connectivity? Connectivity) BuildForTile(BodyQueries body, BodyParams bodyParams,
        BuilderSettings settings, int tileX, int tileZ, float yMin, float yMax, int maxParallelism, CancellationToken cancel)
    {
        var size = settings.Size;
        var minX = tileX * settings.TileSize;
        var minZ = tileZ * settings.TileSize;
        var area = new Aabb(new(minX, yMin, minZ), new(minX + size * settings.Spacing, yMax, minZ + size * settings.Spacing));
        if (!body.AnyWalkable(area))
            return (new(tileX, tileZ, size, settings.Spacing, minX, minZ, new int[size * size + 1], [], [], [], []), null);
        var rowCounts = new int[size][];
        var rowHeights = new List<float>[size];
        var rowWalkable = new List<bool>[size];
        Parallel.For(0, size, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = maxParallelism }, j =>
        {
            var supports = new List<float>();
            var counts = new int[size];
            var heights = new List<float>(size);
            var walkable = new List<bool>(size);
            var z = minZ + (j + 0.5f) * settings.Spacing;
            for (var i = 0; i < size; i++)
            {
                var x = minX + (i + 0.5f) * settings.Spacing;
                body.Supports(x, z, yMin, yMax, supports);
                CollapseSteps(supports, bodyParams.StepHeight);
                counts[i] = supports.Count;
                foreach (var h in supports)
                {
                    heights.Add(h);
                    walkable.Add(body.Clear(new(x, h, z)));
                }
            }
            (rowCounts[j], rowHeights[j], rowWalkable[j]) = (counts, heights, walkable);
        });

        var columnStart = new int[size * size + 1];
        for (var j = 0; j < size; j++)
            for (var i = 0; i < size; i++)
                columnStart[j * size + i + 1] = columnStart[j * size + i] + rowCounts[j][i];
        var allHeights = new float[columnStart[^1]];
        var allWalkable = new bool[columnStart[^1]];
        var allOffset = new Vector2[columnStart[^1]];
        for (var j = 0; j < size; j++)
        {
            rowHeights[j].CopyTo(allHeights, columnStart[j * size]);
            rowWalkable[j].CopyTo(allWalkable, columnStart[j * size]);
        }
        Move(body, size, settings.Spacing, minX, minZ, columnStart, allHeights, allWalkable, allOffset, bodyParams.StepHeight);
        return Fringe(body, bodyParams, settings, tileX, tileZ, size, minX, minZ, yMin, yMax, columnStart, allHeights, allWalkable, allOffset, cancel);
    }

    private static Dictionary<int, List<float>> Slivers(BodyQueries body, BodyParams bodyParams, BuilderSettings settings, int size,
        float minX, float minZ, float yMin, float yMax)
    {
        var near = new Dictionary<int, List<float>>();
        var thin = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        var (reach, spacing) = (bodyParams.Radius, settings.Spacing);
        body.ThinWalkable(new Aabb(new(minX - reach, yMin, minZ - reach), new(minX + size * spacing + reach, yMax, minZ + size * spacing + reach)),
            spacing, thin);
        foreach (var (a, b, c) in thin)
        {
            var (lo, hi) = (Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
            int i0 = Math.Max(0, (int)MathF.Floor((lo.X - reach - minX) / spacing)), i1 = Math.Min(size - 1, (int)MathF.Floor((hi.X + reach - minX) / spacing));
            int j0 = Math.Max(0, (int)MathF.Floor((lo.Z - reach - minZ) / spacing)), j1 = Math.Min(size - 1, (int)MathF.Floor((hi.Z + reach - minZ) / spacing));
            for (var j = j0; j <= j1; j++)
                for (var i = i0; i <= i1; i++)
                {
                    var (distance, height) = Closest(new(minX + (i + 0.5f) * spacing, minZ + (j + 0.5f) * spacing), a, b, c);
                    if (distance > reach)
                        continue;
                    if (!near.TryGetValue(j * size + i, out var heights))
                        near[j * size + i] = heights = [];
                    var duplicate = false;
                    for (var k = 0; k < heights.Count; k++)
                        if (MathF.Abs(heights[k] - height) <= 0.01f)
                        {
                            duplicate = true;
                            break;
                        }
                    if (!duplicate)
                        heights.Add(height);
                }
        }
        foreach (var heights in near.Values)
            heights.Sort();
        return near;
    }

    private static (float Distance, float Height) Closest(Vector2 p, Vector3 a, Vector3 b, Vector3 c)
    {
        Vector2 a2 = new(a.X, a.Z), b2 = new(b.X, b.Z), c2 = new(c.X, c.Z);
        var area = (b2.X - a2.X) * (c2.Y - a2.Y) - (b2.Y - a2.Y) * (c2.X - a2.X);
        if (area != 0)
        {
            var u = ((b2.X - p.X) * (c2.Y - p.Y) - (b2.Y - p.Y) * (c2.X - p.X)) / area;
            var v = ((c2.X - p.X) * (a2.Y - p.Y) - (c2.Y - p.Y) * (a2.X - p.X)) / area;
            if (u >= 0 && v >= 0 && u + v <= 1)
                return (0, u * a.Y + v * b.Y + (1 - u - v) * c.Y);
        }
        var best = (Distance: float.MaxValue, Height: 0f);
        for (var edge = 0; edge < 3; edge++)
        {
            var (s, e) = edge switch { 0 => (a, b), 1 => (b, c), _ => (c, a) };
            Vector2 s2 = new(s.X, s.Z), d = new Vector2(e.X, e.Z) - s2;
            var t = d.LengthSquared() > 0 ? Math.Clamp(Vector2.Dot(p - s2, d) / d.LengthSquared(), 0, 1) : 0;
            var distance = Vector2.Distance(p, s2 + d * t);
            if (distance < best.Distance)
                best = (distance, s.Y + (e.Y - s.Y) * t);
        }
        return best;
    }

    private static (SampleGrid Grid, Connectivity? Connectivity) Fringe(
        BodyQueries body, BodyParams bodyParams,
        BuilderSettings settings, int tileX, int tileZ, int size, float minX, float minZ, float yMin, float yMax, int[] columnStart, float[] heights,
        bool[] walkable, Vector2[] offsets, CancellationToken cancel)
    {
        var step = bodyParams.StepHeight;
        var scratch = new List<float>();
        var outside = new Dictionary<(int, int), float[]>();
        var firstRing = ArrayPool<(int Start, int Count, bool Computed)>.Shared.Rent(size * size);
        Array.Clear(firstRing, 0, size * size);
        var firstRingOutside = new Dictionary<(int, int), (int Start, int Count, bool Computed)>();
        var ringEntries = new List<(float Plane, bool Clear, Vector2 Offset)>();
        var found = new List<(float Plane, bool Clear, Vector2 Offset)>();
        var added = new List<(int Column, float Height, Vector2 Offset, bool Bridge)>();
        var slivers = Slivers(body, bodyParams, settings, size, minX, minZ, yMin, yMax);
        for (var c = 0; c < size * size; c++)
        {
            int i = c % size, j = c / size;
            var first = added.Count;
            var ring = FirstRing(i, j);
            for (var k = ring.Start; k < ring.Start + ring.Count; k++)
            {
                var (h, clear, offset) = ringEntries[k];
                if (clear)
                    added.Add((c, h, offset, false));
            }
            foreach (var (di, dj) in Connectivity.Directions)
            {
                ring = FirstRing(i + di, j + dj);
                for (var k = ring.Start; k < ring.Start + ring.Count; k++)
                {
                    var h = ringEntries[k].Plane;
                    if (!AddedAtHeight(first, h) && Held(i, j, h) is { Clear: true } held)
                        added.Add((c, held.Plane, held.Offset, false));
                }
            }
            if (slivers.TryGetValue(c, out var near))
                foreach (var h in near)
                    if (!AddedAtHeight(first, h) && Held(i, j, h) is { Clear: true } held)
                        added.Add((c, held.Plane, held.Offset, false));
        }
        var bridges = new bool[heights.Length];
        Merge();
        var baseGrid = new SampleGrid(tileX, tileZ, size, settings.Spacing, minX, minZ, columnStart, heights, walkable, offsets, bridges);
        var baseTarget = new int[heights.Length * 2];
        Array.Fill(baseTarget, -1);
        var baseFree = new bool[heights.Length * 2];
        var baseConn = Connectivity.Build(baseGrid, body, bodyParams, settings, 1, baseTarget, baseFree, cancel);
        if (baseConn.RegionCount < 2)
            return Unchanged();
        added.Clear();
        var candidates = new List<(int Column, float Height, Vector2 Offset)>();
        var bestByPair = new Dictionary<long, (int Index, float Score)>();
        var regions = new List<int>(8);
        var costs = new List<float>(8);
        var supported = new sbyte[heights.Length];
        for (var c = 0; c < size * size; c++)
        {
            cancel.ThrowIfCancellationRequested();
            int i = c % size, j = c / size;
            bool? canBridge = null;
            for (var d = 0; d < 4 && canBridge != false; d++)
            {
                int ni = i + Connectivity.Directions[d].di, nj = j + Connectivity.Directions[d].dj;
                if (ni < 0 || nj < 0 || ni >= size || nj >= size)
                    continue;
                int nc = nj * size + ni;
                for (var s = columnStart[nc]; s < columnStart[nc + 1]; s++)
                {
                    var sourceRegion = baseConn.Region[s];
                    if (!walkable[s] || sourceRegion < 0 || GroundNear(i, j, heights[s]))
                        continue;
                    canBridge ??= HasOtherRegion(i, j, sourceRegion);
                    if (!canBridge.Value) break;
                    if (!Supported(s))
                        continue;
                    if (Held(i, j, heights[s], true, true) is not { Clear: true } held)
                        continue;
                    if (ExistingAtHeight(c, held.Plane))
                        continue;
                    var bridge = new Vector3(minX + (i + 0.5f) * settings.Spacing + held.Offset.X, held.Plane,
                        minZ + (j + 0.5f) * settings.Spacing + held.Offset.Y);
                    if (body.HeldPastEdge(bridge, scratch, out _))
                        continue;
                    regions.Clear();
                    costs.Clear();
                    var regionCount = 0;
                    for (var side = 0; side < 4; side++)
                    {
                        int ai = i + Connectivity.Directions[side].di, aj = j + Connectivity.Directions[side].dj;
                        if (ai < 0 || aj < 0 || ai >= size || aj >= size)
                            continue;
                        int ac = aj * size + ai;
                        for (var t = columnStart[ac]; t < columnStart[ac + 1]; t++)
                        {
                            if (!walkable[t] || baseConn.Region[t] < 0 || MathF.Abs(heights[t] - held.Plane) > step
                                || !Supported(t)
                                || !Connectivity.CanWalkBridge(body, bodyParams, baseGrid.Position(t), bridge, scratch))
                                continue;
                            var region = baseConn.Region[t];
                            var cost = Vector3.DistanceSquared(baseGrid.Position(t), bridge);
                            var r = 0;
                            while (r < regionCount && regions[r] != region) r++;
                            if (r == regionCount)
                            {
                                regions.Add(region);
                                costs.Add(cost);
                                regionCount++;
                            }
                            else if (cost < costs[r]) costs[r] = cost;
                        }
                    }
                    if (regionCount < 2) continue;
                    var candidate = candidates.Count;
                    candidates.Add((c, held.Plane, held.Offset));
                    for (var a = 0; a < regionCount; a++)
                        for (var b = a + 1; b < regionCount; b++)
                        {
                            var lo = Math.Min(regions[a], regions[b]);
                            var hi = Math.Max(regions[a], regions[b]);
                            var pair = ((long)lo << 32) | (uint)hi;
                            var score = MathF.Max(costs[a], costs[b]);
                            if (!bestByPair.TryGetValue(pair, out var best) || score < best.Score)
                                bestByPair[pair] = (candidate, score);
                        }
                }
            }
        }
        var keep = new bool[candidates.Count];
        foreach (var best in bestByPair.Values) keep[best.Index] = true;
        for (var k = 0; k < candidates.Count; k++)
            if (keep[k]) added.Add((candidates[k].Column, candidates[k].Height, candidates[k].Offset, true));
        if (added.Count == 0)
            return Unchanged();
        var remap = new int[heights.Length];
        for (var s = 0; s < remap.Length; s++)
            remap[s] = s;
        Merge(remap);
        var knownTarget = new int[heights.Length * 2];
        Array.Fill(knownTarget, -1);
        var knownFree = new bool[heights.Length * 2];
        for (var s = 0; s < remap.Length; s++)
            for (var k = 0; k < 2; k++)
                if (baseTarget[s * 2 + k] >= 0)
                    (knownTarget[remap[s] * 2 + k], knownFree[remap[s] * 2 + k]) = (remap[baseTarget[s * 2 + k]], baseFree[s * 2 + k]);
        ArrayPool<(int Start, int Count, bool Computed)>.Shared.Return(firstRing);
        return (new(tileX, tileZ, size, settings.Spacing, minX, minZ, columnStart, heights, walkable, offsets,
            bridges, knownTarget, knownFree), null);

        (SampleGrid, Connectivity) Unchanged()
        {
            ArrayPool<(int Start, int Count, bool Computed)>.Shared.Return(firstRing);
            return (new(tileX, tileZ, size, settings.Spacing, minX, minZ, columnStart, heights, walkable, offsets,
                bridges, baseTarget, baseFree), baseConn);
        }

        bool Supported(int s)
        {
            if (supported[s] == 0)
                supported[s] = body.HighestSupport(baseGrid.Position(s), 0.1f, out _) ? (sbyte)1 : (sbyte)-1;
            return supported[s] > 0;
        }

        bool HasOtherRegion(int i, int j, int sourceRegion)
        {
            foreach (var (di, dj) in Connectivity.Directions)
            {
                int ni = i + di, nj = j + dj;
                if ((uint)ni >= (uint)size || (uint)nj >= (uint)size) continue;
                int neighbour = nj * size + ni;
                for (var sample = columnStart[neighbour]; sample < columnStart[neighbour + 1]; sample++)
                {
                    var region = baseConn.Region[sample];
                    if (region >= 0 && region != sourceRegion)
                        return true;
                }
            }
            return false;
        }

        bool GroundNear(int i, int j, float h) => i >= 0 && j >= 0 && i < size && j < size
            && Within(heights.AsSpan(columnStart[j * size + i], columnStart[j * size + i + 1] - columnStart[j * size + i]), h - 1.01f, h + step);

        bool ExistingAtHeight(int c, float h)
        {
            for (var s = columnStart[c]; s < columnStart[c + 1]; s++)
                if (MathF.Abs(heights[s] - h) <= step)
                    return true;
            return false;
        }

        void Merge(int[]? remap = null)
        {
            if (added.Count == 0) return;
            var count = new int[size * size];
            foreach (var entry in added) count[entry.Column]++;
            var start = new int[size * size + 1];
            for (var c = 0; c < size * size; c++)
                start[c + 1] = start[c] + columnStart[c + 1] - columnStart[c] + count[c];
            var newHeights = new float[start[^1]];
            var newWalkable = new bool[start[^1]];
            var newOffsets = new Vector2[start[^1]];
            var newBridges = new bool[start[^1]];
            var column = new List<(float Height, bool Walkable, Vector2 Offset, bool Bridge, int Old)>();
            var next = 0;
            for (var c = 0; c < size * size; c++)
            {
                column.Clear();
                for (var s = columnStart[c]; s < columnStart[c + 1]; s++)
                    column.Add((heights[s], walkable[s], offsets[s], bridges[s], s));
                for (; next < added.Count && added[next].Column == c; next++)
                    column.Add((added[next].Height, true, added[next].Offset, added[next].Bridge, -1));
                column.Sort((a, b) => a.Height.CompareTo(b.Height));
                for (var k = 0; k < column.Count; k++)
                {
                    var e = column[k];
                    (newHeights[start[c] + k], newWalkable[start[c] + k], newOffsets[start[c] + k], newBridges[start[c] + k]) =
                        (e.Height, e.Walkable, e.Offset, e.Bridge);
                    if (remap != null && e.Old >= 0)
                        remap[e.Old] = start[c] + k;
                }
            }
            (columnStart, heights, walkable, offsets, bridges) = (start, newHeights, newWalkable, newOffsets, newBridges);
        }

        bool AddedAtHeight(int first, float h)
        {
            for (var k = first; k < added.Count; k++)
                if (MathF.Abs(added[k].Height - h) <= step)
                    return true;
            return false;
        }

        (int Start, int Count, bool Computed) FirstRing(int i, int j)
        {
            var inside = i >= 0 && j >= 0 && i < size && j < size;
            var known = inside ? firstRing[j * size + i] : firstRingOutside.GetValueOrDefault((i, j));
            if (known.Computed)
                return known;
            found.Clear();
            foreach (var (di, dj) in Connectivity.Directions)
            {
                int ni = i + di, nj = j + dj;
                if (ni >= 0 && nj >= 0 && ni < size && nj < size)
                {
                    for (var s = columnStart[nj * size + ni]; s < columnStart[nj * size + ni + 1]; s++)
                        Add(heights[s], walkable[s]);
                }
                else
                    foreach (var h in SupportsOutside(ni, nj))
                        Add(h, false);
            }
            var ring = (Start: ringEntries.Count, Count: found.Count, Computed: true);
            ringEntries.AddRange(found);
            if (inside)
                firstRing[j * size + i] = ring;
            else
                firstRingOutside[(i, j)] = ring;
            return ring;

            void Add(float h, bool walkableSample)
            {
                for (var k = 0; k < found.Count; k++)
                    if (MathF.Abs(found[k].Plane - h) <= step)
                        return;
                if (Held(i, j, h, walkableSample) is { } held)
                    found.Add(held);
            }
        }

        (float Plane, bool Clear, Vector2 Offset)? Held(int i, int j, float h, bool fromWalkable = false, bool allowSteep = false)
        {
            if (GroundNear(i, j, h))
                return null;
            var p = new Vector3(minX + (i + 0.5f) * settings.Spacing, h, minZ + (j + 0.5f) * settings.Spacing);
            if (!Hold(body, p, scratch, allowSteep, out var plane))
            {
                if (!fromWalkable || !body.GroundSphereSupport(p with { Y = h + step }, 2 * step, out var face) || MathF.Abs(face - h) > step
                    || body.AnyFace(p.X, p.Z, face - BodyQueries.BroadThreshold, face + step)
                    || !Hold(body, p with { Y = face }, scratch, allowSteep, out plane))
                    return null;
                p.Y = face;
            }
            if (body.Clear(p with { Y = plane }))
                return (plane, true, Vector2.Zero);
            if (body.Clear(p with { Y = plane }, -Shift))
                foreach (var d in Shifts)
                {
                    var q = new Vector3(p.X + d.X, p.Y, p.Z + d.Y);
                    if (Hold(body, q, scratch, allowSteep, out var shifted) && MathF.Abs(shifted - plane) <= Shift && body.Clear(q with { Y = shifted }))
                        return (shifted, true, d);
                }
            return (plane, false, Vector2.Zero);
        }

        float[] SupportsOutside(int i, int j)
        {
            if (!outside.TryGetValue((i, j), out var supports))
            {
                body.Supports(minX + (i + 0.5f) * settings.Spacing, minZ + (j + 0.5f) * settings.Spacing, yMin, yMax, scratch);
                CollapseSteps(scratch, step);
                outside[(i, j)] = supports = [.. scratch];
            }
            return supports;
        }

        static bool Within(ReadOnlySpan<float> list, float low, float high)
        {
            foreach (var x in list)
                if (x >= low && x <= high)
                    return true;
            return false;
        }
    }

    private static bool Hold(BodyQueries body, Vector3 feet, List<float> scratch, bool allowSteep, out float height)
        => allowSteep ? body.HeldPastEdgeWithoutSteep(feet, scratch, out height) : body.HeldPastEdge(feet, scratch, out height);

    private const float Shift = 0.1f;
    private static readonly Vector2[] Shifts =
        [new(Shift, 0), new(-Shift, 0), new(0, Shift), new(0, -Shift), new(0.07f, 0.07f), new(0.07f, -0.07f), new(-0.07f, 0.07f), new(-0.07f, -0.07f)];

    private static void Move(BodyQueries body, int size, float spacing, float minX, float minZ, int[] columnStart, float[] heights,
        bool[] walkable, Vector2[] offsets, float step)
    {
        var moved = new List<(int Sample, float Height, Vector2 Offset)>();
        for (var c = 0; c < size * size; c++)
            for (var s = columnStart[c]; s < columnStart[c + 1]; s++)
            {
                if (walkable[s] || WalkableNeighbour(c, heights[s]))
                    continue;
                var p = new Vector3(minX + (c % size + 0.5f) * spacing, heights[s], minZ + (c / size + 0.5f) * spacing);
                if (!body.Clear(p, -Shift))
                    continue;
                foreach (var d in Shifts)
                {
                    var q = new Vector3(p.X + d.X, p.Y, p.Z + d.Y);
                    if (body.HighestSupport(q, step, out var h) && MathF.Abs(h - p.Y) <= Shift && body.Clear(q with { Y = h }))
                    {
                        moved.Add((s, h, d));
                        break;
                    }
                }
            }
        foreach (var (s, h, d) in moved)
            (walkable[s], heights[s], offsets[s]) = (true, h, d);

        bool WalkableNeighbour(int c, float h)
        {
            int i = c % size, j = c / size;
            foreach (var (di, dj) in Connectivity.Directions)
            {
                int ni = i + di, nj = j + dj;
                if (ni < 0 || nj < 0 || ni >= size || nj >= size)
                    continue;
                var n = nj * size + ni;
                for (var t = columnStart[n]; t < columnStart[n + 1]; t++)
                    if (walkable[t] && MathF.Abs(heights[t] - h) <= step)
                        return true;
            }
            return false;
        }
    }

    public static void CollapseSteps(List<float> heights, float step)
    {
        var n = 0;
        for (var k = 0; k < heights.Count; k++)
        {
            if (n > 0 && heights[k] - heights[n - 1] <= step)
                heights[n - 1] = heights[k];
            else
                heights[n++] = heights[k];
        }
        heights.RemoveRange(n, heights.Count - n);
    }
}
