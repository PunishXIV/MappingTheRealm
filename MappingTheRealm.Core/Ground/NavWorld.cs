namespace MappingTheRealm.Ground;

public static class PolyRef
{
    public const long None = -1;
    public static long Make(int tileIndex, int poly) => ((long)tileIndex << 32) | (uint)poly;
    public static int Tile(long polyRef) => (int)(polyRef >> 32);
    public static int Poly(long polyRef) => (int)(polyRef & 0xFFFFFFFF);
}

public sealed class SeamPieces
{
    public int[] Start { get; }
    public float[] T0 { get; }
    public float[] T1 { get; }
    public long[] Neighbour { get; }
    public byte[] NeighbourEdge { get; }

    public SeamPieces(int[] start, float[] t0, float[] t1, long[] neighbour, byte[] neighbourEdge)
    {
        if (t0.Length != t1.Length || t0.Length != neighbour.Length || t0.Length != neighbourEdge.Length || start[^1] != t0.Length)
            throw new ArgumentException("seam piece arrays are inconsistent");
        Start = start;
        T0 = t0;
        T1 = t1;
        Neighbour = neighbour;
        NeighbourEdge = neighbourEdge;
    }

    public static SeamPieces Empty(int edgeCount) => new(new int[edgeCount + 1], [], [], [], []);
}

public sealed class NavWorld
{
    public sealed record ComponentMap(int[][] Pieces, int Count)
    {
        internal IReadOnlySet<int>? AsymmetricPieces { get; init; }
    }
    private ComponentMap? walkingComponents, polygonComponents;

    public ComponentMap WalkingComponents => LazyInitializer.EnsureInitialized(ref walkingComponents, () => BuildComponents(true));
    internal ComponentMap PolygonComponents => LazyInitializer.EnsureInitialized(ref polygonComponents, () => BuildComponents(false));

    private ComponentMap BuildComponents(bool includeWalks)
    {
        var component = Tiles.Select(t => Enumerable.Repeat(-1, t.PolyCount).ToArray()).ToArray();
        var stack = new Stack<long>();
        HashSet<int>? asymmetric = null;
        var next = 0;
        for (var t0 = 0; t0 < component.Length; t0++)
            for (var p0 = 0; p0 < component[t0].Length; p0++)
            {
                if (component[t0][p0] >= 0)
                    continue;
                Join(PolyRef.Make(t0, p0));
                while (stack.TryPop(out var at))
                {
                    var (t, p) = (PolyRef.Tile(at), PolyRef.Poly(at));
                    var (tile, seams) = (Tiles[t], Seams[t]);
                    if (includeWalks && tile.Walks is { } walks)
                        for (var i = walks.Start[p]; i < walks.Start[p + 1]; i++)
                            Join(PolyRef.Make(t, walks.Edges[i].To));
                    for (var e = tile.PolyStart[p]; e < tile.PolyStart[p + 1]; e++)
                        if (tile.EdgeKinds[e] == EdgeKind.Internal)
                            Join(PolyRef.Make(t, tile.EdgeData[e]));
                        else if (tile.EdgeKinds[e] == EdgeKind.Seam)
                            for (var i = seams.Start[e]; i < seams.Start[e + 1]; i++)
                                if (seams.Neighbour[i] != PolyRef.None)
                                    Join(seams.Neighbour[i]);
                }
                next++;
            }
        return new(component, next) { AsymmetricPieces = asymmetric };

        void Join(long polyRef)
        {
            ref var c = ref component[PolyRef.Tile(polyRef)][PolyRef.Poly(polyRef)];
            if (c >= 0)
            {
                if (c != next)
                {
                    (asymmetric ??= []).Add(c);
                    asymmetric.Add(next);
                }
                return;
            }
            c = next;
            stack.Push(polyRef);
        }
    }

    public IReadOnlyList<NavTile> Tiles { get; }
    public IReadOnlyList<SeamPieces> Seams { get; }
    public IReadOnlyList<bool[]> Corners { get; }
    public IReadOnlyList<int[]> ReverseEdge { get; }
    public IReadOnlyList<int[]> LandingTile { get; }

    private NavWorld(NavTile[] tiles, SeamPieces[] seams, NavWorld? previous)
    {
        Tiles = tiles;
        Seams = seams;
        var corners = new bool[tiles.Length][];
        var reverse = new int[tiles.Length][];
        var exits = new int[tiles.Length][];
        var landing = new int[tiles.Length][];
        var fast = new int[tiles.Length][];
        var byId = new Dictionary<int, int>(tiles.Length);
        for (var t = 0; t < tiles.Length; t++)
            byId.TryAdd(tiles[t].Id, t);
        for (var t = 0; t < tiles.Length; t++)
        {
            var same = previous != null && t < previous.TileArray.Length && previous.TileArray[t] == tiles[t];
            reverse[t] = same ? previous!.ReverseArray[t] : ComputeReverseEdges(tiles[t]);
            fast[t] = same ? previous!.FastArray[t] : FastTransfers(tiles[t].Transfers);
            if (same && previous!.SeamArray[t] == seams[t])
                (corners[t], exits[t]) = (previous.CornerArray[t], previous.ExitCount[t]);
            else
                (corners[t], exits[t]) = (ComputeCorners(tiles[t], seams[t]), CountExits(tiles[t], seams[t]));
            landing[t] = LandingTiles(tiles, t, byId);
        }
        LandingTile = landing;
        LandingArray = landing;
        FastArray = fast;
        var fastCount = 0;
        for (var t = 0; t < tiles.Length; t++)
            foreach (var i in fast[t])
                if (landing[t][i] >= 0)
                    fastCount++;
        FastTile = new int[fastCount];
        FastIndex = new int[fastCount];
        fastCount = 0;
        for (var t = 0; t < tiles.Length; t++)
            foreach (var i in fast[t])
                if (landing[t][i] >= 0)
                    (FastTile[fastCount], FastIndex[fastCount++]) = (t, i);
        Corners = corners;
        ReverseEdge = reverse;
        TileArray = tiles;
        SeamArray = seams;
        CornerArray = corners;
        ReverseArray = reverse;
        ExitCount = exits;
    }

    internal NavTile[] TileArray { get; }
    internal SeamPieces[] SeamArray { get; }
    internal bool[][] CornerArray { get; }
    internal int[][] ReverseArray { get; }
    internal int[][] ExitCount { get; }
    internal int[][] LandingArray { get; }
    private int[][] FastArray { get; }
    internal int[] FastTile { get; }
    internal int[] FastIndex { get; }

    private static int[] FastTransfers(TileTransfers transfers)
    {
        List<int>? fast = null;
        for (var i = 0; i < transfers.Count; i++)
        {
            var (a, b) = (transfers.Takeoff[i], transfers.Landing[i]);
            var planar = MathF.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Z - a.Z) * (b.Z - a.Z));
            if (transfers.Cost[i] < planar * 0.999f - 1e-3f)
                (fast ??= []).Add(i);
        }
        return fast?.ToArray() ?? [];
    }

    private static int[] LandingTiles(NavTile[] tiles, int t, Dictionary<int, int> byId)
    {
        var transfers = tiles[t].Transfers;
        var result = new int[transfers.Count];
        for (var i = 0; i < result.Length; i++)
            result[i] = byId.TryGetValue(transfers.LandingTile[i], out var index) && transfers.LandingPoly[i] < tiles[index].PolyCount ? index : -1;
        return result;
    }

    private static int[] CountExits(NavTile tile, SeamPieces seams)
    {
        var exits = new int[tile.PolyCount];
        for (var p = 0; p < tile.PolyCount; p++)
            for (var e = tile.PolyStart[p]; e < tile.PolyStart[p + 1]; e++)
            {
                if (tile.EdgeKinds[e] == EdgeKind.Internal)
                    exits[p]++;
                else if (tile.EdgeKinds[e] == EdgeKind.Seam)
                    for (var i = seams.Start[e]; i < seams.Start[e + 1]; i++)
                        if (seams.Neighbour[i] != PolyRef.None)
                            exits[p]++;
            }
        return exits;
    }

    private static int[] ComputeReverseEdges(NavTile tile)
    {
        var result = new int[tile.PolyVerts.Length];
        Array.Fill(result, -1);
        var directed = new Dictionary<(int, int), int>(tile.PolyVerts.Length);
        for (var p = 0; p < tile.PolyCount; p++)
        {
            var (start, end) = (tile.PolyStart[p], tile.PolyStart[p + 1]);
            for (var e = start; e < end; e++)
                directed[(tile.PolyVerts[e], tile.PolyVerts[e + 1 < end ? e + 1 : start])] = e - start;
        }
        for (var p = 0; p < tile.PolyCount; p++)
        {
            var (start, end) = (tile.PolyStart[p], tile.PolyStart[p + 1]);
            for (var e = start; e < end; e++)
                if (tile.EdgeKinds[e] == EdgeKind.Internal
                    && directed.TryGetValue((tile.PolyVerts[e + 1 < end ? e + 1 : start], tile.PolyVerts[e]), out var local))
                    result[e] = local;
        }
        return result;
    }

    public static NavWorld Unlinked(params NavTile[] tiles)
        => new(tiles, tiles.Select(t => SeamPieces.Empty(t.PolyVerts.Length)).ToArray(), null);

    public static NavWorld WithSeams(NavTile[] tiles, SeamPieces[] seams, NavWorld? previous = null)
    {
        if (tiles.Length != seams.Length)
            throw new ArgumentException("one seam table per tile");
        for (var t = 0; t < tiles.Length; t++)
            if (seams[t].Start.Length != tiles[t].PolyVerts.Length + 1)
                throw new ArgumentException($"seam table {t} does not match its tile");
        return new(tiles, seams, previous);
    }

    public bool IsCorner(int tile, int vertex) => Corners[tile][vertex];

    private static bool[] ComputeCorners(NavTile tile, SeamPieces seams)
    {
        var corner = new bool[tile.VertexCount];
        for (var p = 0; p < tile.PolyCount; p++)
        {
            var (start, end) = (tile.PolyStart[p], tile.PolyStart[p + 1]);
            for (var e = start; e < end; e++)
            {
                var a = tile.PolyVerts[e];
                var b = tile.PolyVerts[e + 1 < end ? e + 1 : start];
                switch (tile.EdgeKinds[e])
                {
                    case EdgeKind.Internal:
                        break;
                    case EdgeKind.Seam:
                        var (first, last) = (seams.Start[e], seams.Start[e + 1]);
                        if (first == last)
                        {
                            corner[a] = corner[b] = true;
                            break;
                        }
                        if (seams.Neighbour[first] == PolyRef.None)
                            corner[a] = true;
                        if (seams.Neighbour[last - 1] == PolyRef.None)
                            corner[b] = true;
                        break;
                    default:
                        corner[a] = corner[b] = true;
                        break;
                }
            }
        }
        return corner;
    }
}
