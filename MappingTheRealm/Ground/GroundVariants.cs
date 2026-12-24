using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.IO;

namespace MappingTheRealm.Navigation.Terrain;

internal static class GroundVariants
{
    internal static TileLayerReader? Open(string ground, ZoneFileHeader header)
    {
        var path = ground + "variants";
        if (!File.Exists(path)) return null;
        var layer = TileLayerFile.Open(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete));
        if (layer.Kind == TileLayerKind.GroundVariants && layer.Header == header) return layer;
        layer.Dispose();
        return null;
    }

    private static bool Find(byte[] history, (int X, int Z) tile, TileFingerprint live,
        out TileEntry entry, out ArraySegment<byte> polygons)
    {
        using var buffer = new MemoryStream(history, false);
        using var reader = new BinaryReader(buffer);
        while (buffer.Position < buffer.Length)
        {
            var entries = TileReuse.ReadEntries(buffer);
            if (entries.Count != 1 || !entries.TryGetValue(tile, out entry))
                throw new InvalidDataException("Incorrect variant coordinates");
            int length = reader.ReadInt32();
            if (length <= 0 || length > buffer.Length - buffer.Position)
                throw new InvalidDataException("Invalid variant length");
            if (TileReuse.Matches(entry.Fingerprint, live))
            {
                polygons = new(history, (int)buffer.Position, length);
                return true;
            }
            buffer.Position += length;
        }
        entry = default;
        polygons = default;
        return false;
    }

    internal static bool TryRestore(TileLayerReader layer, (int X, int Z) tile, TileFingerprint live,
        out TileEntry entry, out NavTile? mesh, out TileReuse.WaveEntry? wave, ZoneFileHeader? waveHeader = null)
    {
        wave = null;
        mesh = null;
        entry = default;
        if (!layer.TryRead(tile.X, tile.Z, out _, out var raw) || !Find(raw, tile, live, out entry, out var payload))
            return false;
        using var record = new MemoryStream(raw, payload.Offset, payload.Count, false);
        using var reader = new BinaryReader(record);
        int length = reader.ReadInt32();
        if (length <= 0 || length > payload.Count - sizeof(int))
            throw new InvalidDataException("Invalid polygon record length");
        using var zone = ZoneFile.Open(new MemoryStream(raw, payload.Offset + sizeof(int), length, false));
        if (zone.Header != layer.Header || !zone.TryRead(tile.X, tile.Z, out mesh) || !Valid(tile, entry, mesh))
            throw new InvalidDataException("Invalid archived ground tile");
        record.Position += length;
        if (waveHeader != null && record.Position < record.Length &&
            TileReuse.ReadWaves(record, waveHeader) is { } jobs && jobs.TryGetValue(tile, out var saved))
            wave = saved;
        var neighbours = new ulong[8];
        Array.Fill(neighbours, TileReuse.NoTransfers);
        entry = entry with { Neighbours = neighbours };
        return true;
    }

    internal static TileTransfers? RestoreHousingJumps(TileLayerReader layer, (int X, int Z) tile,
        TileFingerprint live, NavTile mesh, ReadOnlySpan<ulong> neighbours, ZoneFileHeader header)
    {
        if (!layer.TryRead(tile.X, tile.Z, out _, out var raw) || !Find(raw, tile, live, out var entry, out var payload) ||
            !Valid(tile, entry, mesh) || !entry.Neighbours.AsSpan().SequenceEqual(neighbours))
            return null;
        using var record = new MemoryStream(raw, payload.Offset, payload.Count, false);
        using var reader = new BinaryReader(record);
        int length = reader.ReadInt32();
        if (length <= 0 || length >= payload.Count - sizeof(int)) return null;
        using var jumps = TileLayerFile.Open(new MemoryStream(raw, payload.Offset + sizeof(int) + length,
            payload.Count - sizeof(int) - length, false));
        return jumps.Kind == TileLayerKind.Jumps && jumps.Header == header &&
            jumps.TryRead(tile.X, tile.Z, out var hash, out var data) && hash == entry.Mesh
            ? TransferBlob.Decode(data, mesh.Id, mesh.PolyCount) : null;
    }

    private static bool Valid((int X, int Z) tile, TileEntry entry, NavTile? mesh) =>
        mesh == null ? entry.Mesh == TileReuse.Absent :
        mesh.Id == TileBuilder.TileId(tile.X, tile.Z) && GroundTiles.MeshHash(mesh) == entry.Mesh;

    internal static void Preserve(string ground, ZoneFileHeader header,
        IReadOnlyDictionary<(int X, int Z), TileEntry> next, CancellationToken token,
        ZoneFileHeader? waveHeader = null, Func<Dictionary<(int X, int Z), TileReuse.WaveEntry>?>? readWaves = null,
        bool keepLatestOnly = false, TileLayerReader? housingJumps = null)
    {
        if (!File.Exists(ground) || !File.Exists(ground + "tiles")) return;
        using var current = ZoneFile.Open(File.OpenRead(ground));
        if (current.Header != header) return;
        using var index = File.OpenRead(ground + "tiles");
        var old = TileReuse.ReadEntries(index);
        using var previous = Open(ground, header);
        Dictionary<(int X, int Z), TileReuse.WaveEntry>? waves = null;
        var changed = new Dictionary<(int X, int Z), byte[]>();
        foreach (var (tile, entry) in old)
        {
            token.ThrowIfCancellationRequested();
            if (next.TryGetValue(tile, out var incoming) && TileReuse.Matches(entry.Fingerprint, incoming.Fingerprint) &&
                (housingJumps == null || entry.Neighbours.AsSpan().SequenceEqual(incoming.Neighbours)))
                continue;
            byte[] history = [];
            if (!keepLatestOnly && previous != null && previous.TryRead(tile.X, tile.Z, out _, out history) &&
                Find(history, tile, entry.Fingerprint, out _, out _)) continue;
            if (!current.TryRead(tile.X, tile.Z, out var mesh) || !Valid(tile, entry, mesh)) continue;
            using var record = new MemoryStream();
            TileReuse.WriteEntries(record, new Dictionary<(int, int), TileEntry> { [tile] = entry });
            using var writer = new BinaryWriter(record);
            var offset = record.Position;
            writer.Write(0);
            using var polygons = new MemoryStream();
            ZoneFile.Write(polygons, header, [(tile.X, tile.Z, mesh)]);
            writer.Write(checked((int)polygons.Length));
            polygons.WriteTo(record);
            if (housingJumps != null && mesh != null && entry.Neighbours[0] != TileReuse.NoTransfers &&
                housingJumps.TryRead(tile.X, tile.Z, out var hash, out var data) && hash == entry.Mesh)
            {
                using var jumps = new MemoryStream();
                TileLayerFile.Write(jumps, TileLayerKind.Jumps, housingJumps.Header, [(tile.X, tile.Z, hash, data)]);
                jumps.WriteTo(record);
            }
            if (readWaves != null)
            {
                waves = readWaves();
                readWaves = null;
            }
            if (waveHeader != null && waves != null && waves.TryGetValue(tile, out var job) && job.MatchesInputs(entry))
                TileReuse.WriteWaves(record, waveHeader, new Dictionary<(int, int), TileReuse.WaveEntry> { [tile] = job });
            record.Position = offset;
            writer.Write(checked((int)(record.Length - offset - sizeof(int))));
            record.Position = record.Length;
            record.Write(history);
            changed.Add(tile, record.ToArray());
        }
        if (changed.Count == 0) return;
        var rows = new List<(int X, int Z, ulong Mesh, byte[] Raw)>();
        foreach (var (tile, raw) in changed) rows.Add((tile.X, tile.Z, 0, raw));
        if (previous != null)
            foreach (var tile in previous.Tiles)
            {
                token.ThrowIfCancellationRequested();
                if (!changed.ContainsKey(tile) && previous.TryRead(tile.X, tile.Z, out _, out var raw))
                    rows.Add((tile.X, tile.Z, 0, raw));
            }
        var path = ground + "variants";
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
            TileLayerFile.Write(stream, TileLayerKind.GroundVariants, header, rows);
        token.ThrowIfCancellationRequested();
        previous?.Dispose();
        GroundTiles.Publish(temp, path);
    }
}
