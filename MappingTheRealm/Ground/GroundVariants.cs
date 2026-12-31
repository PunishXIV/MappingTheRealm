using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.IO;

namespace MappingTheRealm.Navigation.Terrain;

internal readonly record struct SavedTile(TileEntry Entry, NavTile? Mesh, bool Jumps, TileReuse.WaveEntry? Wave = null);

internal readonly record struct BaseTile(NavTile Mesh, ulong Hash);

internal static class GroundVariants
{
    internal const int Limit = 32;
    internal const int HousingLimit = 2;
    private const uint PatchMagic = 0x5052544D;
    private const int PatchHeader = sizeof(uint) + sizeof(ulong);
    private const uint JumpsMagic = 0x5452544D;
    private const ulong Compact = 2;

    private readonly record struct Record(TileEntry Entry, ArraySegment<byte> Raw, int Payload);

    internal static TileLayerReader? Open(string ground, ZoneFileHeader header)
    {
        var path = ground + "variants";
        FileStream stream;
        try { stream = GroundTiles.OpenShared(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            using var guard = new MeshFileLock(ground, CancellationToken.None);
            if (!File.Exists(path)) return null;
            stream = GroundTiles.OpenShared(path);
        }
        var layer = TileLayerFile.Open(stream);
        if (layer.Kind == TileLayerKind.GroundVariants && layer.Header == header) return layer;
        layer.Dispose();
        return null;
    }

    internal static bool Same(TileEntry a, TileEntry b) => a.Mesh == b.Mesh &&
        a.Neighbours.AsSpan().SequenceEqual(b.Neighbours) && TileReuse.Matches(a.Fingerprint, b.Fingerprint);

    internal static bool Replaced(TileEntry old, TileEntry current) =>
        TileReuse.MatchesGround(old.Fingerprint, current.Fingerprint) &&
        (old.Neighbours[0] == TileReuse.NoTransfers || !TileReuse.Matches(old.Fingerprint, current.Fingerprint));

    internal static SavedTile? Mesh(TileLayerReader? layer, (int X, int Z) tile, TileFingerprint live, BaseTile? reference)
    {
        foreach (var record in Records(layer, tile, out _))
            if (TileReuse.Matches(record.Entry.Fingerprint, live) && Decode(record, tile, layer!.Header, null, reference) is { } saved) return saved;
        return null;
    }

    internal static SavedTile? Find(TileLayerReader? layer, (int X, int Z) tile, TileEntry inputs, ZoneFileHeader transfers, BaseTile? reference)
    {
        foreach (var record in Records(layer, tile, out _))
            if (Same(record.Entry, inputs) && Decode(record, tile, layer!.Header, transfers, reference) is { } saved) return saved;
        return null;
    }

    private static List<Record> Records(TileLayerReader? layer, (int X, int Z) tile, out bool compact)
    {
        var records = new List<Record>();
        compact = true;
        if (layer == null || !layer.TryRead(tile.X, tile.Z, out var mark, out var raw)) return records;
        compact = mark == Compact;
        using var buffer = new MemoryStream(raw, false);
        using var reader = new BinaryReader(buffer);
        while (buffer.Position < buffer.Length)
        {
            var start = (int)buffer.Position;
            var entries = TileReuse.ReadEntries(buffer);
            if (entries.Count != 1 || !entries.TryGetValue(tile, out var entry))
                throw new InvalidDataException("Incorrect variant coordinates");
            int length = reader.ReadInt32();
            if (length <= 0 || length > buffer.Length - buffer.Position)
                throw new InvalidDataException("Invalid variant length");
            var payload = (int)buffer.Position;
            buffer.Position += length;
            records.Add(new(entry, new(raw, start, payload + length - start), payload));
        }
        return records;
    }

    private static ArraySegment<byte> Polygons(Record record)
    {
        var payload = record.Raw[(record.Payload - record.Raw.Offset)..];
        var length = payload.Count < sizeof(int) ? 0 : BinaryPrimitives.ReadInt32LittleEndian(payload);
        if (length < PatchHeader || length > payload.Count - sizeof(int))
            throw new InvalidDataException("Invalid polygon record length");
        return payload.Slice(sizeof(int), length);
    }

    private static bool IsPatch(ArraySegment<byte> polygons) => BinaryPrimitives.ReadUInt32LittleEndian(polygons) == PatchMagic;

    private static bool TryUnpack(Record record, (int X, int Z) tile, ZoneFileHeader header, BaseTile? reference, out NavTile? mesh)
    {
        mesh = null;
        var polygons = Polygons(record);
        if (IsPatch(polygons))
        {
            if (reference is not { } known || BinaryPrimitives.ReadUInt64LittleEndian(polygons[sizeof(uint)..]) != known.Hash) return false;
            mesh = ZoneFile.DecodePatch(polygons[PatchHeader..], known.Mesh);
        }
        else
        {
            using var zone = ZoneFile.Open(new MemoryStream(polygons.Array!, polygons.Offset, polygons.Count, false));
            if (zone.Header != header || !zone.TryRead(tile.X, tile.Z, out mesh))
                throw new InvalidDataException("Invalid archived ground tile");
        }
        return Valid(tile, record.Entry, mesh) ? true : throw new InvalidDataException("Invalid archived ground tile");
    }

    private static byte[] Pack((int X, int Z) tile, NavTile? mesh, ZoneFileHeader header, BaseTile? reference)
    {
        using var stream = new MemoryStream();
        if (mesh == null || reference is not { } known)
            ZoneFile.Write(stream, header, [(tile.X, tile.Z, mesh?.WithTransfers(TileTransfers.Empty(mesh.PolyCount)))]);
        else
        {
            using var writer = new BinaryWriter(stream);
            writer.Write(PatchMagic);
            writer.Write(known.Hash);
            writer.Write(ZoneFile.EncodePatch(mesh, known.Mesh));
        }
        return stream.ToArray();
    }

    private static Record? Rebase(Record record, (int X, int Z) tile, ZoneFileHeader header, ZoneFileHeader transfers,
        BaseTile? reference, BaseTile? target, bool compact)
    {
        if (!compact && Decode(record, tile, header, transfers, reference) is { Jumps: true } saved)
            return Encode(tile, saved, header, transfers, target);
        var old = Polygons(record);
        if (record.Entry.Mesh == TileReuse.Absent || IsPatch(old) == (target != null)) return record;
        if (!TryUnpack(record, tile, header, reference, out var mesh)) return null;
        var polygons = Pack(tile, mesh, header, target);
        var head = record.Payload - record.Raw.Offset;
        var rest = record.Raw[(head + sizeof(int) + old.Count)..];
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(record.Raw[..(head - sizeof(int))]);
        writer.Write(sizeof(int) + polygons.Length + rest.Count);
        writer.Write(polygons.Length);
        writer.Write(polygons);
        writer.Write(rest);
        return new(record.Entry, stream.ToArray(), head);
    }

    private static SavedTile? Decode(Record record, (int X, int Z) tile, ZoneFileHeader header, ZoneFileHeader? transfers, BaseTile? reference)
    {
        if (!TryUnpack(record, tile, header, reference, out var mesh)) return null;
        var (entry, bytes, start) = record;
        using var payload = new MemoryStream(bytes.Array!, start, bytes.Offset + bytes.Count - start, false);
        using var reader = new BinaryReader(payload);
        payload.Position = sizeof(int) + reader.ReadInt32();
        TileReuse.WaveEntry? wave = null;
        while (transfers != null && mesh != null && payload.Position < payload.Length)
        {
            var at = (int)payload.Position;
            var magic = reader.ReadUInt32();
            if (magic == JumpsMagic)
            {
                if (reader.ReadUInt64() != transfers.SceneHash || reader.ReadUInt64() != transfers.BuilderHash) break;
                var list = reader.ReadBytes((int)(payload.Length - payload.Position));
                return new SavedTile(entry, mesh.WithTransfers(TransferBlob.Decode(list, mesh.Id, mesh.PolyCount)), true, wave);
            }
            payload.Position = at;
            if (magic == TileLayerFile.Magic)
            {
                using var jumps = TileLayerFile.Open(new MemoryStream(bytes.Array!, start + at, (int)payload.Length - at, false));
                if (jumps.Kind == TileLayerKind.Jumps && jumps.Header == transfers &&
                    jumps.TryRead(tile.X, tile.Z, out var hash, out var raw) && hash == entry.Mesh)
                    return new SavedTile(entry, mesh.WithTransfers(TransferBlob.Decode(raw, mesh.Id, mesh.PolyCount)), true, wave);
                break;
            }
            if (TileReuse.ReadWaves(payload, transfers) is not { } jobs || !jobs.TryGetValue(tile, out var job) ||
                job.Processed.Length != mesh.PolyCount) break;
            wave = job;
        }
        return new SavedTile(entry, mesh, false, wave);
    }

    private static bool Valid((int X, int Z) tile, TileEntry entry, NavTile? mesh) =>
        mesh == null ? entry.Mesh == TileReuse.Absent :
        mesh.Id == TileBuilder.TileId(tile.X, tile.Z) && GroundTiles.MeshHash(mesh) == entry.Mesh;

    private static Record Encode((int X, int Z) tile, SavedTile saved, ZoneFileHeader header, ZoneFileHeader transfers, BaseTile? reference)
    {
        using var record = new MemoryStream();
        TileReuse.WriteEntries(record, new Dictionary<(int, int), TileEntry> { [tile] = saved.Entry });
        using var writer = new BinaryWriter(record);
        var offset = record.Position;
        writer.Write(0);
        var polygons = Pack(tile, saved.Mesh, header, reference);
        writer.Write(polygons.Length);
        writer.Write(polygons);
        if (saved.Wave is { } wave)
            TileReuse.WriteWaves(record, transfers, new Dictionary<(int, int), TileReuse.WaveEntry>
            {
                [tile] = wave.Digest == null ? TileReuse.WaveEntry.Capture(saved.Entry, wave.Processed, wave.Transfers, wave.Batches) : wave
            });
        if (saved is { Jumps: true, Mesh: { } mesh })
        {
            writer.Write(JumpsMagic);
            writer.Write(transfers.SceneHash);
            writer.Write(transfers.BuilderHash);
            writer.Write(TransferBlob.Encode(mesh.Transfers));
        }
        record.Position = offset;
        writer.Write(checked((int)(record.Length - offset - sizeof(int))));
        return new(saved.Entry, record.ToArray(), (int)offset + sizeof(int));
    }

    internal static SavedTile? Merge(SavedTile mine, SavedTile theirs)
    {
        if (!mine.Jumps) return null;
        if (!theirs.Jumps) return mine;
        if (mine is not { Mesh: { } mesh, Wave: { } a } || theirs.Mesh is not { } other) return null;
        if (theirs.Wave is not { } b) return mine with { Mesh = mesh.WithTransfers(Combine(mesh.Transfers, other.Transfers, a.Processed)) };
        bool more = false, less = false;
        var processed = new bool[mesh.PolyCount];
        for (var p = 0; p < processed.Length; p++)
        {
            more |= a.Processed[p] && !b.Processed[p];
            less |= b.Processed[p] && !a.Processed[p];
            processed[p] = a.Processed[p] || b.Processed[p];
        }
        if (!more) return null;
        return !less ? mine : mine with
        {
            Mesh = mesh.WithTransfers(Combine(mesh.Transfers, other.Transfers, a.Processed)),
            Wave = new(a.Mesh, processed, Combine(a.Transfers, b.Transfers, a.Processed))
        };
    }

    private static TileTransfers Combine(TileTransfers mine, TileTransfers theirs, bool[] own)
    {
        var items = new List<(int, Vector3, Vector3, int, int, Vector2, TransferKind, float, float)>();
        for (var p = 0; p < own.Length; p++)
        {
            var t = own[p] ? mine : theirs;
            for (var i = t.PolyStart[p]; i < t.PolyStart[p + 1]; i++)
                items.Add((p, t.Takeoff[i], t.Landing[i], t.LandingTile[i], t.LandingPoly[i], t.Direction[i], t.Kind[i], t.Cost[i], t.Rest[i]));
        }
        return TileTransfers.Group(own.Length, items);
    }

    internal static int Save(string ground, ZoneFileHeader header, ZoneFileHeader transfers,
        IReadOnlyDictionary<(int X, int Z), SavedTile> tiles, Func<(int X, int Z), BaseTile?> bases, CancellationToken token, int limit = Limit,
        IReadOnlyDictionary<(int X, int Z), TileEntry>? replaced = null)
    {
        TileLayerReader? readable = null;
        try { readable = Open(ground, header); }
        catch (InvalidDataException) { }
        using var previous = readable;
        var rows = new List<(int X, int Z, ulong Mesh, byte[] Raw)>();
        var kept = new List<(int X, int Z, ulong Mesh, byte[] Packed, int RawLength)>();
        var saves = 0;
        var rewrite = false;
        foreach (var tile in tiles.Keys.Union(previous?.Tiles ?? []))
        {
            token.ThrowIfCancellationRequested();
            if (replaced == null && !tiles.ContainsKey(tile) && previous!.ReadPacked(tile.X, tile.Z) is { Mesh: Compact } packed)
            {
                kept.Add(packed);
                continue;
            }
            var reference = bases(tile);
            TileEntry current = default;
            var target = replaced == null || replaced.TryGetValue(tile, out current) && current.Mesh == reference?.Hash ? reference : null;
            List<Record> records;
            try
            {
                var stored = Records(previous, tile, out var compact);
                records = [.. stored.Select(r => Rebase(r, tile, header, transfers, reference, target, compact)).OfType<Record>()];
                rewrite |= !compact || records.Count < stored.Count;
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or ArgumentException)
            {
                records = [];
                rewrite = true;
            }
            if (current.Neighbours != null)
                rewrite |= records.RemoveAll(r => Same(r.Entry, current) || Replaced(r.Entry, current)) > 0;
            var parts = records.ConvertAll(r => r.Raw);
            if (tiles.TryGetValue(tile, out var saved) && Newer(records, tile, saved, header, transfers, reference, out var at) is { } next)
            {
                if (at >= 0) parts.RemoveAt(at);
                parts.Insert(0, Encode(tile, next, header, transfers, target).Raw);
                if (parts.Count > limit) parts.RemoveRange(limit, parts.Count - limit);
                while (parts.Count > 1 && parts.Sum(p => (long)p.Count) > ZoneFile.MaxRawLength) parts.RemoveAt(parts.Count - 1);
                saves++;
            }
            if (parts.Count == 0) continue;
            var raw = new byte[parts.Sum(p => p.Count)];
            var offset = 0;
            foreach (var part in parts)
            {
                part.CopyTo(raw, offset);
                offset += part.Count;
            }
            rows.Add((tile.X, tile.Z, Compact, raw));
        }
        if (saves == 0 && !rewrite) return 0;
        var path = ground + "variants";
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
            TileLayerFile.Write(stream, TileLayerKind.GroundVariants, header, rows, kept);
        previous?.Dispose();
        GroundTiles.Publish(temp, path);
        return saves;
    }

    private static SavedTile? Newer(List<Record> records, (int X, int Z) tile, SavedTile saved,
        ZoneFileHeader header, ZoneFileHeader transfers, BaseTile? reference, out int at)
    {
        at = records.FindIndex(r => Same(r.Entry, saved.Entry));
        if (at < 0)
            at = records.FindIndex(r => r.Entry.Mesh == saved.Entry.Mesh && TileReuse.Matches(r.Entry.Fingerprint, saved.Entry.Fingerprint) &&
                (!saved.Jumps || r.Entry.Neighbours[0] == TileReuse.NoTransfers));
        if (at < 0) return saved;
        try { return Decode(records[at], tile, header, transfers, reference) is { } known ? Merge(saved, known) : saved; }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or ArgumentException)
        {
            return saved;
        }
    }
}
