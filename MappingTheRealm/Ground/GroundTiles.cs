using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.Numerics;
using System.Text;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.IO;
using MappingTheRealm.Scene;
using MappingTheRealm.Transfers;

namespace MappingTheRealm.Navigation.Terrain;

public static class GroundTiles
{
    public const int SoupVersion = 1;
    private const float Height = 5000f;
    internal const float WorldLimit = 1024f;

    public static readonly BodyParams Body = new();
    public static readonly BuilderSettings Settings = new(Transfers: true);
    public static readonly BuilderSettings MeshSettings = Settings with { Transfers = false };
    public static float TileSize => Settings.TileSize;

    public static bool InGroup(ulong key, IReadOnlySet<ulong> groups) =>
        groups.Contains(key & 0xFFFFFFFF00000000UL) ||
        groups.Contains(key & 0xFFFFFFFFFF000000UL) ||
        groups.Contains(key & 0xFFFFFFFFFFFF0000UL) ||
        groups.Contains(key & 0xFFFFFFFFFFFFFF00UL);

    public static (int X0, int Z0, int X1, int Z1) TileRange(IReadOnlyList<SoupInput> inputs)
    {
        var bounds = Aabb.Empty;
        for (var i = 0; i < inputs.Count; i++)
            if (!GroundLimits.IsRange(inputs[i].Instance.Source))
                bounds = bounds.Union(inputs[i].LayoutBounds ?? inputs[i].Instance.Bounds);
        if (bounds.Min.X > bounds.Max.X) return (0, 0, -1, -1);
        var size = TileSize;
        var last = (int)(WorldLimit / size) - 1;
        var first = -last - 1;
        return (Math.Max(first, (int)MathF.Floor(bounds.Min.X / size)),
            Math.Max(first, (int)MathF.Floor(bounds.Min.Z / size)),
            Math.Min(last, (int)MathF.Floor(bounds.Max.X / size)),
            Math.Min(last, (int)MathF.Floor(bounds.Max.Z / size)));
    }

    public static CollisionSoup Soup(IReadOnlyList<SoupInput> inputs, int x, int z)
    {
        var region = SoupRegion(x, z);
        var soup = GroundSoupAdapter.Build(inputs, region, Body).Body;
        return soup.Count == 0 ? soup : soup.WithLimits(Limits(inputs, region));
    }

    private static bool HasGround(SoupInput input, Aabb region) => !GroundLimits.IsRange(input.Instance.Source) &&
        input.Instance.Bounds.Intersects(region) &&
        !(input.Instance.Source == InstanceSource.Collider && MaterialRules.Conditional(input.Instance.Material)) &&
        !(input.Instance.Kind is InstanceKind.Terrain or InstanceKind.FileMesh && input.Mesh is null);

    private static GroundLimits? Limits(IReadOnlyList<SoupInput> inputs, Aabb region)
    {
        var ranges = new List<SceneInstance>();
        var ground = Aabb.Empty;
        for (var i = 0; i < inputs.Count; i++)
            if (GroundLimits.IsRange(inputs[i].Instance.Source)) ranges.Add(inputs[i].Instance);
            else if (HasGround(inputs[i], region)) ground = ground.Union(inputs[i].Instance.Bounds);
        return ranges.Count == 0 || ground.Min.Y > ground.Max.Y ? null
            : GroundLimits.From(ranges, new(region.Min with { Y = ground.Min.Y }, region.Max with { Y = ground.Max.Y }));
    }

    internal static bool HasMapArea(IReadOnlyList<SoupInput> inputs) => inputs.Any(input => input.Instance.Source == InstanceSource.MapRange);

    internal static bool[] Unlandable(CollisionSoup soup, NavTile mesh, bool[] wanted)
    {
        var body = new BodyQueries(soup, new CollisionBvh(soup), Body);
        var result = new bool[mesh.PolyCount];
        for (var p = 0; p < result.Length; p++)
        {
            if (!wanted[p]) continue;
            var centre = Vector3.Zero;
            var corners = mesh.EdgeCount(p);
            for (var e = 0; e < corners; e++)
            {
                var v = mesh.VertexOf(p, e);
                centre += new Vector3(mesh.X[v], mesh.Y[v], mesh.Z[v]);
            }
            result[p] = body.StandingTriangle(centre / corners, 1.5f, out var triangle) && (soup.Flags[triangle] & TriangleFlags.Unlandable) != 0;
        }
        return result;
    }

    public static List<(int X, int Z)> TouchedTiles(IReadOnlyList<(Vector2 Min, Vector2 Max)> areas, int x0, int z0, int x1, int z1)
    {
        var size = TileSize;
        var margin = Settings.SoupMargin;
        var result = new List<(int X, int Z)>();
        var seen = new HashSet<(int X, int Z)>();
        for (var a = 0; a < areas.Count; a++)
        {
            var (min, max) = areas[a];
            int ax0 = Math.Max(x0, (int)MathF.Ceiling((min.X - margin) / size - 1)), ax1 = Math.Min(x1, (int)MathF.Floor((max.X + margin) / size));
            int az0 = Math.Max(z0, (int)MathF.Ceiling((min.Y - margin) / size - 1)), az1 = Math.Min(z1, (int)MathF.Floor((max.Y + margin) / size));
            for (var z = az0; z <= az1; z++)
                for (var x = ax0; x <= ax1; x++)
                    if (seen.Add((x, z)))
                        result.Add((x, z));
        }
        return result;
    }

    internal static (Vector2 Min, Vector2 Max) ChangedBounds(IReadOnlyList<(Vector2 Min, Vector2 Max)> areas)
    {
        var (min, max) = areas[0];
        for (var i = 1; i < areas.Count; i++)
            (min, max) = (Vector2.Min(min, areas[i].Min), Vector2.Max(max, areas[i].Max));
        var margin = new Vector2(Settings.SoupMargin);
        (min, max) = ((min - margin) / TileSize, (max + margin) / TileSize);
        return (new Vector2(MathF.Floor(min.X), MathF.Floor(min.Y)) * TileSize, new Vector2(MathF.Ceiling(max.X), MathF.Ceiling(max.Y)) * TileSize);
    }

    internal sealed class RecentLiveCaches
    {
        private (string Key, LiveCache Cache)? current, previous;

        internal LiveCache Get(string key, bool reset = false)
        {
            if (current?.Key != key)
            {
                (current, previous) = (previous, current);
            }
            if (reset || current?.Key != key)
                current = (key, new LiveCache());
            return current.Value.Cache;
        }
    }

    internal sealed class LiveCache
    {
        internal readonly Variants<NavTile> Meshes = new(4);
        internal readonly Variants<TileTransfers> Jumps = new(8);
    }

    internal sealed class Variants<T>(int limit) where T : class
    {
        private sealed record Entry(ulong Soup, ulong Mesh, ulong[] Neighbours, T? Value);
        private readonly ConcurrentDictionary<int, List<Entry>> tiles = new();

        internal bool TryGet(int id, ulong soup, ulong mesh, ulong[] neighbours, out T? value)
        {
            if (tiles.TryGetValue(id, out var entries))
                lock (entries)
                    foreach (var e in entries)
                        if (e.Soup == soup && e.Mesh == mesh && e.Neighbours.AsSpan().SequenceEqual(neighbours))
                        {
                            value = e.Value;
                            return true;
                        }
            value = null;
            return false;
        }

        internal void Save(int id, ulong soup, ulong mesh, ulong[] neighbours, T? value)
        {
            var entries = tiles.GetOrAdd(id, static _ => []);
            lock (entries)
            {
                if (TryGet(id, soup, mesh, neighbours, out _)) return;
                if (entries.Count == limit) entries.RemoveAt(0);
                entries.Add(new(soup, mesh, neighbours, value));
            }
        }
    }

    internal static List<SoupInput> SwitchGate(IReadOnlyList<SoupInput> inputs, SoupInput gate)
    {
        var alternate = new List<SoupInput>(inputs);
        if (alternate.RemoveAll(i => i.Instance.Source == InstanceSource.Collider && i.Instance.Key == gate.Instance.Key) == 0)
            alternate.Add(gate);
        return alternate;
    }

    internal static List<((int X, int Z) Tile, NavTile Mesh)> PrepareGate(IReadOnlyList<SoupInput> inputs, SoupInput gate,
        IReadOnlyList<(int X, int Z)> touched, IReadOnlyDictionary<(int X, int Z), NavTile?> existing,
        LiveCache cache, CancellationToken cancel, int workers = 1,
        Func<IReadOnlyList<SoupInput>, (int X, int Z), SavedTile?>? stored = null)
    {
        List<((int X, int Z) Tile, NavTile Mesh)> Rebuild(IReadOnlyList<SoupInput> state) => RebuildTouched(state, touched, existing,
            false, cache, workers, out _, out _, cancel, stored == null ? null : tile => stored(state, tile));
        var switched = Rebuild(SwitchGate(inputs, gate));
        Rebuild(inputs);
        return switched;
    }

    internal static WalkingChange PrepareWalking(IReadOnlyList<SoupInput> inputs, IReadOnlyList<(int X, int Z)> touched,
        IReadOnlyDictionary<(int X, int Z), NavTile?> existing, IReadOnlyList<(Vector2 Min, Vector2 Max)> areas,
        LiveCache? cache, int workers, out int reusedMeshes, CancellationToken cancel, Func<(int X, int Z), SavedTile?>? stored = null)
    {
        var tiles = touched.ToHashSet();
        return new(RebuildTouched(inputs, touched, existing, false, cache, workers, out reusedMeshes, out _, cancel, stored)
            .Where(r => tiles.Contains(r.Tile)).ToDictionary(r => r.Tile, r => r.Mesh), areas);
    }

    public static List<((int X, int Z) Tile, NavTile Mesh)> RebuildTouched(IReadOnlyList<SoupInput> inputs,
        IReadOnlyList<(int X, int Z)> touched, IReadOnlyDictionary<(int X, int Z), NavTile?> existing, bool withJumps,
        CancellationToken cancel) => RebuildTouched(inputs, touched, existing, withJumps, null, 1, out _, out _, cancel);

    internal static bool CanLoadWithoutBuilding(IReadOnlyList<SoupInput> inputs,
        IReadOnlyDictionary<(int X, int Z), TileEntry> entries, int x0, int z0, int x1, int z1,
        bool withJumps, bool jumpsComplete, Dictionary<(int X, int Z), TileFingerprint> fingerprints, CancellationToken cancel,
        GroundStore? store = null)
    {
        if (withJumps && !jumpsComplete) return false;
        using var layer = store?.OpenLayer();
        var found = new Dictionary<(int X, int Z), TileEntry>();
        var buffer = new List<FingerprintItem>();
        for (var z = z0; z <= z1; z++)
            for (var x = x0; x <= x1; x++)
            {
                cancel.ThrowIfCancellationRequested();
                var fingerprint = Fingerprint(inputs, x, z, buffer);
                if (!entries.TryGetValue((x, z), out var entry) || !TileReuse.Matches(entry.Fingerprint, fingerprint))
                {
                    if (store?.Mesh(layer, (x, z), fingerprint) is not { } saved) return false;
                    entry = saved.Entry;
                }
                fingerprints[(x, z)] = fingerprint;
                found[(x, z)] = entry;
            }
        if (!withJumps) return true;
        foreach (var (tile, entry) in found)
        {
            cancel.ThrowIfCancellationRequested();
            if (entry.Mesh == TileReuse.Absent) continue;
            var inputsHere = new TileEntry(fingerprints[tile], entry.Mesh, NeighbourHashes(found, tile));
            if (!(entries.TryGetValue(tile, out var known) && GroundVariants.Same(known, inputsHere)) &&
                store?.Find(layer, tile, inputsHere) is not { Jumps: true }) return false;
        }
        return true;
    }

    private static ulong[] NeighbourHashes(Dictionary<(int X, int Z), TileEntry> entries, (int X, int Z) tile)
    {
        Span<(int X, int Z)> adjacent = stackalloc (int, int)[8];
        Neighbours(tile.X, tile.Z, adjacent);
        var hashes = new ulong[8];
        for (var n = 0; n < hashes.Length; n++)
            hashes[n] = entries.TryGetValue(adjacent[n], out var near) ? near.Mesh : TileReuse.Absent;
        return hashes;
    }

    internal static HashSet<(int X, int Z)> WithNeighbours(IEnumerable<(int X, int Z)> tiles)
    {
        var all = new HashSet<(int X, int Z)>();
        Span<(int X, int Z)> adjacent = stackalloc (int, int)[8];
        foreach (var tile in tiles)
        {
            all.Add(tile);
            Neighbours(tile.X, tile.Z, adjacent);
            foreach (var near in adjacent) all.Add(near);
        }
        return all;
    }

    internal static void UpdateEntries(ZoneState zone, IReadOnlyCollection<(int X, int Z)> changed, bool withJumps)
    {
        foreach (var tile in changed)
            zone.Entries[tile] = new(Fingerprint(zone.Inputs, tile.X, tile.Z),
                zone.Meshes.GetValueOrDefault(tile) is { PolyCount: > 0 } mesh ? MeshHash(mesh) : TileReuse.Absent, GroundStore.NoNeighbours);
        if (!withJumps) return;
        foreach (var tile in WithNeighbours(changed))
            if (zone.Entries.TryGetValue(tile, out var entry))
                zone.Entries[tile] = entry with { Neighbours = NeighbourHashes(zone.Entries, tile) };
    }

    internal static bool SameInputs(IReadOnlyList<SoupInput> before, IReadOnlyList<SoupInput> after)
    {
        if (before.Count != after.Count) return false;
        for (int i = 0; i < before.Count; i++)
        {
            var a = before[i];
            var b = after[i];
            if (a.Instance != b.Instance || !Nullable.Equals(a.LayoutBounds, b.LayoutBounds) || (a.Mesh == null) != (b.Mesh == null) ||
                TileReuse.Item(a.Instance, a.Mesh, a.InstanceSet, a.InstanceClear, a.TriangleSet) !=
                TileReuse.Item(b.Instance, b.Mesh, b.InstanceSet, b.InstanceClear, b.TriangleSet)) return false;
        }
        return true;
    }

    internal static bool CanPatchDuty(int total, int changed, bool complete, bool duty, bool prebuild) =>
        complete && duty && !prebuild && changed is > 0 and <= 4 && changed * 16 <= total;

    internal static List<((int X, int Z) Tile, NavTile Mesh)> RebuildTouched(IReadOnlyList<SoupInput> inputs,
        IReadOnlyList<(int X, int Z)> touched, IReadOnlyDictionary<(int X, int Z), NavTile?> existing, bool withJumps,
        LiveCache? cache, int workers, out int reusedMeshes, out int reusedJumps, CancellationToken cancel,
        Func<(int X, int Z), SavedTile?>? stored = null)
    {
        reusedMeshes = 0;
        var hits = 0;
        var ids = new HashSet<int>();
        var touchedSet = new HashSet<(int X, int Z)>();
        var rebuilt = new Dictionary<(int X, int Z), NavTile>();
        var soups = new Dictionary<(int X, int Z), (CollisionSoup Body, ulong Hash)>();
        var order = new List<(int X, int Z)>();
        foreach (var tile in touched)
            if (touchedSet.Add(tile))
            {
                ids.Add(TileBuilder.TileId(tile.X, tile.Z));
                order.Add(tile);
            }
        var built = new (CollisionSoup Soup, ulong Hash, NavTile? Mesh, bool Reused)[order.Count];
        ForEachTile(order.Count, workers, i =>
        {
            var tile = order[i];
            var id = TileBuilder.TileId(tile.X, tile.Z);
            var soup = Soup(inputs, tile.X, tile.Z);
            var hash = cache == null ? 0 : SoupHash(soup);
            NavTile? mesh = null;
            var reused = cache != null && cache.Meshes.TryGet(id, hash, 0, [], out mesh);
            if (!reused)
            {
                var saved = stored?.Invoke(tile);
                reused = saved != null;
                mesh = saved is { } found ? found.Mesh : BuildMesh(soup, tile.X, tile.Z, cancel, out _);
                cache?.Meshes.Save(id, hash, 0, [], mesh);
            }
            built[i] = (soup, hash, mesh, reused);
        }, cancel);
        for (var i = 0; i < built.Length; i++)
        {
            var tile = order[i];
            var (soup, hash, mesh, reused) = built[i];
            if (reused) reusedMeshes++;
            if (mesh is null && existing.GetValueOrDefault(tile) is null)
                continue;
            rebuilt[tile] = mesh ?? new NavTile(TileBuilder.TileId(tile.X, tile.Z), [], [], [], [0], [], [], []);
            soups[tile] = (soup, hash);
        }
        order.RemoveAll(tile => !rebuilt.ContainsKey(tile));
        TileTransfers Transfers((int X, int Z) tile, NavTile mesh)
        {
            var touchedHere = soups.TryGetValue(tile, out var input);
            var soup = touchedHere ? input.Body : Soup(inputs, tile.X, tile.Z);
            var around = Around(tile, near => rebuilt.TryGetValue(near, out var next) ? next : existing.GetValueOrDefault(near));
            if (cache == null) return GenerateTransfers(soup, mesh, around, cancel).Normal;
            var hash = touchedHere ? input.Hash : SoupHash(soup);
            var geometry = MeshHash(mesh);
            var adjacent = around.Select(MeshHash).ToArray();
            if (cache.Jumps.TryGet(mesh.Id, hash, geometry, adjacent, out var saved) && saved != null)
            {
                Interlocked.Increment(ref hits);
                return saved;
            }
            var generated = GenerateTransfers(soup, mesh, around, cancel).Normal;
            cache.Jumps.Save(mesh.Id, hash, geometry, adjacent, generated);
            return generated;
        }
        var jobs = new List<((int X, int Z) Tile, NavTile Mesh)>();
        if (withJumps)
        {
            foreach (var tile in order)
                if (rebuilt[tile].PolyCount > 0) jobs.Add((tile, rebuilt[tile]));
            foreach (var (tile, mesh) in existing)
                if (mesh is { PolyCount: > 0 } && !touchedSet.Contains(tile))
                    foreach (var t in touchedSet)
                        if (Math.Abs(tile.X - t.X) <= 1 && Math.Abs(tile.Z - t.Z) <= 1)
                        {
                            jobs.Add((tile, mesh));
                            break;
                        }
        }
        var generated = new TileTransfers[jobs.Count];
        ForEachTile(jobs.Count, workers, i => generated[i] = Transfers(jobs[i].Tile, jobs[i].Mesh), cancel);
        var byTile = new Dictionary<(int X, int Z), TileTransfers>(jobs.Count);
        for (var i = 0; i < jobs.Count; ++i) byTile.Add(jobs[i].Tile, generated[i]);
        var result = new List<((int X, int Z) Tile, NavTile Mesh)>();
        foreach (var tile in order)
        {
            var mesh = rebuilt[tile];
            result.Add((tile, mesh.WithTransfers(byTile.GetValueOrDefault(tile) ?? TileTransfers.Empty(mesh.PolyCount))));
        }
        var kept = new List<(int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly, Vector2 Direction,
            TransferKind Kind, float Cost, float FromRest)>();
        foreach (var (tile, mesh) in existing)
        {
            if (mesh is not { PolyCount: > 0 } || touchedSet.Contains(tile))
                continue;
            var near = byTile.GetValueOrDefault(tile);
            var transfers = mesh.Transfers;
            var lands = false;
            for (var i = 0; i < transfers.Count && !lands; i++)
                lands = ids.Contains(transfers.LandingTile[i]);
            if (!lands && near == null)
                continue;
            kept.Clear();
            for (var p = 0; p < mesh.PolyCount; p++)
                for (var i = transfers.PolyStart[p]; i < transfers.PolyStart[p + 1]; i++)
                    if (!ids.Contains(transfers.LandingTile[i]))
                        kept.Add((p, transfers.Takeoff[i], transfers.Landing[i], transfers.LandingTile[i], transfers.LandingPoly[i],
                            transfers.Direction[i], transfers.Kind[i], transfers.Cost[i], transfers.Rest[i]));
            var unchanged = kept.Count;
            if (near != null)
            {
                cancel.ThrowIfCancellationRequested();
                for (var p = 0; p < mesh.PolyCount; p++)
                    for (var i = near.PolyStart[p]; i < near.PolyStart[p + 1]; i++)
                        if (ids.Contains(near.LandingTile[i]))
                            kept.Add((p, near.Takeoff[i], near.Landing[i], near.LandingTile[i], near.LandingPoly[i],
                                near.Direction[i], near.Kind[i], near.Cost[i], near.Rest[i]));
            }
            if (!lands && kept.Count == unchanged)
                continue;
            result.Add((tile, mesh.WithTransfers(TileTransfers.Group(mesh.PolyCount, kept))));
        }
        reusedJumps = hits;
        return result;
    }

    internal static void Remember(IReadOnlyList<SoupInput> inputs, IReadOnlyList<(int X, int Z)> tiles,
        IReadOnlyDictionary<(int X, int Z), NavTile?> meshes, HashSet<(int X, int Z)> incomplete, LiveCache cache, int workers, CancellationToken cancel)
    {
        var order = WithNeighbours(tiles).Where(tile => meshes.ContainsKey(tile) &&
            !incomplete.Any(i => Math.Abs(i.X - tile.X) <= 1 && Math.Abs(i.Z - tile.Z) <= 1)).ToArray();
        ForEachTile(order.Length, workers, i =>
        {
            var tile = order[i];
            var mesh = meshes[tile] is { PolyCount: > 0 } filled ? filled : null;
            var id = TileBuilder.TileId(tile.X, tile.Z);
            var hash = SoupHash(Soup(inputs, tile.X, tile.Z));
            cache.Meshes.Save(id, hash, 0, [], mesh);
            if (mesh != null)
                cache.Jumps.Save(id, hash, MeshHash(mesh), Around(tile, meshes.GetValueOrDefault).Select(MeshHash).ToArray(), mesh.Transfers);
        }, cancel);
    }

    internal static List<NavTile> Around((int X, int Z) tile, Func<(int X, int Z), NavTile?> find)
    {
        var around = new List<NavTile>(8);
        Span<(int X, int Z)> neighbours = stackalloc (int, int)[8];
        Neighbours(tile.X, tile.Z, neighbours);
        foreach (var near in neighbours)
            if (find(near) is { PolyCount: > 0 } neighbour) around.Add(neighbour);
        return around;
    }

    internal static void ForEachTile(int count, int workers, Action<int> build, CancellationToken cancel)
    {
        Parallel.For(0, count, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = Math.Max(1, workers) }, () =>
            {
                var previous = Thread.CurrentThread.Priority;
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                return previous;
            },
            (i, _, previous) =>
            {
                build(i);
                return previous;
            }, static previous => Thread.CurrentThread.Priority = previous);
    }

    private static Aabb SoupRegion(int x, int z)
    {
        var size = TileSize;
        return new Aabb(new(x * size - Settings.SoupMargin, -Height, z * size - Settings.SoupMargin),
            new((x + 1) * size + Settings.SoupMargin, Height, (z + 1) * size + Settings.SoupMargin));
    }

    public static TileFingerprint Fingerprint(IReadOnlyList<SoupInput> inputs, int x, int z, List<FingerprintItem>? buffer = null)
    {
        buffer ??= new List<FingerprintItem>();
        buffer.Clear();
        var region = SoupRegion(x, z);
        var limited = Limits(inputs, region) != null;
        SoupInput? area = null;
        var covered = false;
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            var instance = input.Instance;
            if (limited && instance.Source == InstanceSource.MapRange)
            {
                if (area is not { } first || instance.Key < first.Instance.Key) area = input;
                covered |= instance.Bounds.Intersects(region);
            }
            if (GroundLimits.IsRange(instance.Source) ? !limited || !instance.Bounds.Intersects(region) : !HasGround(input, region))
                continue;
            buffer.Add(TileReuse.Item(instance, input.Mesh, input.InstanceSet, input.InstanceClear, input.TriangleSet));
        }
        // Outside every map area nothing is walkable, which must not look like a scene without map areas.
        if (!covered && area is { } far)
            buffer.Add(TileReuse.Item(far.Instance, null, far.InstanceSet, far.InstanceClear, null));
        return TileReuse.Fingerprint(buffer);
    }

    public static NavTile? BuildMesh(CollisionSoup soup, int x, int z, CancellationToken cancel, out long buildTicks)
    {
        buildTicks = 0;
        var size = TileSize;
        if (!AnyWalkable(soup, x * size, z * size, (x + 1) * size, (z + 1) * size))
            return null;
        cancel.ThrowIfCancellationRequested();
        var start = Stopwatch.GetTimestamp();
        var builder = new TileBuilder(new BodyQueries(soup, new CollisionBvh(soup), Body), Body, MeshSettings) { MaxParallelism = 1 };
        var tile = builder.Build(x, z, soup.Bounds.Min.Y - 1, soup.Bounds.Max.Y + 1, false, cancel).Tile;
        buildTicks = Stopwatch.GetTimestamp() - start;
        return tile;
    }

    public static (TileTransfers Normal, GapFillState State) GenerateTransfers(CollisionSoup soup, NavTile mesh, IReadOnlyList<NavTile> neighbours, CancellationToken cancel) =>
        new TransferGenerator(new BodyQueries(soup, new CollisionBvh(soup), Body), Body, new JumpPhysics())
            .GenerateNormal(mesh, neighbours, Settings.SeamHeightTolerance, cancel);

    public static TileTransfers GenerateExtendedTransfers(CollisionSoup soup, NavTile mesh, IReadOnlyList<NavTile> neighbours,
        GapFillState state, CancellationToken cancel) =>
        new TransferGenerator(new BodyQueries(soup, new CollisionBvh(soup), Body), Body, new JumpPhysics())
            .GenerateExtended(mesh, neighbours, Settings.SeamHeightTolerance, state, cancel);

    public static TileTransfers GenerateWaveTransfers(BodyQueries body, NavTile mesh, IReadOnlyList<NavTile> neighbours,
        bool[] mask, CancellationToken cancel, NavWorld? linkedWorld = null, PointLocator? locator = null)
    {
        return new TransferGenerator(body, Body, new JumpPhysics(), linkedWorld, linkedWorld is null ? null : locator)
            .Generate(mesh, neighbours, Settings.SeamHeightTolerance, mask, cancel);
    }

    public static void Neighbours(int x, int z, Span<(int X, int Z)> neighbours)
    {
        if (neighbours.Length != 8) throw new ArgumentException("Expected eight neighbours", nameof(neighbours));
        var n = 0;
        for (var dz = -1; dz <= 1; dz++)
            for (var dx = -1; dx <= 1; dx++)
                if (dx != 0 || dz != 0)
                    neighbours[n++] = (x + dx, z + dz);
    }

    public static ulong SoupHash(CollisionSoup soup) => TileReuse.SoupHash(soup);
    public static ulong MeshHash(NavTile tile) => TileReuse.MeshHash(tile);
    public static Reuse Decide(TileEntry? cached, TileFingerprint fingerprint, ReadOnlySpan<ulong> neighbourHashes) => TileReuse.Decide(cached, fingerprint, neighbourHashes);
    public static TileEntry Entry(TileFingerprint fingerprint, ulong meshHash, ulong[] neighbourHashes) => new(fingerprint, meshHash, (ulong[])neighbourHashes.Clone());

    public static ulong SceneHash(string baseKey, int customizationVersion)
    {
        var bytes = Encoding.UTF8.GetBytes($"{baseKey}|{customizationVersion}|{SoupVersion}");
        ulong hash = 14695981039346656037;
        foreach (var b in bytes)
            hash = unchecked((hash ^ b) * 1099511628211);
        return hash;
    }

    public static ulong SeedHash(ulong sceneHash, IReadOnlyList<Vector3> seeds, bool includeNarrowWalks = false)
    {
        var hash = includeNarrowWalks ? AddFloat(sceneHash, 3f) : sceneHash;
        for (var i = 0; i < seeds.Count; i++)
        {
            var seed = seeds[i];
            hash = AddFloat(hash, seed.X);
            hash = AddFloat(hash, seed.Y);
            hash = AddFloat(hash, seed.Z);
        }
        return hash;
    }

    private static ulong AddFloat(ulong hash, float value)
    {
        var bits = BitConverter.SingleToUInt32Bits(value);
        for (var i = 0; i < 4; i++) hash = unchecked((hash ^ (byte)(bits >> (8 * i))) * 1099511628211UL);
        return hash;
    }

    public static ZoneFileHeader Header(uint territory, ulong sceneHash) =>
        new(territory, sceneHash, BuilderHash.Compute(Settings, Body), (int)TileSize);

    public static ZoneFileHeader TransferHeader(uint territory, ulong sceneHash)
    {
        var header = Header(territory, sceneHash);
        return header with { BuilderHash = AddFloat(header.BuilderHash, GroundLimits.Disabled ? 2f : 3f) };
    }

    public static (string Ground, string Tiles, string Jumps) CacheFiles(string folder, string baseKey)
    {
        var ground = Path.Combine(folder, $"{baseKey}.ground");
        return (ground, ground + "tiles", ground + "jumps");
    }

    internal static Dictionary<(int X, int Z), NavTile?> ReadCached(string path, ZoneFileReader reader,
        Dictionary<(int X, int Z), TileEntry> entries, Func<(int X, int Z), bool> inRange,
        bool withJumps, TileLayerReader? jumps, int workers, CancellationToken cancel,
        out bool jumpsComplete, out int mismatched)
    {
        var keys = reader.Tiles;
        var staged = new (NavTile? Mesh, bool Valid, bool Mismatch, bool MissingJumps)[keys.Count];
        int readers = keys.Count < 32 ? 1 : Math.Clamp(workers, 1, 4);
        void ReadRange(int worker)
        {
            cancel.ThrowIfCancellationRequested();
            using var extra = worker == 0 ? null : ZoneFile.Open(File.OpenRead(path));
            var source = extra ?? reader;
            var heights = new ZoneFileReader.HeightBuffer();
            if (source.Header != reader.Header || source.Format != reader.Format || source.Tiles.Count != keys.Count)
                throw new InvalidDataException("Ground archive changed while loading");
            for (int i = keys.Count * worker / readers; i < keys.Count * (worker + 1) / readers; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var t = keys[i];
                if (!inRange(t) || !entries.TryGetValue(t, out var entry) || !source.TryReadPacked(t.X, t.Z, out var mesh, heights))
                    continue;
                if (mesh != null && mesh.Id != TileBuilder.TileId(t.X, t.Z))
                    throw new InvalidDataException($"tile ({t.X},{t.Z}) carries id {mesh.Id}");
                if (entry.Mesh != (mesh is null ? TileReuse.Absent : TileReuse.MeshHash(mesh, heights.ForHash(mesh))) || entry.Neighbours is not { Length: 8 })
                {
                    staged[i].Mismatch = true;
                    continue;
                }
                bool missing = false;
                if (mesh != null)
                {
                    if (withJumps && entry.Neighbours[0] != TileReuse.NoTransfers && jumps != null &&
                        jumps.TryRead(t.X, t.Z, out var hash, out var raw) && hash == entry.Mesh)
                        mesh = mesh.WithTransfers(TransferBlob.Decode(raw, mesh.Id, mesh.PolyCount));
                    else missing = true;
                }
                staged[i] = (mesh, true, false, missing);
            }
        }

        if (readers == 1) ReadRange(0);
        else
            try { Parallel.For(0, readers, new ParallelOptions { CancellationToken = cancel, MaxDegreeOfParallelism = readers }, ReadRange); }
            catch (AggregateException ex) { ExceptionDispatchInfo.Throw(ex.InnerExceptions[0]); }
        cancel.ThrowIfCancellationRequested();
        var loaded = new Dictionary<(int X, int Z), NavTile?>(keys.Count);
        var noJumps = new ulong[8];
        Array.Fill(noJumps, TileReuse.NoTransfers);
        jumpsComplete = jumps != null;
        mismatched = 0;
        for (int i = 0; i < keys.Count; i++)
        {
            var result = staged[i];
            if (result.Mismatch) { mismatched++; jumpsComplete = false; }
            if (!result.Valid) continue;
            var t = keys[i];
            if (result.MissingJumps)
            {
                jumpsComplete = false;
                entries[t] = entries[t] with { Neighbours = noJumps };
            }
            loaded.Add(t, result.Mesh);
        }
        return loaded;
    }

    internal static bool WriteWalkingTiles(string folder, string baseKey, ZoneFileHeader header, int previousCount,
        Dictionary<(int X, int Z), NavTile?> meshes, Dictionary<(int X, int Z), TileEntry> entries)
    {
        if (entries.Count <= previousCount) return false;
        var path = CacheFiles(folder, baseKey).Ground;
        if (File.Exists(path))
        {
            using var prior = ZoneFile.Open(File.OpenRead(path));
            if (prior.Header != header || prior.Tiles.Count != previousCount) return false;
        }
        var tiles = new List<(int, int, NavTile?)>(entries.Count);
        foreach (var tile in entries.Keys)
            tiles.Add((tile.X, tile.Z, meshes[tile]));
        Write(folder, baseKey, header, null, tiles, entries);
        return true;
    }

    public static void Write(string folder, string baseKey, ZoneFileHeader header, ZoneFileHeader? jumpsHeader,
        IReadOnlyList<(int X, int Z, NavTile? Tile)> tiles, IReadOnlyDictionary<(int X, int Z), TileEntry> entries)
    {
        var files = CacheFiles(folder, baseKey);
        Directory.CreateDirectory(folder);
        var polygons = new List<(int X, int Z, NavTile? Tile)>(tiles.Count);
        var jumps = jumpsHeader is null ? null : new List<(int X, int Z, ulong Mesh, byte[] Raw)>(tiles.Count);
        foreach (var (x, z, tile) in tiles)
        {
            polygons.Add((x, z, tile is null || tile.Transfers.Count == 0 ? tile : tile.WithTransfers(TileTransfers.Empty(tile.PolyCount))));
            if (jumps is not null && tile is not null)
                jumps.Add((x, z, MeshHash(tile), TransferBlob.Encode(tile.Transfers)));
        }
        var tmp = files.Ground + ".tmp";
        ZoneFileReader? previous = null;
        if (File.Exists(files.Ground))
        {
            try { previous = ZoneFile.Open(File.OpenRead(files.Ground)); }
            catch (Exception ex) when (ex is InvalidDataException or IOException) { }
        }
        using (previous)
        using (var stream = File.Create(tmp))
            ZoneFile.Write(stream, header, polygons, previous);
        Publish(tmp, files.Ground);
        tmp = files.Tiles + ".tmp";
        using (var stream = File.Create(tmp))
            TileReuse.WritePacked(stream, raw => TileReuse.WriteEntries(raw, entries));
        Publish(tmp, files.Tiles);
        if (jumps is null)
            return;
        tmp = files.Jumps + ".tmp";
        using (var stream = File.Create(tmp))
            TileLayerFile.Write(stream, TileLayerKind.Jumps, jumpsHeader!, jumps);
        Publish(tmp, files.Jumps);
    }

    internal static FileStream OpenShared(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    internal static void Publish(string temp, string path)
    {
        for (var attempt = 1; ; attempt++)
            try
            {
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 20 && File.Exists(temp))
            {
                Thread.Sleep(100);
            }
    }

    private static bool AnyWalkable(CollisionSoup soup, float x0, float z0, float x1, float z1)
    {
        var flags = soup.Flags;
        var bounds = soup.TriangleBounds;
        for (var i = 0; i < soup.Count; i++)
            if ((flags[i] & TriangleFlags.Walkable) != 0 && bounds[i].Min.X <= x1 && bounds[i].Max.X >= x0 && bounds[i].Min.Z <= z1 && bounds[i].Max.Z >= z0 &&
                soup.Limits?.MayAllow(new(Vector3.Max(bounds[i].Min, new(x0, float.MinValue, z0)), Vector3.Min(bounds[i].Max, new(x1, float.MaxValue, z1)))) != false)
                return true;
        return false;
    }
}
