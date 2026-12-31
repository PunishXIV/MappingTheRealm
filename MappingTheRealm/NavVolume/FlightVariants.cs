using MappingTheRealm.IO;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using ZstdSharp;

namespace MappingTheRealm.Navigation.NavVolume;

internal static class FlightVariants
{
    internal const int Limit = 32;
    private const int MaxRawColumn = 64 << 20;

    private readonly record struct Record(Dictionary<ColliderKey, ColliderSnapshot?> Parts, ulong Base, ArraySegment<byte> Packed, ArraySegment<byte> Raw);

    internal static string FileFor(string navmesh) => Path.ChangeExtension(navmesh, ".flightvariants");

    internal static Dictionary<(int X, int Z), List<ColliderKey>> Changes(Dictionary<ColliderKey, ColliderSnapshot> old,
        Dictionary<ColliderKey, ColliderSnapshot> current, Vector3 origin, float width, int count, float border)
    {
        var columns = new Dictionary<(int X, int Z), List<ColliderKey>>();
        void Add(ColliderKey key, ColliderSnapshot part)
        {
            var x0 = Math.Max(0, (int)MathF.Floor((part.Min.X - border - origin.X) / width));
            var x1 = Math.Min(count - 1, (int)MathF.Floor((part.Max.X + border - origin.X) / width));
            var z0 = Math.Max(0, (int)MathF.Floor((part.Min.Z - border - origin.Z) / width));
            var z1 = Math.Min(count - 1, (int)MathF.Floor((part.Max.Z + border - origin.Z) / width));
            for (var x = x0; x <= x1; ++x)
                for (var z = z0; z <= z1; ++z)
                {
                    if (!columns.TryGetValue((x, z), out var keys)) columns[(x, z)] = keys = [];
                    if (keys.Count == 0 || keys[^1] != key) keys.Add(key);
                }
        }
        foreach (var key in old.Keys.Union(current.Keys))
        {
            var had = old.TryGetValue(key, out var before);
            var has = current.TryGetValue(key, out var after);
            if (had && has && ColliderState.SameStatic(before.State, after.State)) continue;
            if (had) Add(key, before);
            if (has) Add(key, after);
        }
        return columns;
    }

    internal static ZoneFileHeader Header(uint territory, int version, Dictionary<ColliderKey, ColliderSnapshot> parts)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        foreach (var (key, part) in parts.OrderBy(pair => pair.Key.Id).ThenBy(pair => pair.Key.BgPart))
            part.Write(writer, key);
        return new(territory, Hash(stream.ToArray()), (ulong)version, 128);
    }

    internal static Dictionary<(int X, int Z), List<VoxelMap.ColumnCell>> Find(string navmesh, ZoneFileHeader header, VoxelMap volume,
        Dictionary<(int X, int Z), List<ColliderKey>> changes, Dictionary<ColliderKey, ColliderSnapshot> current)
    {
        var found = new Dictionary<(int X, int Z), List<VoxelMap.ColumnCell>>();
        var poses = new Dictionary<ColliderKey, ColliderSnapshot>();
        try
        {
            using var layer = Open(navmesh, header);
            if (layer == null) return found;
            foreach (var (column, keys) in changes)
            {
                byte[]? before = null;
                foreach (var record in Records(layer, column))
                {
                    if (!Matches(record, keys, current)) continue;
                    before ??= Encode(volume, volume.ReadColumn(column.X, column.Z));
                    if (record.Base != Hash(before)) continue;
                    found[column] = Decode(record, column, volume, before);
                    foreach (var (key, part) in record.Parts)
                        if (part is { } saved) poses[key] = saved;
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ZstdException)
        {
            Svc.Log.Warning(ex, "Could not read all saved flight columns of {File}", navmesh);
        }
        foreach (var (key, part) in poses) current[key] = part;
        return found;
    }

    internal static void Save(string navmesh, ZoneFileHeader header, VoxelMap volume, Dictionary<(int X, int Z), List<ColliderKey>> changes,
        Dictionary<ColliderKey, ColliderSnapshot> current, IReadOnlyDictionary<(int X, int Z), List<VoxelMap.ColumnCell>> before)
    {
        using var previous = Open(navmesh, header);
        var rows = new List<(int X, int Z, ulong Hash, byte[] Raw)>();
        foreach (var (column, original) in before)
        {
            var records = Records(previous, column);
            records.RemoveAll(record => Matches(record, changes[column], current));
            using var row = new MemoryStream();
            row.Write(Pack(changes[column], current, Encode(volume, original), Encode(volume, volume.ReadColumn(column.X, column.Z))));
            foreach (var record in records.Take(Limit - 1)) row.Write(record.Raw);
            var raw = row.ToArray();
            rows.Add((column.X, column.Z, Hash(raw), raw));
        }
        var kept = (previous?.Tiles ?? []).Where(column => !before.ContainsKey(column))
            .Select(column => previous!.ReadPacked(column.X, column.Z)).ToList();
        var path = FileFor(navmesh);
        var temp = path + ".tmp";
        using (var stream = File.Create(temp))
            TileLayerFile.Write(stream, TileLayerKind.FlightVariants, header, rows, kept);
        previous?.Dispose();
        GroundTiles.Publish(temp, path);
    }

    private static TileLayerReader? Open(string navmesh, ZoneFileHeader header)
    {
        var path = FileFor(navmesh);
        if (!File.Exists(path)) return null;
        try
        {
            var layer = TileLayerFile.Open(GroundTiles.OpenShared(path));
            if (layer.Kind == TileLayerKind.FlightVariants && layer.Header == header) return layer;
            layer.Dispose();
        }
        catch (InvalidDataException) { }
        return null;
    }

    private static bool Matches(Record record, List<ColliderKey> keys, Dictionary<ColliderKey, ColliderSnapshot> current) =>
        record.Parts.Count == keys.Count && keys.TrueForAll(key => record.Parts.TryGetValue(key, out var part) &&
            (current.TryGetValue(key, out var live)
                ? part is { } saved && (ColliderState.SameStatic(saved.State, live.State) || saved.BarelyMoved(live.State))
                : part == null));

    private static List<Record> Records(TileLayerReader? layer, (int X, int Z) column)
    {
        var records = new List<Record>();
        try
        {
            if (layer == null || !layer.TryRead(column.X, column.Z, out var hash, out var raw) || Hash(raw) != hash) return records;
            using var stream = new MemoryStream(raw, false);
            using var reader = new BinaryReader(stream);
            while (stream.Position < raw.Length)
            {
                var start = (int)stream.Position;
                var end = start + reader.ReadInt32();
                var parts = new Dictionary<ColliderKey, ColliderSnapshot?>();
                for (var count = reader.ReadInt32(); count > 0; count--)
                    if (reader.ReadBoolean())
                    {
                        var (key, part) = ColliderSnapshot.Read(reader);
                        parts.Add(key, part);
                    }
                    else parts.Add(new(reader.ReadBoolean(), reader.ReadUInt64()), null);
                var known = reader.ReadUInt64();
                var packed = (int)stream.Position;
                records.Add(new(parts, known, new(raw, packed, end - packed), new(raw, start, end - start)));
                stream.Position = end;
            }
        }
        catch (InvalidDataException) { }
        return records;
    }

    private static byte[] Pack(List<ColliderKey> keys, Dictionary<ColliderKey, ColliderSnapshot> current, byte[] before, byte[] after)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0);
        writer.Write(keys.Count);
        foreach (var key in keys)
        {
            var present = current.TryGetValue(key, out var part);
            writer.Write(present);
            if (present) part.Write(writer, key);
            else
            {
                writer.Write(key.BgPart);
                writer.Write(key.Id);
            }
        }
        writer.Write(Hash(before));
        using var encoder = new Compressor(9);
        encoder.LoadDictionary(before);
        writer.Write(encoder.Wrap(after));
        stream.Position = 0;
        writer.Write((int)stream.Length);
        return stream.ToArray();
    }

    private static byte[] Encode(VoxelMap volume, List<VoxelMap.ColumnCell> column)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var scratch = new ushort[2 * volume.Levels.Max(grid => grid.NumCellsTotal)];
        writer.Write(column.Count);
        foreach (var (slot, code, child) in column)
        {
            writer.Write(slot | (child == null ? code : VoxelMap.VoxelOccupiedBit) << 16);
            if (child != null) FlightVolumeCodec.WriteTile(writer, child, scratch, predicted: true);
        }
        return stream.ToArray();
    }

    private static List<VoxelMap.ColumnCell> Decode(Record record, (int X, int Z) column, VoxelMap volume, byte[] before)
    {
        var size = Decompressor.GetDecompressedSize(record.Packed);
        if (size is < sizeof(int) or > MaxRawColumn) throw new InvalidDataException("Invalid flight column length");
        var raw = new byte[size];
        using var decoder = new Decompressor();
        decoder.LoadDictionary(before);
        if (decoder.Unwrap(record.Packed, raw) != raw.Length) throw new InvalidDataException("Truncated flight column");
        using var stream = new MemoryStream(raw, false);
        var reader = new FlightVolumeCodec.Reader(stream, predicted: true);
        var cells = new List<VoxelMap.ColumnCell>();
        for (var count = reader.ReadInt32(); count > 0; count--)
        {
            var cell = reader.ReadInt32();
            var (slot, code) = ((ushort)cell, (ushort)(cell >> 16));
            var (x, _, z) = volume.Levels[0].IndexToVoxel(slot);
            if ((x, z) != column) throw new InvalidDataException("Incorrect flight column coordinates");
            VoxelMap.Tile? child = null;
            if (VoxelMap.IsBranch(code))
            {
                child = new(volume.RootTile.Owner, reader.Point(), reader.Point(), 1, reading: true);
                reader.ReadTile(child);
            }
            cells.Add(new(slot, code, child));
        }
        return cells;
    }

    private static ulong Hash(byte[] raw) => BinaryPrimitives.ReadUInt64LittleEndian(SHA256.HashData(raw));
}
