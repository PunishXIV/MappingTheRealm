using System.Numerics;
using MappingTheRealm.IO;

namespace MappingTheRealm.Ground.Search;

public readonly record struct RemoteWalkResult(float? Length, bool Disconnected = false)
{
    public Vector3[]? Points { get; init; }
    public Vector3? ResolvedFloor { get; init; }
    public float? LowerBound { get; init; }
    public bool CoveredStart { get; init; }
    public bool ReachedApproach { get; init; }
}

public sealed class RemoteGround(bool includeGeometry = false)
{
    private const int MaxTileBytes = 32 * 1024 * 1024;
    private const int MaxSearchNodes = 128 * 1024;

    private readonly record struct Bounds(int Left, int Right, int Top, int Bottom)
    {
        public int Width => Right - Left + 1;
        public int Count => Width * (Bottom - Top + 1);
        public bool Contains(Bounds other) => Left <= other.Left && Right >= other.Right && Top <= other.Top && Bottom >= other.Bottom;
        public bool Contains(int x, int z) => x >= Left && x <= Right && z >= Top && z <= Bottom;
        public int Slot(int x, int z) => (z - Top) * Width + x - Left;
    }

    private sealed record Window(string Path, long Stamp, long FileLength, ZoneFileHeader Header, float SeamTolerance,
        Bounds Area, ZoneFileReader.VerifiedTile?[] Tiles, NavWorld World, PointLocator Locator,
        (Vector2 Min, Vector2 Max, long Poly)[] OpenSeams)
    {
        private PolyanyaSearch? spare;

        public bool NeedsSearch(long from, long to, out bool sealedApart)
        {
            sealedApart = false;
            if (from == to) return true;
            var components = World.WalkingComponents;
            var pieces = components.Pieces;
            int Piece(long poly) => pieces[PolyRef.Tile(poly)][PolyRef.Poly(poly)];
            var a = Piece(from);
            var b = Piece(to);
            if (a == b) return true;
            bool exitsA = components.AsymmetricPieces?.Contains(a) == true;
            bool exitsB = components.AsymmetricPieces?.Contains(b) == true;
            if (exitsA && exitsB) return true;
            foreach (var seam in OpenSeams)
            {
                var piece = Piece(seam.Poly);
                exitsA |= piece == a;
                exitsB |= piece == b;
                if (exitsA && exitsB) break;
            }
            sealedApart = !exitsA || !exitsB;
            return false;
        }

        public GroundPath Walk(Vector3 start, long from, Vector3 goal, long to, bool geometry, CancellationToken token)
        {
            var search = Interlocked.Exchange(ref spare, null) ?? new PolyanyaSearch(MaxSearchNodes)
            {
                Detail = geometry ? PolyanyaSearch.ResultDetail.Route : PolyanyaSearch.ResultDetail.Length,
            };
            var route = search.Find(World, start, from, goal, to, static (_, _) => false, cancel: token);
            if (route.Stats.MaxNodeArraySize <= 8192)
                Interlocked.Exchange(ref spare, search);
            return route;
        }

        public float OutsideLowerBound(Vector3 start, Vector3 goal)
        {
            var from = new Vector2(start.X, start.Z);
            var to = new Vector2(goal.X, goal.Z);
            var lowerBound = float.PositiveInfinity;
            foreach (var (min, max, _) in OpenSeams)
                lowerBound = MathF.Min(lowerBound, Vector2.Distance(from, Vector2.Clamp(from, min, max))
                    + Vector2.Distance(to, Vector2.Clamp(to, min, max)));
            return lowerBound;
        }
    }

    private static Window? Load(ZoneFileReader reader, string path, long stamp, long fileLength,
        ZoneFileHeader header, float tolerance, Bounds area,
        Window? previous, out bool overBudget, CancellationToken token)
    {
        long bytes = 0;
        foreach (var (x, z) in reader.Tiles)
            if (area.Contains(x, z))
                bytes += reader.TileRawLength(x, z)!.Value;
        overBudget = bytes > MaxTileBytes;
        if (bytes == 0 || overBudget) return null;

        var tiles = new ZoneFileReader.VerifiedTile?[area.Count];
        var loaded = new List<NavTile>();
        var openings = new List<(Vector2, Vector2, long)>();
        for (int z = area.Top; z <= area.Bottom; z++)
        for (int x = area.Left; x <= area.Right; x++)
        {
            token.ThrowIfCancellationRequested();
            if (reader.TileRawLength(x, z) is null or 0) continue;
            ref var tile = ref tiles[area.Slot(x, z)];
            if (previous != null && previous.Area.Contains(x, z))
                tile = previous.Tiles[previous.Area.Slot(x, z)];
            if (!reader.TryReadWindowTile(x, z, ref tile)) return null;
            if (tile == null) continue;
            loaded.Add(tile.Tile);
            AddOpenSeams(tile.Tile, x, z);
        }
        if (loaded.Count == 0) return null;

        var mesh = loaded.ToArray();
        var world = NavWorld.WithSeams(mesh, TileLinker.Link(mesh, tolerance), previous?.World);
        token.ThrowIfCancellationRequested();
        return new(path, stamp, fileLength, header, tolerance, area, tiles, world, new PointLocator(world, previous?.Locator), openings.ToArray());

        void AddOpenSeams(NavTile tile, int x, int z)
        {
            if (!HasUnloadedNeighbour(new(float.NegativeInfinity), new(float.PositiveInfinity), x, z)) return;
            const float padding = .02f;
            for (int poly = 0; poly < tile.PolyCount; ++poly)
            for (int local = 0; local < tile.EdgeCount(poly); ++local)
            {
                if (tile.EdgeKinds[tile.PolyStart[poly] + local] != EdgeKind.Seam) continue;
                var a = tile.VertexOf(poly, local);
                var b = tile.VertexOf(poly, local + 1);
                var p = new Vector2(tile.X[a], tile.Z[a]);
                var q = new Vector2(tile.X[b], tile.Z[b]);
                var min = Vector2.Min(p, q) - new Vector2(padding);
                var max = Vector2.Max(p, q) + new Vector2(padding);
                if (HasUnloadedNeighbour(min, max, x, z))
                    openings.Add((min, max, PolyRef.Make(loaded.Count - 1, poly)));
            }
        }

        bool HasUnloadedNeighbour(Vector2 min, Vector2 max, int x, int z)
        {
            var size = header.TileSize;
            for (int nz = z - 1; nz <= z + 1; ++nz)
            for (int nx = x - 1; nx <= x + 1; ++nx)
            {
                if ((nx, nz) == (x, z) || max.X < nx * size || min.X > (nx + 1) * size ||
                    max.Y < nz * size || min.Y > (nz + 1) * size)
                    continue;
                var length = reader.TileRawLength(nx, nz);
                if (length == null || length > 0 && !area.Contains(nx, nz))
                    return true;
            }
            return false;
        }
    }

    private volatile Window? cached;
    public uint? LoadedTerritory => cached?.Header.Territory;

    public static Vector3[] Floors(string path, ZoneFileHeader expected, float seamTolerance, Vector3 point, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!InBounds(point) || expected.TileSize <= 0 || !File.Exists(path)) return [];
        using var reader = ZoneFile.Open(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        if (reader.Header != expected) return [];
        int x = (int)MathF.Floor(point.X / expected.TileSize), z = (int)MathF.Floor(point.Z / expected.TileSize);
        var window = Load(reader, path, 0, 0, expected, seamTolerance, new(x-1,x+1,z-1,z+1), null, out _, token);
        if (window == null) return [];
        var hits = new List<(long Poly, Vector3 Point)>();
        window.Locator.Floors(point with { Y = float.MaxValue }, 0, hits);
        return hits.Where(h => Vector2.DistanceSquared(new(h.Point.X,h.Point.Z), new(point.X,point.Z)) < 0.001f)
            .Select(h => h.Point).OrderByDescending(p => p.Y).DistinctBy(p => MathF.Round(p.Y,1)).ToArray();
    }

    public static Vector3[] FloorsInside(string path, ZoneFileHeader expected, float seamTolerance, Vector3 center,
        float radius, float halfHeight, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!InBounds(center) || expected.TileSize <= 0 || !File.Exists(path)) return [];
        using var reader = ZoneFile.Open(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        if (reader.Header != expected) return [];
        int Tile(float value) => (int)MathF.Floor(value / expected.TileSize);
        var area = new Bounds(Tile(center.X - radius) - 1, Tile(center.X + radius) + 1,
            Tile(center.Z - radius) - 1, Tile(center.Z + radius) + 1);
        if (Load(reader, path, 0, 0, expected, seamTolerance, area, null, out _, token) is not { } window) return [];
        var found = new List<Vector3>();
        var hits = new List<(long Poly, Vector3 Point)>();
        for (int ring = 0; ring <= 4; ring++)
        for (int i = 0; i < (ring == 0 ? 1 : 8); i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.PI / 4);
            var at = center + new Vector3(cos, 0, sin) * (radius * ring / 4);
            hits.Clear();
            window.Locator.Floors(at with { Y = float.MaxValue }, 0, hits);
            foreach (var (_, point) in hits)
                if (MathF.Abs(point.Y - center.Y) <= halfHeight &&
                    Vector2.DistanceSquared(new(point.X, point.Z), new(at.X, at.Z)) < .001f)
                    found.Add(point);
        }
        return found.OrderBy(point => Vector3.DistanceSquared(point, center)).ToArray();
    }

    public RemoteWalkResult Measure(string path, ZoneFileHeader expected, float seamTolerance, Vector3 start, Vector3 goal,
        CancellationToken token = default) =>
        Measure(path, expected, seamTolerance, start, goal, false, token);

    public RemoteWalkResult Measure(string path, ZoneFileHeader expected, float seamTolerance, Vector3 start, Vector3 goal,
        bool resolveFloor, CancellationToken token, float approachRadius = 0)
    {
        token.ThrowIfCancellationRequested();
        var size = expected.TileSize;
        if (size <= 0 || !InBounds(start) || !InBounds(goal)) return default;
        var left = (int)MathF.Floor(MathF.Min(start.X, goal.X) / size);
        var right = (int)MathF.Floor(MathF.Max(start.X, goal.X) / size);
        var top = (int)MathF.Floor(MathF.Min(start.Z, goal.Z) / size);
        var bottom = (int)MathF.Floor(MathF.Max(start.Z, goal.Z) / size);
        var file = new FileInfo(path);
        if (!file.Exists) return default;
        var stamp = file.LastWriteTimeUtc.Ticks;
        var fileLength = file.Length;
        var window = cached;
        if (window != null && (window.Path != path || window.Stamp != stamp || window.FileLength != fileLength ||
            window.Header != expected || window.SeamTolerance != seamTolerance))
            window = null;
        ZoneFileReader? reader = null;
        try
        {
            var lastSearch = (Window?)null;
            RemoteWalkResult estimate = default;
            for (var margin = 1; margin <= 32; margin *= 2)
            {
                var area = new Bounds(left - margin, right + margin, top - margin, bottom + margin);
                if (window == null || !window.Area.Contains(area))
                {
                    reader ??= ZoneFile.Open(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
                    if (reader.Header != expected) return default;
                    window = Load(reader, path, stamp, fileLength, expected, seamTolerance, area, window, out var overBudget, token);
                    if (window == null)
                    {
                        if (!overBudget || !IsCurrent()) return default;
                        return resolveFloor && estimate.ResolvedFloor == null &&
                            Floors(path, expected, seamTolerance, goal, token) is [var floor, ..]
                            ? new(null) { ResolvedFloor = floor } : estimate;
                    }
                    cached = window;
                }
                if (ReferenceEquals(window, lastSearch)) continue;
                lastSearch = window;

                var from = window.Locator.Locate(start);
                if (from == PolyRef.None) return default;
                long to;
                var target = goal;
                if (resolveFloor)
                {
                    var floors = new List<(long Poly, Vector3 Point)>();
                    window.Locator.Floors(goal with { Y = 1024f }, 5f, floors);
                    if (floors.Count == 0) return default;
                    (to, target) = floors.MaxBy(hit => hit.Point.Y);
                }
                else
                {
                    to = window.Locator.Locate(goal);
                    if (to == PolyRef.None) return default;
                }
                var search = window.NeedsSearch(from, to, out var sealedApart);
                var route = search ? window.Walk(start, from, target, to, includeGeometry, token) : GroundPath.NotFound(default);
                token.ThrowIfCancellationRequested();
                if (route.Stats.NodeLimitHit) return default;
                var outside = window.OutsideLowerBound(start, target);
                if (route.Found && route.Length < outside)
                    return IsCurrent() ? new(MathF.Max(Vector3.Distance(start, target), (float)route.Length))
                        { Points = includeGeometry ? route.Points : null, CoveredStart = Covered(window), ResolvedFloor = resolveFloor ? target : null } : default;
                if (float.IsFinite(outside))
                    estimate = new(null) { LowerBound = outside, CoveredStart = Covered(window), ResolvedFloor = resolveFloor ? target : null };
                if (!route.Found && (window.OpenSeams.Length == 0 || sealedApart))
                {
                    if (approachRadius > 0)
                    {
                        var candidates = new List<(long Poly, Vector3 Point)>();
                        window.Locator.Within(target, approachRadius, 4, candidates);
                        foreach (var (poly, point) in candidates.OrderBy(c => Vector3.DistanceSquared(c.Point, target)))
                        {
                            if (poly == to || !window.NeedsSearch(from, poly, out _)) continue;
                            var approach = window.Walk(start, from, point, poly, includeGeometry, token);
                            if (approach.Stats.NodeLimitHit) return default;
                            if (approach.Found)
                                return IsCurrent() ? new((float)approach.Length)
                                    { Points = includeGeometry ? approach.Points : null, CoveredStart = Covered(window), ReachedApproach = true,
                                      ResolvedFloor = resolveFloor ? target : null } : default;
                        }
                    }
                    return IsCurrent() ? new(null, Disconnected: true) { ResolvedFloor = resolveFloor ? target : null } : default;
                }
                reader ??= ZoneFile.Open(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
                if (reader.Header != expected ||
                    !reader.Tiles.Any(tile => !window.Area.Contains(tile.X, tile.Z) && reader.TileRawLength(tile.X, tile.Z) > 0))
                    return default;
            }
            return default;
        }
        finally
        {
            reader?.Dispose();
        }

        bool Covered(Window loaded)
        {
            var floors = new List<(long Poly, Vector3 Point)>();
            loaded.Locator.Floors(start with { Y = 1024f }, 0, floors);
            return floors.Any(hit => hit.Point.Y > start.Y + 2 && hit.Point.X == start.X && hit.Point.Z == start.Z);
        }

        bool IsCurrent()
        {
            file.Refresh();
            return file.Exists && file.LastWriteTimeUtc.Ticks == stamp && file.Length == fileLength;
        }
    }

    private static bool InBounds(Vector3 point) =>
        MathF.Abs(point.X) <= 1024 && MathF.Abs(point.Z) <= 1024 && float.IsFinite(point.Y);
}
