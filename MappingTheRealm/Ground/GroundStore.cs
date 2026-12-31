using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using MappingTheRealm.Ground;
using MappingTheRealm.IO;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed record ZoneState(IReadOnlyList<SoupInput> Inputs, Dictionary<(int X, int Z), NavTile?> Meshes,
    Dictionary<(int X, int Z), TileEntry> Entries);

internal sealed class GroundStore(string ground, ZoneFileHeader header, ZoneFileHeader transfers,
    IReadOnlyDictionary<(int X, int Z), TileEntry> entries, IReadOnlyDictionary<(int X, int Z), NavTile?> tiles,
    bool complete, Action<Exception> warn)
{
    internal static readonly ulong[] NoNeighbours = [.. Enumerable.Repeat(TileReuse.NoTransfers, 8)];

    internal bool Complete => complete;
    internal int Count => entries.Count;
    internal ZoneFileHeader Transfers => transfers;

    internal byte[] StateOf(IReadOnlyDictionary<(int X, int Z), NavTile?> meshes)
    {
        using var changes = new MemoryStream();
        using var writer = new BinaryWriter(changes);
        foreach (var (tile, mesh) in meshes.OrderBy(t => t.Key.Z).ThenBy(t => t.Key.X))
        {
            var hash = mesh is null ? TileReuse.Absent : GroundTiles.MeshHash(mesh);
            if (entries.TryGetValue(tile, out var entry) && entry.Mesh == hash) continue;
            writer.Write(tile.X);
            writer.Write(tile.Z);
            writer.Write(hash);
        }
        return changes.Length == 0 ? [] : SHA256.HashData(changes.ToArray());
    }

    internal TileLayerReader? OpenLayer() => Read(() => GroundVariants.Open(ground, header));

    private T? Read<T>(Func<T?> read)
    {
        try { return read(); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            warn(ex);
            return default;
        }
    }

    internal bool InBase((int X, int Z) tile, TileFingerprint live) =>
        entries.TryGetValue(tile, out var entry) && tiles.ContainsKey(tile) && TileReuse.Matches(entry.Fingerprint, live);

    internal SavedTile? Mesh(TileLayerReader? layer, (int X, int Z) tile, TileFingerprint live) =>
        InBase(tile, live) ? new(entries[tile], tiles[tile], false) : Read(() => GroundVariants.Mesh(layer, tile, live, Reference(tile)));

    private BaseTile? Reference((int X, int Z) tile) =>
        tiles.TryGetValue(tile, out var mesh) && mesh != null && entries.TryGetValue(tile, out var entry) ? new(mesh, entry.Mesh) : null;

    internal SavedTile? Base((int X, int Z) tile, TileEntry inputs, Dictionary<(int X, int Z), TileReuse.WaveEntry>? waves = null)
    {
        NavTile? mesh = null;
        var known = entries.TryGetValue(tile, out var entry) && tiles.TryGetValue(tile, out mesh) && GroundVariants.Same(entry, inputs);
        if (!known) entry = inputs;
        TileReuse.WaveEntry? wave = waves != null && waves.TryGetValue(tile, out var job) && job.Mesh == entry.Mesh &&
            (job.MatchesInputs(entry) || known && job.Digest == null) ? job : null;
        return known || wave != null ? new(entry, mesh, known && entry.Neighbours[0] != TileReuse.NoTransfers, wave) : null;
    }

    internal SavedTile? Find(TileLayerReader? layer, (int X, int Z) tile, TileEntry inputs,
        Dictionary<(int X, int Z), TileReuse.WaveEntry>? waves = null)
    {
        var saved = Read(() => GroundVariants.Find(layer, tile, inputs, transfers, Reference(tile)));
        if (saved is { Jumps: true }) return saved;
        return Base(tile, inputs, waves) is { } known && (known.Jumps || saved?.Wave == null) ? known : saved;
    }

    internal Dictionary<(int X, int Z), TileReuse.WaveEntry>? ReadWaves() => Read(() =>
    {
        var path = ground + "waves";
        if (!File.Exists(path)) return null;
        using var stream = GroundTiles.OpenShared(path);
        return TileReuse.ReadWaves(stream, transfers);
    });

    internal List<((int X, int Z) Tile, NavTile Mesh)>? Finished(TileLayerReader? layer, ZoneState zone, IEnumerable<(int X, int Z)> touched)
    {
        var result = new List<((int X, int Z) Tile, NavTile Mesh)>();
        foreach (var tile in GroundTiles.WithNeighbours(touched))
        {
            if (zone.Meshes.GetValueOrDefault(tile) is not { PolyCount: > 0 }) continue;
            if (!zone.Entries.TryGetValue(tile, out var inputs) || Find(layer, tile, inputs) is not { Jumps: true, Mesh: { } mesh }) return null;
            result.Add((tile, mesh));
        }
        return result;
    }

    internal static HashSet<(int X, int Z)> NearTemporary(IEnumerable<((int X, int Z) Tile, TileEntry Entry)> tiles) =>
        GroundTiles.WithNeighbours(tiles.Where(t => t.Entry.Fingerprint.Items.Any(i => TileReuse.IsTemporary(i.Key))).Select(t => t.Tile));

    internal int Save(IReadOnlyDictionary<(int X, int Z), SavedTile> finished,
        Dictionary<(int X, int Z), TileReuse.WaveEntry>? waves, int limit, CancellationToken cancel)
    {
        var temporary = NearTemporary(finished.Select(t => (t.Key, t.Value.Entry)));
        var added = new Dictionary<(int X, int Z), SavedTile>();
        foreach (var (tile, found) in finished)
        {
            if (temporary.Contains(tile)) continue;
            var saved = found.Jumps && found.Mesh != null ? found
                : new(found.Entry with { Neighbours = NoNeighbours }, found.Mesh, false);
            if (entries.TryGetValue(tile, out var entry) && entry.Mesh == saved.Entry.Mesh && InBase(tile, saved.Entry.Fingerprint))
            {
                if (!saved.Jumps) continue;
                if (Base(tile, saved.Entry, waves) is { } known)
                {
                    if (GroundVariants.Merge(saved, known) is not { } merged) continue;
                    saved = merged;
                }
            }
            added.Add(tile, saved);
        }
        if (added.Count == 0) return 0;
        using var guard = new MeshFileLock(ground, cancel);
        return GroundVariants.Save(ground, header, transfers, added, Reference, cancel, limit);
    }

    internal void Archive(IReadOnlyDictionary<(int X, int Z), TileEntry> next, int limit, CancellationToken cancel)
    {
        var waves = ReadWaves();
        var old = new Dictionary<(int X, int Z), SavedTile>();
        foreach (var (tile, entry) in entries)
        {
            var jumps = entry.Neighbours[0] != TileReuse.NoTransfers;
            if (!tiles.TryGetValue(tile, out var mesh) || next.TryGetValue(tile, out var incoming) &&
                (jumps && mesh != null ? GroundVariants.Same(entry, incoming) || GroundVariants.Replaced(entry, incoming)
                    : TileReuse.MatchesGround(entry.Fingerprint, incoming.Fingerprint)))
                continue;
            old.Add(tile, jumps && mesh != null ? Base(tile, entry, waves)!.Value : new(entry with { Neighbours = NoNeighbours }, mesh, false));
        }
        GroundVariants.Save(ground, header, transfers, old, Reference, cancel, limit, next);
    }
}
