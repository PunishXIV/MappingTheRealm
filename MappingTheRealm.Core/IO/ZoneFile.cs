using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.IO.Compression;
using ZstdSharp;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Build;

namespace MappingTheRealm.IO;

public sealed record ZoneFileHeader(uint Territory, ulong SceneHash, ulong BuilderHash, int TileSize);

public static class ZoneFile
{
    public const uint Magic = 0x5A52544D;
    public const int Format = 3;

    internal static bool DecodeZstd(Decompressor decoder, ReadOnlySpan<byte> packed, Span<byte> raw)
    {
        try
        {
            return Decompressor.GetDecompressedSize(packed) == (ulong)raw.Length &&
                decoder.Unwrap(packed, raw) == raw.Length;
        }
        catch (ZstdException) { return false; }
    }
    internal const int HeaderLength = 36;
    internal const int IndexLength = 24;
    internal const int MaxRawLength = 64 * 1024 * 1024;

    public static void Write(Stream stream, ZoneFileHeader header, IReadOnlyList<(int X, int Z, NavTile? Tile)> tiles)
        => Write(stream, header, tiles, null);

    public static void Write(Stream stream, ZoneFileHeader header, IReadOnlyList<(int X, int Z, NavTile? Tile)> tiles,
        ZoneFileReader? previous)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(tiles);
        if (header.TileSize <= 0) throw new ArgumentException("TileSize must be positive", nameof(header));

        WriteCore(stream, header, tiles.Select(t => (t.X, t.Z)).ToArray(), i => tiles[i].Tile,
            previous is { Format: Format } && previous.Header == header ? previous : null, null, default);
    }

    public static void Repack(ZoneFileReader source, Stream destination, CancellationToken cancel)
    {
        if (source.Format is not (1 or 2) || source.HasJumpLayer || !destination.CanSeek || !destination.CanRead ||
            destination.Position != 0 || destination.Length != 0)
            throw new ArgumentException("Repacking requires a format 1 or 2 base mesh and an empty read/write stream");

        NavTile? Read(int i)
        {
            var (x, z) = source.Tiles[i];
            if (!source.TryRead(x, z, out var tile)) throw new InvalidDataException("Missing source tile");
            return tile;
        }

        var digests = new byte[source.Tiles.Count][];
        WriteCore(destination, source.Header, source.Tiles, Read, null, digests, cancel);
        destination.Flush();
        using var check = new ZoneFileReader(destination, null, null, leaveOpen: true);
        if (check.Header != source.Header || !check.Tiles.SequenceEqual(source.Tiles))
            throw new InvalidDataException("Repacked index mismatch");
        using var raw = new MemoryStream();
        for (int i = 0; i < check.Tiles.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var (x, z) = check.Tiles[i];
            if (!check.TryRead(x, z, out var tile) || (tile == null) != (digests[i] == null))
                throw new InvalidDataException("Repacked tile missing");
            if (tile == null) continue;
            raw.SetLength(0);
            Serialize(raw, tile, false);
            if (!SHA256.HashData(raw.GetBuffer().AsSpan(0, (int)raw.Length)).AsSpan().SequenceEqual(digests[i]))
                throw new InvalidDataException($"Repacked tile ({x}, {z}) differs");
        }
    }

    private static void WriteCore(Stream stream, ZoneFileHeader header, IReadOnlyList<(int X, int Z)> tiles,
        Func<int, NavTile?> read, ZoneFileReader? source, byte[][]? digests, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var seen = new HashSet<(int, int)>();
        using var buffer = stream.CanSeek ? null : new MemoryStream();
        var output = buffer ?? stream;
        var start = output.Position;
        var lengths = new (int Packed, int Raw)[tiles.Count];
        if (tiles.Count > 0) output.Position += HeaderLength + (long)tiles.Count * IndexLength;
        using var encoder = new Compressor(9);
        encoder.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        using var decoder = source == null ? null : new Decompressor();
        using var rawStream = new MemoryStream();
        for (var i = 0; i < tiles.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            var (x, z) = tiles[i];
            var tile = read(i);
            if (!seen.Add((x, z))) throw new ArgumentException("Duplicate tile coordinates", nameof(tiles));
            if (tile is null) continue;

            rawStream.SetLength(0);
            Serialize(rawStream, tile, false);
            if (rawStream.Length > MaxRawLength) throw new ArgumentException("Tile exceeds 64 MiB", nameof(tiles));
            var length = (int)rawStream.Length;
            var prior = source?.OriginalBlob(x, z, length);
            var compressed = ArrayPool<byte>.Shared.Rent(Compressor.GetCompressBound(length));
            try
            {
                int Compress() => encoder.Wrap(rawStream.GetBuffer().AsSpan(0, length), compressed);
                if (digests != null)
                    digests[i] = SHA256.HashData(rawStream.GetBuffer().AsSpan(0, length));
                bool predict = ZoneTileCodec.Contiguous(tile.DetailRasters, tile.HeightCount);
                if (prior != null && DecodeZstd(decoder!, prior, compressed.AsSpan(0, length)))
                {
                    bool encoded = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(compressed.AsSpan(4)) < 0;
                    if (encoded && predict) Serialize(rawStream, tile, true);
                    if (compressed.AsSpan(0, length).SequenceEqual(rawStream.GetBuffer().AsSpan(0, length)))
                    {
                        lengths[i] = (prior.Length, length);
                        output.Write(prior);
                        continue;
                    }
                    if (encoded && predict) Serialize(rawStream, tile, false);
                }
                var best = compressed.AsSpan(0, Compress()).ToArray();
                if (predict)
                {
                    Serialize(rawStream, tile, true);
                    int size = Compress();
                    if (size < best.Length)
                    {
                        lengths[i] = (size, length);
                        output.Write(compressed, 0, size);
                        continue;
                    }
                }
                lengths[i] = (best.Length, length);
                output.Write(best);
            }
            finally { ArrayPool<byte>.Shared.Return(compressed); }
        }

        output.Position = start;
        using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Format);
        writer.Write(header.Territory);
        writer.Write(header.SceneHash);
        writer.Write(header.BuilderHash);
        writer.Write(header.TileSize);
        writer.Write(tiles.Count);
        long offset = HeaderLength + (long)tiles.Count * IndexLength;
        for (var i = 0; i < tiles.Count; i++)
        {
            writer.Write(tiles[i].X);
            writer.Write(tiles[i].Z);
            writer.Write(offset);
            writer.Write(lengths[i].Packed);
            writer.Write(lengths[i].Raw);
            offset += lengths[i].Packed;
        }
        output.Position = start + offset;
        buffer?.WriteTo(stream);
    }

    private static ReadOnlySpan<byte> Serialize(NavTile tile)
    {
        var stream = new MemoryStream();
        Serialize(stream, tile.WithTransfers(TileTransfers.Empty(tile.PolyCount)), ZoneTileCodec.Contiguous(tile.DetailRasters, tile.HeightCount));
        return stream.GetBuffer().AsSpan(0, (int)stream.Length);
    }

    internal static byte[] EncodePatch(NavTile tile, NavTile reference)
    {
        using var encoder = new Compressor(9);
        encoder.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_checksumFlag, 1);
        encoder.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_windowLog, 24);
        encoder.LoadDictionary(Serialize(reference));
        return encoder.Wrap(Serialize(tile)).ToArray();
    }

    internal static NavTile DecodePatch(ReadOnlySpan<byte> patch, NavTile reference)
    {
        var length = Decompressor.GetDecompressedSize(patch);
        if (length is 0 or > MaxRawLength) throw new InvalidDataException("Bad tile patch length");
        using var decoder = new Decompressor();
        decoder.LoadDictionary(Serialize(reference));
        var raw = new byte[length];
        if (!DecodeZstd(decoder, patch, raw)) throw new InvalidDataException("Bad tile patch");
        using var payload = new MemoryStream(raw, 0, raw.Length, writable: false, publiclyVisible: true);
        return ZoneFileReader.ReadTile(payload, Format, null);
    }

    private static void Serialize(MemoryStream stream, NavTile tile, bool predict)
    {
        stream.Position = 0;
        using var raw = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);

        Span<byte> Reserve(int size)
        {
            int offset = (int)stream.Position;
            int end = checked(offset + size);
            if (stream.Length < end) stream.SetLength(end);
            stream.Position = end;
            return stream.GetBuffer().AsSpan(offset, size);
        }

        void Words<T>(T[] values) where T : unmanaged
        {
            if (predict)
                ZoneTileCodec.EncodeWords<T>(values, Reserve(values.Length * 4));
            else if (BitConverter.IsLittleEndian)
                raw.Write(MemoryMarshal.AsBytes(values.AsSpan()));
            else
                foreach (var value in MemoryMarshal.Cast<T, int>(values.AsSpan())) raw.Write(value);
        }

        raw.Write(tile.Id);
        raw.Write(predict ? ~tile.VertexCount : tile.VertexCount);
        Words(tile.X);
        Words(tile.Z);
        Words(tile.Y);
        raw.Write(tile.PolyCount);
        Words(tile.PolyStart);
        Words(tile.PolyVerts);
        foreach (var value in tile.EdgeKinds) raw.Write((byte)value);
        Words(tile.EdgeData);
        TransferBlob.Write(raw, tile.Transfers);
        raw.Write(tile.DetailRasters.Length);
        foreach (var raster in tile.DetailRasters)
        {
            raw.Write(raster.Offset);
            raw.Write(raster.OriginX);
            raw.Write(raster.OriginZ);
            raw.Write(raster.Spacing);
            raw.Write(raster.Nx);
            raw.Write(raster.Nz);
            raw.Write(raster.Min);
            raw.Write(raster.Step);
        }
        var heights = tile.ReadHeights();
        raw.Write(heights.Length);
        if (predict)
            ZoneTileCodec.EncodeHeights(tile.DetailRasters, heights, Reserve(heights.Length * 2));
        else if (BitConverter.IsLittleEndian)
            raw.Write(MemoryMarshal.AsBytes(heights.AsSpan()));
        else
            foreach (var height in heights) raw.Write(height);
        raw.Write(tile.Walks?.Edges.Length / 2 ?? 0);
        if (tile.Walks is { } walks)
            foreach (var e in walks.Edges)
            {
                if (e.From > e.To) continue;
                raw.Write(e.From);
                raw.Write(e.To);
                raw.Write(e.A.X); raw.Write(e.A.Y); raw.Write(e.A.Z);
                raw.Write(e.B.X); raw.Write(e.B.Y); raw.Write(e.B.Z);
            }
    }

    public static ZoneFileReader Open(Stream stream) => new(stream, null, null);

    public static ZoneFileReader Open(Stream stream, TileLayerReader? jumps, Func<NavTile, ulong> meshHash)
    {
        ArgumentNullException.ThrowIfNull(meshHash);
        try { return new(stream, jumps, meshHash); }
        catch { jumps?.Dispose(); throw; }
    }
}

public sealed class ZoneFileReader : IDisposable
{
    private readonly Stream stream;
    private readonly Dictionary<(int X, int Z), (long Offset, int CompressedLength, int RawLength)> index = [];
    private readonly object gate = new();
    private readonly int format;
    private Decompressor? zstd;
    private readonly bool leaveOpen;
    internal bool HasJumpLayer => jumps != null;

    internal byte[]? OriginalBlob(int x, int z, int length)
    {
        lock (gate)
        {
            if (!index.TryGetValue((x, z), out var entry) || entry.RawLength != length) return null;
            stream.Position = entry.Offset;
            var bytes = new byte[entry.CompressedLength];
            stream.ReadExactly(bytes);
            return bytes;
        }
    }
    private readonly TileLayerReader? jumps;
    private readonly Func<NavTile, ulong>? meshHash;
    private bool disposed;

    public int Format => format;
    public ZoneFileHeader Header { get; }
    public IReadOnlyList<(int X, int Z)> Tiles { get; }

    internal ZoneFileReader(Stream stream, TileLayerReader? jumps, Func<NavTile, ulong>? meshHash, bool leaveOpen = false)
    {
        this.leaveOpen = leaveOpen;
        ArgumentNullException.ThrowIfNull(stream);
        this.stream = stream;
        this.jumps = jumps;
        this.meshHash = meshHash;
        try
        {
            if (!stream.CanSeek || stream.Length < ZoneFile.HeaderLength)
                throw new InvalidDataException("Zone file is too short or not seekable");
            stream.Position = 0;
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt32() != ZoneFile.Magic || (format = reader.ReadInt32()) is not (1 or 2 or 5 or 6 or ZoneFile.Format))
                throw new InvalidDataException("Bad zone magic or format");
            var territory = reader.ReadUInt32();
            var sceneHash = reader.ReadUInt64();
            var builderHash = reader.ReadUInt64();
            var tileSize = reader.ReadInt32();
            var count = reader.ReadInt32();
            if (tileSize <= 0 || count < 0 || count > (stream.Length - ZoneFile.HeaderLength) / ZoneFile.IndexLength)
                throw new InvalidDataException("Bad zone header");
            Header = new(territory, sceneHash, builderHash, tileSize);
            var tiles = new (int X, int Z)[count];
            var blobStart = ZoneFile.HeaderLength + (long)count * ZoneFile.IndexLength;
            for (var i = 0; i < count; i++)
            {
                var x = reader.ReadInt32();
                var z = reader.ReadInt32();
                var offset = reader.ReadInt64();
                var compressedLength = reader.ReadInt32();
                var rawLength = reader.ReadInt32();
                if (offset < blobStart || offset > stream.Length || compressedLength < 0 ||
                    compressedLength > stream.Length - offset || rawLength < 0 || rawLength > ZoneFile.MaxRawLength ||
                    (compressedLength == 0) != (rawLength == 0) ||
                    compressedLength > (format == ZoneFile.Format ? Compressor.GetCompressBound(rawLength) : BrotliEncoder.GetMaxCompressedLength(rawLength)))
                    throw new InvalidDataException("Bad zone index entry");
                if (!index.TryAdd((x, z), (offset, compressedLength, rawLength)))
                    throw new InvalidDataException("Duplicate zone tile coordinates");
                tiles[i] = (x, z);
            }
            Tiles = Array.AsReadOnly(tiles);
        }
        catch (Exception ex)
        {
            if (!leaveOpen) stream.Dispose();
            if (ex is EndOfStreamException)
                throw new InvalidDataException("Truncated zone index", ex);
            throw;
        }
    }

    public bool TryRead(int x, int z, out NavTile? tile)
    {
        VerifiedTile? unused = null;
        return TryRead(x, z, out tile, false, ref unused);
    }

    internal sealed class HeightBuffer
    {
        private ushort[] samples = [];
        internal int Count;
        internal ushort[] Reserve(int count)
        {
            Count = count;
            if (samples.Length < count)
                samples = GC.AllocateUninitializedArray<ushort>((int)BitOperations.RoundUpToPowerOf2((uint)count));
            return samples;
        }
        internal ReadOnlySpan<ushort> ForHash(NavTile tile) =>
            Count == 0 ? tile.DetailHeights : samples.AsSpan(0, Count);
    }

    internal bool TryReadPacked(int x, int z, out NavTile? tile, HeightBuffer buffer)
    {
        VerifiedTile? unused = null;
        buffer.Count = 0;
        return TryRead(x, z, out tile, false, ref unused, buffer);
    }

    internal int? TileRawLength(int x, int z) =>
        index.TryGetValue((x, z), out var entry) ? entry.RawLength : null;

    internal sealed record VerifiedTile(int Format, int RawLength, byte[] Digest, NavTile Tile);

    internal bool TryReadWindowTile(int x, int z, ref VerifiedTile? previous)
    {
        if (jumps != null) throw new InvalidOperationException("Window tiles require a base mesh reader");
        return TryRead(x, z, out _, true, ref previous);
    }

    private bool TryRead(int x, int z, out NavTile? tile, bool verify, ref VerifiedTile? previous, HeightBuffer? buffer = null)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            tile = null;
            if (!index.TryGetValue((x, z), out var entry)) return false;
            if (entry.CompressedLength == 0)
            {
                previous = null;
                return true;
            }
            try
            {
                stream.Position = entry.Offset;
                tile = DecodeTile(entry.CompressedLength, entry.RawLength, verify, ref previous, buffer);
                if (jumps != null && tile.Transfers.Count == 0 && jumps.TryRead(x, z, out var mesh, out var layer) && mesh == meshHash!(tile))
                    tile = tile.WithTransfers(TransferBlob.Decode(layer, tile.Id, tile.PolyCount));
                return true;
            }
            catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated zone tile", ex); }
        }
    }

    private NavTile DecodeTile(int compressedLength, int rawLength, bool verify, ref VerifiedTile? previous, HeightBuffer? buffer = null)
    {
        int length = compressedLength + rawLength;
        bool pooled = length <= 1024 * 1024;
        var scratch = pooled ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);
        try
        {
            var compressed = scratch.AsSpan(0, compressedLength);
            var raw = scratch.AsSpan(compressedLength, rawLength);
            stream.ReadExactly(compressed);
            byte[]? digest = null;
            if (verify)
            {
                digest = SHA256.HashData(compressed);
                if (previous != null && previous.Format == format && previous.RawLength == rawLength &&
                    digest.AsSpan().SequenceEqual(previous.Digest))
                    return previous.Tile;
            }

            if (format == ZoneFile.Format)
            {
                if (!ZoneFile.DecodeZstd(zstd ??= new Decompressor(), compressed, raw))
                    throw new InvalidDataException("Bad Zstd zone tile");
            }
            else
            {
                using var decoder = new BrotliDecoder();
                var status = decoder.Decompress(compressed, raw, out var consumed, out var written);
                if (status != OperationStatus.Done || consumed != compressedLength || written != rawLength)
                    throw new InvalidDataException("Bad Brotli zone tile");
            }

            using var payload = new MemoryStream(scratch, compressedLength, rawLength, writable: false, publiclyVisible: true);
            var tile = ReadTile(payload, format, buffer);
            if (digest != null) previous = new(format, rawLength, digest, tile);
            return tile;
        }
        finally
        {
            if (pooled) ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    internal static NavTile ReadTile(MemoryStream stream, int format, HeightBuffer? scratch)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        bool predicted = false;
        ReadOnlySpan<byte> Take(int length)
        {
            Need(length);
            if (!stream.TryGetBuffer(out var buffer)) throw new InvalidOperationException();
            var bytes = buffer.AsSpan((int)stream.Position, length);
            stream.Position += length;
            return bytes;
        }

        T[] Values<T>(int count) where T : unmanaged
        {
            var values = GC.AllocateUninitializedArray<T>(count);
            var bytes = MemoryMarshal.AsBytes(values.AsSpan());
            if (predicted && System.Runtime.CompilerServices.Unsafe.SizeOf<T>() == 4)
            {
                ZoneTileCodec.DecodeWords(Take(bytes.Length), MemoryMarshal.Cast<T, int>(values.AsSpan()));
                return values;
            }
            stream.ReadExactly(bytes);
            if (!BitConverter.IsLittleEndian)
            {
                int width = System.Runtime.CompilerServices.Unsafe.SizeOf<T>();
                for (int i = 0; i < bytes.Length; i += width)
                    bytes.Slice(i, width).Reverse();
            }
            return values;
        }

        void Need(long bytes)
        {
            if (bytes < 0 || bytes > stream.Length - stream.Position)
                throw new InvalidDataException("Tile arrays exceed raw length");
        }

        Need(8);
        var id = reader.ReadInt32();
        var vertexCount = reader.ReadInt32();
        predicted = format is 2 or 3 && vertexCount < 0;
        if (predicted) vertexCount = ~vertexCount;
        if (vertexCount < 0) throw new InvalidDataException("Negative vertex count");
        Need((long)vertexCount * 12 + 4);
        var x = Values<float>(vertexCount);
        var z = Values<float>(vertexCount);
        var y = Values<float>(vertexCount);
        var polyCount = reader.ReadInt32();
        if (polyCount < 0) throw new InvalidDataException("Negative polygon count");
        Need(((long)polyCount + 1) * 4);
        var starts = Values<int>(polyCount + 1);
        var edgeCount = starts[^1];
        if (starts[0] != 0 || edgeCount < 0) throw new InvalidDataException("Bad polygon starts");
        for (var i = 1; i < starts.Length; i++)
            if (starts[i] < starts[i - 1]) throw new InvalidDataException("Bad polygon starts");
        Need((long)edgeCount * 9);
        var verts = Values<int>(edgeCount);
        var kinds = Values<EdgeKind>(edgeCount);
        foreach (var kind in kinds)
            if (!Enum.IsDefined(kind)) throw new InvalidDataException("Unknown edge kind");
        var data = Values<int>(edgeCount);
        var transfers = TransferBlob.Read(reader, stream, id, polyCount);
        Need(4);
        var rasterCount = reader.ReadInt32();
        if (rasterCount != 0 && rasterCount != polyCount) throw new InvalidDataException("Bad detail raster count");
        Need((long)rasterCount * (format == 5 ? 24 : 32) + 4);
        var rasters = new DetailRaster[rasterCount];
        for (var i = 0; i < rasterCount; i++)
        {
            var raster = new DetailRaster(reader.ReadInt32(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadInt32(), reader.ReadInt32());
            rasters[i] = format == 5 ? raster : raster with { Min = reader.ReadSingle(), Step = reader.ReadSingle() };
        }
        var heightCount = reader.ReadInt32();
        if (heightCount < 0) throw new InvalidDataException("Negative detail height count");
        Need((long)heightCount * (format == 5 ? 4 : 2));
        ushort[] heights;
        if (format == 5)
        {
            heights = new ushort[heightCount];
            var oldHeights = Values<float>(heightCount);
            for (var p = 0; p < rasters.Length; p++)
            {
                var raster = rasters[p];
                if (raster.Offset == -1) continue;
                var end = (long)raster.Offset + (long)raster.Nx * raster.Nz;
                if (raster.Offset < 0 || end > heightCount || end < raster.Offset)
                    throw new InvalidDataException("Bad detail raster range");
                float min = float.MaxValue, max = float.MinValue;
                for (var i = raster.Offset; i < end; i++)
                {
                    var h = oldHeights[i];
                    if (float.IsNaN(h)) continue;
                    min = MathF.Min(min, h);
                    max = MathF.Max(max, h);
                }
                if (min == float.MaxValue) min = max = 0;
                var step = TileAssembler.DetailHeightStep(min, max);
                rasters[p] = raster with { Min = min, Step = step };
                for (var i = raster.Offset; i < end; i++)
                    heights[i] = TileAssembler.EncodeDetailHeight(oldHeights[i], min, step);
            }
        }
        else if (predicted)
            heights = ZoneTileCodec.DecodeHeights(rasters, Take(heightCount * 2), scratch?.Reserve(heightCount));
        else
            heights = Values<ushort>(heightCount);
        NarrowWalks? walks = null;
        if (format is 1 or 2 or 3)
        {
            Need(4);
            var count = reader.ReadInt32();
            Need(32L * count);
            if (count > 0)
            {
                var pairs = new List<NarrowWalks.Edge>(count);
                for (var i = 0; i < count; i++)
                {
                    var from = reader.ReadInt32();
                    var to = reader.ReadInt32();
                    var a = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    var b = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    if (from < 0 || from >= to || to >= starts.Length - 1 || !float.IsFinite(Vector3.DistanceSquared(a, b)))
                        throw new InvalidDataException("Invalid narrow walk");
                    if (pairs.Count > 0 && (pairs[^1].From > from || pairs[^1].From == from && pairs[^1].To > to))
                        throw new InvalidDataException("Narrow walks are out of order");
                    pairs.Add(new(from, to, a, b));
                }
                walks = new NarrowWalks(starts.Length - 1, pairs, ordered: true);
            }
        }
        if (stream.Position != stream.Length) throw new InvalidDataException("Extra tile data");
        try
        {
            return new NavTile(id, x, z, y, starts, verts, kinds, data, rasters, heights, heightCount, predicted && scratch != null) { Transfers = transfers, Walks = walks };
        }
        catch (ArgumentException ex) { throw new InvalidDataException("Invalid zone tile", ex); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            zstd?.Dispose();
            if (!leaveOpen) stream.Dispose();
            jumps?.Dispose();
        }
    }
}
