using System.Numerics;
using MappingTheRealm.Geometry;
using MappingTheRealm.Transfers;

namespace MappingTheRealm.Ground.Build;

public sealed class ReachableWaves
{
    private sealed class Tile((int X, int Z) position)
    {
        public readonly (int X, int Z) Position = position;
        public NavTile? Mesh;
        public bool Pending, Requested;
        public int WorldIndex;
        public int[] Pieces = [];
        public int[]? Batches;
        public int Batch, WaveSize;
        public bool[] Reached = [], Processed = [], Mask = [];
        public readonly List<(int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly,
            Vector2 Direction, TransferKind Kind, float Cost, float FromRest)> Items = [];
        public int Preloaded;
        public bool[] Spread = [];
    }

    private readonly Tile[] tiles;
    private readonly List<(int Tile, int Edges)> jobs = [];

    public IReadOnlyList<(int Tile, int Edges)> Jobs => jobs;
    private readonly Dictionary<(int X, int Z), int> byPosition;
    private readonly Dictionary<int, int> byId = [];
    private readonly IReadOnlyList<Vector3> seeds;
    private readonly float tileSize;
    private readonly WorldBuilder builder;
    private readonly bool includeNarrowWalks;
    private WalkingPieces? pieces;
    private bool[] reached = [];
    private bool[] closed = [];

    public WorldBuilder WorldBuilder => builder;
    public int TileCount => tiles.Length;
    public int SeedCount => seeds.Count;
    public int SnappedSeeds { get; private set; }
    public int WalkingPieceCount => pieces?.PieceCount ?? 0;
    public float ReachDistance { get; }

    public ReachableWaves(IReadOnlyList<(int X, int Z)> positions, IReadOnlyList<Vector3> seeds,
        float tileSize, double seamHeightTolerance, BodyParams body, bool includeNarrowWalks = false)
    {
        if (seeds.Count == 0) throw new InvalidDataException("No arrival seeds");
        this.seeds = seeds;
        this.includeNarrowWalks = includeNarrowWalks;
        this.tileSize = tileSize;
        builder = new WorldBuilder(seamHeightTolerance);
        tiles = new Tile[positions.Count];
        byPosition = new Dictionary<(int X, int Z), int>(positions.Count);
        for (var i = 0; i < positions.Count; i++)
        {
            tiles[i] = new Tile(positions[i]);
            byPosition.Add(positions[i], i);
        }
        var physics = new JumpPhysics();
        var sprint = physics with { RunSpeed = JumpPhysics.SprintSpeed };
        var jumpDown = TransferGenerator.JumpReach(sprint, body, -TransferGenerator.JumpDownLimit);
        var jumpUp = TransferGenerator.JumpReach(sprint, body, physics.Apex);
        var drop = new BuilderSettings().SoupMargin * MathF.Sqrt(2);
        ReachDistance = MathF.Max(drop, MathF.Max(jumpDown, jumpUp)) + body.Radius;
        for (var i = 0; i < seeds.Count; i++)
        {
            var seed = seeds[i];
            var x = (int)MathF.Floor(seed.X / tileSize);
            var z = (int)MathF.Floor(seed.Z / tileSize);
            for (var dz = -1; dz <= 1; dz++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    var key = (x + dx, z + dz);
                    var minX = key.Item1 * tileSize;
                    var minZ = key.Item2 * tileSize;
                    var gapX = MathF.Max(0, MathF.Max(minX - seed.X, seed.X - minX - tileSize));
                    var gapZ = MathF.Max(0, MathF.Max(minZ - seed.Z, seed.Z - minZ - tileSize));
                    if (gapX * gapX + gapZ * gapZ <= 9 && byPosition.TryGetValue(key, out var index))
                        tiles[index].Pending = true;
                }
        }
    }

    public bool IsMeshPending(int tile) => tiles[tile].Pending;
    public bool IsMeshRequested(int tile) => tiles[tile].Requested;
    public bool[] Mask(int tile) => tiles[tile].Mask;
    public int WaveSize(int tile) => tiles[tile].WaveSize;
    public bool IsReached(int tile, int poly) => tiles[tile].Reached[poly];

    public void RequestAllMeshes()
    {
        for (var i = 0; i < tiles.Length; i++)
            if (!tiles[i].Requested) tiles[i].Pending = true;
    }

    public void CompleteMeshes(IReadOnlyList<NavTile?> meshes)
    {
        if (meshes.Count != tiles.Length) throw new ArgumentException("One mesh slot is required per tile", nameof(meshes));
        var fresh = new List<((int X, int Z) Tile, NavTile Mesh)>();
        for (var i = 0; i < tiles.Length; i++)
        {
            var tile = tiles[i];
            if (!tile.Pending) continue;
            tile.Pending = false;
            tile.Requested = true;
            if (meshes[i] is not { } mesh) continue;
            tile.Mesh = mesh;
            tile.WorldIndex = (builder.World?.Tiles.Count ?? 0) + fresh.Count;
            tile.Processed = new bool[mesh.PolyCount];
            tile.Batches = new int[mesh.PolyCount];
            tile.Reached = new bool[mesh.PolyCount];
            tile.Mask = new bool[mesh.PolyCount];
            fresh.Add((tile.Position, mesh));
            byId.Add(mesh.Id, i);
        }
        builder.Add(fresh);
        if (fresh.Count > 0) pieces = null;
    }

    public bool RequestNearbyMeshes()
    {
        if (builder.World is null) throw new InvalidDataException("No arrival tile has walkable mesh");
        if (pieces is null)
        {
            pieces = new WalkingPieces(builder.World, includeNarrowWalks);
            reached = new bool[pieces.PieceCount];
            closed = new bool[pieces.PieceCount];
            for (var i = 0; i < tiles.Length; i++)
            {
                var tile = tiles[i];
                if (tile.Mesh is null) continue;
                if (tile.Pieces.Length != tile.Mesh.PolyCount) tile.Pieces = new int[tile.Mesh.PolyCount];
                for (var p = 0; p < tile.Pieces.Length; p++)
                {
                    var piece = pieces.PieceOf(PolyRef.Make(tile.WorldIndex, p));
                    tile.Pieces[p] = piece;
                    if (tile.Reached[p]) reached[piece] = true;
                }
            }
            SnappedSeeds = 0;
            for (var i = 0; i < seeds.Count; i++)
                if (builder.Locator!.Nearest(seeds[i], new Vector2(3), 3, out var poly, out var near)
                    && Vector3.Distance(seeds[i], near) <= 3)
                {
                    reached[pieces.PieceOf(poly)] = true;
                    SnappedSeeds++;
                }
            if (SnappedSeeds == 0) throw new InvalidDataException("No arrival seed snapped");
        }
        var requested = false;
        Span<(int X, int Z)> nearby = stackalloc (int X, int Z)[8];
        for (var i = 0; i < tiles.Length; i++)
        {
            var tile = tiles[i];
            if (tile.Mesh is not { } mesh) continue;
            Neighbours(tile.Position, nearby);
            for (var p = 0; p < mesh.PolyCount; p++)
            {
                if (!reached[tile.Pieces[p]]) continue;
                tile.Reached[p] = true;
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                for (var e = mesh.PolyStart[p]; e < mesh.PolyStart[p + 1]; e++)
                {
                    var v = mesh.PolyVerts[e];
                    minX = MathF.Min(minX, mesh.X[v]); maxX = MathF.Max(maxX, mesh.X[v]);
                    minZ = MathF.Min(minZ, mesh.Z[v]); maxZ = MathF.Max(maxZ, mesh.Z[v]);
                }
                for (var n = 0; n < nearby.Length; n++)
                {
                    if (!byPosition.TryGetValue(nearby[n], out var nextIndex)) continue;
                    var next = tiles[nextIndex];
                    if (next.Requested || next.Pending) continue;
                    var x0 = nearby[n].X * tileSize;
                    var z0 = nearby[n].Z * tileSize;
                    var dx = MathF.Max(0, MathF.Max(x0 - maxX, minX - x0 - tileSize));
                    var dz = MathF.Max(0, MathF.Max(z0 - maxZ, minZ - z0 - tileSize));
                    if (dx * dx + dz * dz > ReachDistance * ReachDistance) continue;
                    next.Pending = true;
                    requested = true;
                }
            }
        }
        return requested;
    }

    public void Preload(int tile, TileTransfers transfers, bool[] processed)
    {
        var state = tiles[tile];
        if (state.Mesh is not { } mesh || state.Items.Count != 0 || processed.Length != mesh.PolyCount ||
            transfers.PolyStart.Length != mesh.PolyCount + 1)
            throw new InvalidOperationException($"tile {state.Position} cannot take cached transfers");
        for (var p = 0; p < mesh.PolyCount; p++)
        {
            state.Processed[p] = processed[p];
            for (var j = transfers.PolyStart[p]; j < transfers.PolyStart[p + 1]; j++)
                state.Items.Add((p, transfers.Takeoff[j], transfers.Landing[j], transfers.LandingTile[j], transfers.LandingPoly[j],
                    transfers.Direction[j], transfers.Kind[j], transfers.Cost[j], transfers.Rest[j]));
        }
        state.Batches = null;
        state.Preloaded = state.Items.Count;
        state.Spread = new bool[state.Preloaded];
    }

    public int[]? Batches(int tile) => tiles[tile].Batches;

    public bool[] Processed(int tile) => tiles[tile].Processed;

    private void SpreadPreloaded()
    {
        for (var changed = true; changed;)
        {
            changed = false;
            for (var i = 0; i < tiles.Length; i++)
            {
                var tile = tiles[i];
                for (var j = 0; j < tile.Preloaded; j++)
                {
                    var item = tile.Items[j];
                    if (tile.Spread[j] || !reached[tile.Pieces[item.Poly]]) continue;
                    tile.Spread[j] = true;
                    if (!byId.TryGetValue(item.LandingTile, out var destinationIndex)) continue;
                    var destination = tiles[destinationIndex];
                    var piece = destination.Pieces[item.LandingPoly];
                    if (closed[piece]) continue;
                    destination.Reached[item.LandingPoly] = true;
                    if (reached[piece]) continue;
                    reached[piece] = true;
                    changed = true;
                }
            }
        }
    }

    public (int Tiles, int Polygons) BeginWave()
    {
        SpreadPreloaded();
        jobs.Clear();
        var wavePolys = 0;
        for (var i = 0; i < tiles.Length; i++)
        {
            var tile = tiles[i];
            var edges = 0;
            tile.WaveSize = 0;
            for (var p = 0; p < tile.Mask.Length; p++)
            {
                tile.Mask[p] = reached[tile.Pieces[p]] && !tile.Processed[p];
                if (!tile.Mask[p]) continue;
                if (tile.WaveSize == 0) tile.Batch++;
                if (tile.Batches != null) tile.Batches[p] = tile.Batch;
                tile.Processed[p] = true;
                tile.WaveSize++;
                var mesh = tile.Mesh!;
                for (var e = mesh.PolyStart[p]; e < mesh.PolyStart[p + 1]; e++)
                    if (mesh.EdgeKinds[e] is EdgeKind.Ledge or EdgeKind.StepUp or EdgeKind.Wall)
                        edges++;
            }
            wavePolys += tile.WaveSize;
            if (tile.WaveSize > 0) jobs.Add((i, edges));
        }
        jobs.Sort(static (a, b) => a.Edges != b.Edges ? b.Edges.CompareTo(a.Edges) : a.Tile.CompareTo(b.Tile));
        return (jobs.Count, wavePolys);
    }

    public int AddResult(int tileIndex, TileTransfers links)
    {
        var tile = tiles[tileIndex];
        var newPieces = 0;
        for (var p = 0; p < tile.Mesh!.PolyCount; p++)
            for (var j = links.PolyStart[p]; j < links.PolyStart[p + 1]; j++)
            {
                if (!tile.Mask[p]) tile.Batches = null;
                tile.Items.Add((p, links.Takeoff[j], links.Landing[j], links.LandingTile[j],
                    links.LandingPoly[j], links.Direction[j], links.Kind[j], links.Cost[j], links.Rest[j]));
                if (!byId.TryGetValue(links.LandingTile[j], out var destinationIndex)) continue;
                var destination = tiles[destinationIndex];
                var piece = destination.Pieces[links.LandingPoly[j]];
                if (closed[piece]) continue;
                if (!reached[piece]) { reached[piece] = true; newPieces++; }
                destination.Reached[links.LandingPoly[j]] = true;
            }
        return newPieces;
    }

    // Dismounting is not possible on this ground, but flying over it is, so it only limits where jumps may lead:
    // a large part of the map that no arrival walks to and that is mostly such ground is scenery.
    public int CloseUnlandable(float minArea, int workers, Func<(int X, int Z), NavTile, bool[], bool[]> unlandable, CancellationToken cancel)
    {
        if (pieces is null) throw new InvalidOperationException("Walking pieces are not known yet");
        var area = new double[pieces.PieceCount];
        var marked = new double[pieces.PieceCount];
        foreach (var tile in tiles)
            for (var p = 0; p < tile.Pieces.Length; p++)
                area[tile.Pieces[p]] += Area(tile.Mesh!, p);
        Parallel.ForEach(tiles, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Max(1, workers) }, tile =>
        {
            var wanted = Array.ConvertAll(tile.Pieces, piece => !reached[piece] && area[piece] > minArea);
            if (!Array.Exists(wanted, static w => w)) return;
            var found = unlandable(tile.Position, tile.Mesh!, wanted);
            lock (marked)
                for (var p = 0; p < wanted.Length; p++)
                    if (wanted[p] && found[p]) marked[tile.Pieces[p]] += Area(tile.Mesh!, p);
        });
        var count = 0;
        for (var i = 0; i < closed.Length; i++)
            if (closed[i] = marked[i] > area[i] / 2) count++;
        return count;
    }

    private static double Area(NavTile mesh, int poly)
    {
        var twice = 0.0;
        for (var e = 0; e < mesh.EdgeCount(poly); e++)
        {
            int a = mesh.VertexOf(poly, e), b = mesh.VertexOf(poly, e + 1);
            twice += (double)mesh.X[a] * mesh.Z[b] - (double)mesh.X[b] * mesh.Z[a];
        }
        return Math.Abs(twice) / 2;
    }

    public TileTransfers? Generated(int tile)
    {
        var state = tiles[tile];
        return state.Mesh is { } mesh ? TileTransfers.Group(mesh.PolyCount, state.Items) : null;
    }

    public NavTile? FinalTile(int tile)
    {
        var state = tiles[tile];
        return state.Mesh is { } mesh ? WithoutClosed(mesh.WithTransfers(TileTransfers.Group(mesh.PolyCount, state.Items))) : null;
    }

    public NavTile WithoutClosed(NavTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        if (Array.IndexOf(closed, true) < 0) return tile;
        var links = tile.Transfers;
        var open = new List<(int, Vector3, Vector3, int, int, Vector2, TransferKind, float, float)>(links.Count);
        for (var p = 0; p < tile.PolyCount; p++)
            for (var j = links.PolyStart[p]; j < links.PolyStart[p + 1]; j++)
                if (!byId.TryGetValue(links.LandingTile[j], out var landing) || !closed[tiles[landing].Pieces[links.LandingPoly[j]]])
                    open.Add((p, links.Takeoff[j], links.Landing[j], links.LandingTile[j], links.LandingPoly[j],
                        links.Direction[j], links.Kind[j], links.Cost[j], links.Rest[j]));
        return open.Count == links.Count ? tile : tile.WithTransfers(TileTransfers.Group(tile.PolyCount, open));
    }

    private static void Neighbours((int X, int Z) tile, Span<(int X, int Z)> result)
    {
        var n = 0;
        for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
                if (dx != 0 || dz != 0) result[n++] = (tile.X + dx, tile.Z + dz);
    }
}
