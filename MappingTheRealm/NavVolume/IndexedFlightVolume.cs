using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ZstdSharp;
using static MappingTheRealm.Navigation.NavVolume.FlightVolumeCodec;

namespace MappingTheRealm.Navigation.NavVolume;

internal static class IndexedFlightVolume
{
    private const int DigestSize = 32;
    private const int MaxBlock = 16 << 20;
    private const int MaxRawBlock = 64 << 20;

    internal static void Write(BinaryWriter output, VoxelMap? map, int? blockCount = null, CancellationToken token = default)
    {
        if (map == null) { output.Write(0); return; }
        using var buffer = new MemoryStream();
        using var index = new BinaryWriter(buffer);
        var root = map.RootTile;
        index.Write(map.Levels.Length);
        int largest = 0;
        foreach (var grid in map.Levels)
        {
            index.Write(grid.NumCellsX);
            largest = Math.Max(largest, grid.NumCellsTotal);
        }
        Point(index, root.BoundsMin);
        Point(index, root.BoundsMax);
        int count = blockCount ?? root.Children.Length;
        index.Write(MemoryMarshal.AsBytes(root.Contents.AsSpan()));
        index.Write(count);
        var size = checked((int)buffer.Length + count * (4 + DigestSize));
        output.Write(size);
        var stream = output.BaseStream;
        long start = stream.Position;
        stream.Position += size + DigestSize;
        using var block = new MemoryStream();
        using var writer = new BinaryWriter(block);
        using var encoder = new Compressor(9);
        var scratch = ArrayPool<ushort>.Shared.Rent(2 * largest);
        try
        {
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var tile = root.Child(i);
                block.SetLength(0);
                WriteTile(writer, tile, scratch, predicted: true);
                if (block.Length > MaxRawBlock) throw new InvalidDataException("Raw flight block too large");
                var bytes = encoder.Wrap(block.GetBuffer().AsSpan(0, (int)block.Length));
                if (bytes.Length > MaxBlock) throw new InvalidDataException("Flight block too large");
                index.Write(bytes.Length);
                index.Write(SHA256.HashData(bytes));
                output.Write(bytes);
            }
        }
        finally { ArrayPool<ushort>.Shared.Return(scratch); }

        long end = stream.Position;
        stream.Position = start;
        var directory = buffer.GetBuffer().AsSpan(0, size);
        output.Write(SHA256.HashData(directory));
        output.Write(directory);
        stream.Position = end;
    }

    internal static void Repack(BinaryReader input, BinaryWriter output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var stream = output.BaseStream;
        long start = stream.Position;
        if (Read(input, null, legacy: true, token: token, visit: (old, count) =>
        {
            Write(output, old, count, token);
            output.Flush();
            stream.Position = start;
            using var check = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (Read(check, null, legacy: false, token: token, visit: (current, actual) =>
            {
                if (actual != count || old.RootTile.BoundsMin != current.RootTile.BoundsMin ||
                    old.RootTile.BoundsMax != current.RootTile.BoundsMax ||
                    !old.RootTile.Contents.AsSpan().SequenceEqual(current.RootTile.Contents))
                    throw new InvalidDataException("Repacked flight index differs");
                for (int i = 0; i < count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    Verify(old.RootTile.Child(i), current.RootTile.Child(i));
                }
            }) == null) throw new InvalidDataException("Repacked flight volume missing");
        }) == null) output.Write(0);

        static void Verify(VoxelMap.Tile a, VoxelMap.Tile b)
        {
            if (a.BoundsMin != b.BoundsMin || a.BoundsMax != b.BoundsMax ||
                !a.Contents.AsSpan().SequenceEqual(b.Contents) || !a.BrickMasks.SequenceEqual(b.BrickMasks) ||
                a.Children.Length != b.Children.Length)
                throw new InvalidDataException("Repacked flight block differs");
            for (int i = 0; i < a.Children.Length; i++) Verify(a.Children[i], b.Children[i]);
        }
    }

    internal static VoxelMap? Read(BinaryReader input, FlightTileCache? cache, CancellationToken token)
        => Read(input, cache, legacy: false, token: token);

    internal static VoxelMap? Read(BinaryReader input, FlightTileCache? cache, bool legacy,
        Action<VoxelMap, int>? visit = null, CancellationToken token = default)
    {
        int size = input.ReadInt32();
        if (size == 0) return null;
        if (size is < 1 or > 2 << 20) throw new InvalidDataException("Invalid flight directory size");
        var stream = input.BaseStream;
        var digest = input.ReadBytes(DigestSize);
        var bytes = input.ReadBytes(size);
        if (bytes.Length != size || !SHA256.HashData(bytes).AsSpan().SequenceEqual(digest))
            throw new InvalidDataException("Invalid flight directory checksum");
        using var dir = new BinaryReader(new MemoryStream(bytes));
        var depth = dir.ReadInt32();
        if (depth is < 3 or > 4) throw new InvalidDataException("Invalid flight grid depth");
        var widths = new int[depth];
        for (int i = 0; i < depth; i++) widths[i] = dir.ReadInt32();
        ValidateWidths(widths);
        Vector3 Point3() => new(dir.ReadSingle(), dir.ReadSingle(), dir.ReadSingle());
        var map = new VoxelMap(Point3(), Point3(), widths);
        var root = map.RootTile;
        dir.BaseStream.ReadExactly(MemoryMarshal.AsBytes(root.Contents.AsSpan()));
        int count = dir.ReadInt32();
        if ((uint)count > root.Contents.Length || size - dir.BaseStream.Position != count * (4 + DigestSize))
            throw new InvalidDataException("Invalid flight block count");
        foreach (var code in root.Contents)
            if (VoxelMap.IsBranch(code) && (code & VoxelMap.VoxelIdMask) >= count)
                throw new InvalidDataException("Invalid flight block reference");

        var offsets = new long[count + 1];
        offsets[0] = stream.Position;
        int table = (int)dir.BaseStream.Position;
        for (int i = 0; i < count; i++)
        {
            int length = dir.ReadInt32();
            if (length is <= 0 or > MaxBlock) throw new InvalidDataException("Invalid flight block size");
            offsets[i + 1] = offsets[i] + length;
            dir.BaseStream.Position += DigestSize;
        }
        if (offsets[count] > stream.Length) throw new EndOfStreamException();
        var scratch = GC.AllocateUninitializedArray<byte>(BufferSize);
        using var decoder = legacy || cache != null ? null : new Decompressor();
        if (visit != null)
        {
            root.Fetch = Decode;
            visit(map, count);
            root.Fetch = null;
        }
        else if (cache == null)
        {
            root.Subdivision.EnsureCapacity(count);
            if (legacy || count < 32)
            {
                for (int i = 0; i < count; i++) root.Subdivision.Add(Decode(i));
            }
            else
            {
                var tiles = new VoxelMap.Tile[count];
                int workers = Math.Min(4, Environment.ProcessorCount);
                try
                {
                    Parallel.For(0, workers, new ParallelOptions { CancellationToken = token }, worker =>
                    {
                        using var workerDecoder = worker == 0 ? null : new Decompressor();
                        var buffer = worker == 0 ? scratch : GC.AllocateUninitializedArray<byte>(BufferSize);
                        for (int i = worker; i < count; i += workers)
                            tiles[i] = ReadBlock(i, workerDecoder ?? decoder, buffer);
                    });
                }
                catch (AggregateException ex)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.Flatten().InnerExceptions[0]).Throw();
                    throw;
                }
                root.Subdivision.AddRange(tiles);
            }
        }
        else
        {
            var loaded = new VoxelMap.Tile?[count];
            root.Fetch = i => loaded[i] ??= cache.Get(Digest(i), map, i, Decode);
        }
        stream.Position = offsets[count];
        return map;

        ReadOnlySpan<byte> Digest(int i) => bytes.AsSpan(table + i * (4 + DigestSize) + 4, DigestSize);

        VoxelMap.Tile Decode(int i) => ReadBlock(i, decoder, scratch);

        VoxelMap.Tile ReadBlock(int i, Decompressor? blockDecoder, byte[] buffer)
        {
            token.ThrowIfCancellationRequested();
            int length = (int)(offsets[i + 1] - offsets[i]);
            var packed = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                lock (offsets)
                {
                    stream.Position = offsets[i];
                    stream.ReadExactly(packed.AsSpan(0, length));
                }
                if (!SHA256.HashData(packed.AsSpan(0, length)).AsSpan().SequenceEqual(Digest(i)))
                    throw new InvalidDataException("Invalid flight block checksum");
                if (legacy)
                {
                    using var brotli = new BrotliStream(new MemoryStream(packed, 0, length, false), CompressionMode.Decompress);
                    return Parse(brotli, buffer);
                }
                var frame = packed.AsSpan(0, length);
                var size = Decompressor.GetDecompressedSize(frame);
                if (size is < 28 or > MaxRawBlock) throw new InvalidDataException("Invalid raw flight block length");
                byte[] raw = ArrayPool<byte>.Shared.Rent((int)size);
                try
                {
                    using var local = blockDecoder == null ? new Decompressor() : null;
                    if ((blockDecoder ?? local!).Unwrap(frame, raw.AsSpan(0, (int)size)) != (int)size)
                        throw new InvalidDataException("Truncated flight block");
                    using var source = new MemoryStream(raw, 0, (int)size, false);
                    return Parse(source, buffer);
                }
                finally { ArrayPool<byte>.Shared.Return(raw); }
            }
            catch (ZstdException ex) { throw new InvalidDataException("Invalid compressed flight block", ex); }
            finally { ArrayPool<byte>.Shared.Return(packed); }
        }

        VoxelMap.Tile Parse(Stream source, byte[] buffer)
        {
            var reader = new Reader(source, buffer, predicted: !legacy);
            var tile = new VoxelMap.Tile(map, reader.Point(), reader.Point(), 1, reading: !legacy);
            reader.ReadTile(tile);
            return tile;
        }
    }
}

internal sealed class FlightTileCache(long budget = 128L << 20)
{
    private sealed record Entry(string Key, VoxelMap.Tile Tile, long Bytes);
    private readonly Dictionary<string, LinkedListNode<Entry>> entries = [];
    private readonly LinkedList<Entry> order = [];
    internal long Bytes { get; private set; }

    internal VoxelMap.Tile Get(ReadOnlySpan<byte> digest, VoxelMap map, int index, Func<int, VoxelMap.Tile> decode)
    {
        string key = Convert.ToHexString(digest);
        lock (entries)
        {
            if (entries.TryGetValue(key, out var hit) && SameGrid(hit.Value.Tile.Owner, map))
            {
                order.Remove(hit);
                order.AddFirst(hit);
                return hit.Value.Tile;
            }
        }
        var tile = decode(index);
        long size = Size(tile) + 4096 + 2L * map.RootTile.Contents.Length;
        lock (entries)
        {
            if (size > budget || entries.ContainsKey(key)) return tile;
            while (Bytes + size > budget && order.Last is { Value: var old })
            {
                entries.Remove(old.Key);
                order.RemoveLast();
                Bytes -= old.Bytes;
            }
            entries.Add(key, order.AddFirst(new Entry(key, tile, size)));
            Bytes += size;
        }
        return tile;
    }

    private static bool SameGrid(VoxelMap a, VoxelMap b)
    {
        if (a.Levels.Length != b.Levels.Length) return false;
        for (int i = 0; i < a.Levels.Length; i++)
            if (a.Levels[i].NumCellsX != b.Levels[i].NumCellsX || a.Levels[i].CellSize != b.Levels[i].CellSize) return false;
        return true;
    }

    private static long Size(VoxelMap.Tile tile)
    {
        long size = 256 + tile.CellBytes + tile.BrickMasks.Length * 8L + tile.Children.Length * 8L;
        foreach (var child in tile.Children) size += Size(child);
        return size;
    }
}
