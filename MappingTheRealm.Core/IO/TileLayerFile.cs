using System.Buffers;
using System.IO.Compression;
using MappingTheRealm.Ground;

namespace MappingTheRealm.IO;

public enum TileLayerKind : uint { Jumps = 1, GroundVariants = 2, FlightVariants = 3 }

public static class TileLayerFile
{
    public const uint Magic = 0x4C52544D;
    public const int Version = 1;
    internal const int HeaderLength = 40;
    internal const int IndexLength = 32;

    public static void Write(Stream stream, TileLayerKind kind, ZoneFileHeader header,
        IReadOnlyList<(int X, int Z, ulong Mesh, byte[] Raw)> tiles) =>
        Write(stream, kind, header, tiles, []);

    internal static void Write(Stream stream, TileLayerKind kind, ZoneFileHeader header,
        IReadOnlyList<(int X, int Z, ulong Mesh, byte[] Raw)> tiles,
        IReadOnlyList<(int X, int Z, ulong Mesh, byte[] Packed, int RawLength)> kept)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(tiles);
        var seen = new HashSet<(int, int)>();
        var blobs = new byte[tiles.Count][];
        for (var i = 0; i < tiles.Count; i++)
        {
            var (x, z, _, raw) = tiles[i];
            if (!seen.Add((x, z))) throw new ArgumentException("Duplicate tile coordinates", nameof(tiles));
            if (raw.Length > ZoneFile.MaxRawLength) throw new ArgumentException("Tile layer exceeds 64 MiB", nameof(tiles));
            if (raw.Length == 0) { blobs[i] = []; continue; }
            var compressed = ArrayPool<byte>.Shared.Rent(BrotliEncoder.GetMaxCompressedLength(raw.Length));
            try
            {
                if (!BrotliEncoder.TryCompress(raw, compressed, out var written, quality: 5, window: 22))
                    throw new InvalidOperationException("Brotli compression failed");
                blobs[i] = compressed.AsSpan(0, written).ToArray();
            }
            finally { ArrayPool<byte>.Shared.Return(compressed); }
        }
        foreach (var tile in kept)
            if (!seen.Add((tile.X, tile.Z))) throw new ArgumentException("Duplicate tile coordinates", nameof(kept));
        using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write((uint)kind);
        writer.Write(header.Territory);
        writer.Write(header.SceneHash);
        writer.Write(header.BuilderHash);
        writer.Write(header.TileSize);
        var count = tiles.Count + kept.Count;
        writer.Write(count);
        long offset = HeaderLength + (long)count * IndexLength;
        void Index(int x, int z, ulong mesh, byte[] packed, int rawLength)
        {
            writer.Write(x);
            writer.Write(z);
            writer.Write(mesh);
            writer.Write(offset);
            writer.Write(packed.Length);
            writer.Write(rawLength);
            offset += packed.Length;
        }
        for (var i = 0; i < tiles.Count; i++) Index(tiles[i].X, tiles[i].Z, tiles[i].Mesh, blobs[i], tiles[i].Raw.Length);
        foreach (var (x, z, mesh, packed, rawLength) in kept) Index(x, z, mesh, packed, rawLength);
        foreach (var blob in blobs) writer.Write(blob);
        foreach (var tile in kept) writer.Write(tile.Packed);
    }

    public static TileLayerReader Open(Stream stream) => new(stream);
}

public sealed class TileLayerReader : IDisposable
{
    private readonly Stream stream;
    private readonly Dictionary<(int X, int Z), (ulong Mesh, long Offset, int CompressedLength, int RawLength)> index = [];
    private readonly object gate = new();
    private bool disposed;

    public TileLayerKind Kind { get; }
    public ZoneFileHeader Header { get; }
    public int Count => index.Count;
    public IEnumerable<(int X, int Z)> Tiles => index.Keys;

    internal TileLayerReader(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        this.stream = stream;
        try
        {
            if (!stream.CanSeek || stream.Length < TileLayerFile.HeaderLength)
                throw new InvalidDataException("Layer file is too short or not seekable");
            stream.Position = 0;
            using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            if (reader.ReadUInt32() != TileLayerFile.Magic || reader.ReadInt32() != TileLayerFile.Version)
                throw new InvalidDataException("Bad layer magic or version");
            Kind = (TileLayerKind)reader.ReadUInt32();
            Header = new(reader.ReadUInt32(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadInt32());
            var count = reader.ReadInt32();
            if (count < 0 || count > (stream.Length - TileLayerFile.HeaderLength) / TileLayerFile.IndexLength)
                throw new InvalidDataException("Bad layer header");
            var blobStart = TileLayerFile.HeaderLength + (long)count * TileLayerFile.IndexLength;
            for (var i = 0; i < count; i++)
            {
                var x = reader.ReadInt32();
                var z = reader.ReadInt32();
                var mesh = reader.ReadUInt64();
                var offset = reader.ReadInt64();
                var compressedLength = reader.ReadInt32();
                var rawLength = reader.ReadInt32();
                if (offset < blobStart || offset > stream.Length || compressedLength < 0 ||
                    compressedLength > stream.Length - offset || rawLength < 0 || rawLength > ZoneFile.MaxRawLength ||
                    (compressedLength == 0) != (rawLength == 0) || compressedLength > BrotliEncoder.GetMaxCompressedLength(rawLength))
                    throw new InvalidDataException("Bad layer index entry");
                if (!index.TryAdd((x, z), (mesh, offset, compressedLength, rawLength)))
                    throw new InvalidDataException("Duplicate layer tile coordinates");
            }
        }
        catch (Exception ex)
        {
            stream.Dispose();
            if (ex is EndOfStreamException)
                throw new InvalidDataException("Truncated layer index", ex);
            throw;
        }
    }

    public bool TryRead(int x, int z, out ulong mesh, out byte[] raw)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            raw = [];
            mesh = 0;
            if (!index.TryGetValue((x, z), out var entry)) return false;
            mesh = entry.Mesh;
            if (entry.CompressedLength == 0) return true;
            try
            {
                stream.Position = entry.Offset;
                var compressed = new byte[entry.CompressedLength];
                stream.ReadExactly(compressed);
                raw = new byte[entry.RawLength];
                using var decoder = new BrotliDecoder();
                var status = decoder.Decompress(compressed, raw, out var consumed, out var written);
                if (status != OperationStatus.Done || consumed != compressed.Length || written != raw.Length)
                    throw new InvalidDataException("Bad layer tile compression");
                return true;
            }
            catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated layer tile", ex); }
        }
    }

    internal (int X, int Z, ulong Mesh, byte[] Packed, int RawLength) ReadPacked(int x, int z)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var entry = index[(x, z)];
            var packed = new byte[entry.CompressedLength];
            stream.Position = entry.Offset;
            stream.ReadExactly(packed);
            return (x, z, entry.Mesh, packed, entry.RawLength);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            stream.Dispose();
        }
    }
}

public static class TransferBlob
{
    public static byte[] Encode(TileTransfers transfers)
    {
        ArgumentNullException.ThrowIfNull(transfers);
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
            Write(writer, transfers);
        return stream.ToArray();
    }

    public static TileTransfers Decode(byte[] raw, int tileId, int polyCount)
    {
        ArgumentNullException.ThrowIfNull(raw);
        using var stream = new MemoryStream(raw, writable: false);
        using var reader = new BinaryReader(stream);
        try
        {
            var transfers = Read(reader, stream, tileId, polyCount);
            if (stream.Position != stream.Length) throw new InvalidDataException("Extra transfer data");
            return transfers;
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated transfers", ex); }
    }

    internal static void Write(BinaryWriter raw, TileTransfers transfers)
    {
        raw.Write(transfers.Count);
        foreach (var value in transfers.PolyStart) raw.Write(value);
        for (var t = 0; t < transfers.Count; t++)
        {
            Write(raw, transfers.Takeoff[t]);
            Write(raw, transfers.Landing[t]);
            raw.Write(transfers.LandingTile[t]);
            raw.Write(transfers.LandingPoly[t]);
            raw.Write(transfers.Direction[t].X);
            raw.Write(transfers.Direction[t].Y);
            raw.Write((byte)transfers.Kind[t]);
            raw.Write(transfers.Cost[t]);
            raw.Write(transfers.Rest[t]);
        }
    }

    internal static TileTransfers Read(BinaryReader reader, Stream stream, int id, int polyCount)
    {
        void Need(long bytes)
        {
            if (bytes < 0 || bytes > stream.Length - stream.Position)
                throw new InvalidDataException("Tile arrays exceed raw length");
        }
        Need(4);
        var transferCount = reader.ReadInt32();
        if (transferCount < 0) throw new InvalidDataException("Negative transfer count");
        Need(((long)polyCount + 1) * 4 + (long)transferCount * 49);
        var transferStart = new int[polyCount + 1];
        for (var i = 0; i < transferStart.Length; i++) transferStart[i] = reader.ReadInt32();
        var takeoff = new System.Numerics.Vector3[transferCount];
        var landing = new System.Numerics.Vector3[transferCount];
        var landingTile = new int[transferCount];
        var landingPoly = new int[transferCount];
        var direction = new System.Numerics.Vector2[transferCount];
        var transferKind = new TransferKind[transferCount];
        var cost = new float[transferCount];
        var rest = new float[transferCount];
        for (var t = 0; t < transferCount; t++)
        {
            takeoff[t] = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            landing[t] = new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            landingTile[t] = reader.ReadInt32();
            landingPoly[t] = reader.ReadInt32();
            if (landingPoly[t] < 0 || (landingTile[t] == id && landingPoly[t] >= polyCount)) throw new InvalidDataException("Transfer lands outside the tile");
            direction[t] = new(reader.ReadSingle(), reader.ReadSingle());
            var value = reader.ReadByte();
            if (!Enum.IsDefined((TransferKind)value)) throw new InvalidDataException("Unknown transfer kind");
            transferKind[t] = (TransferKind)value;
            cost[t] = reader.ReadSingle();
            rest[t] = reader.ReadSingle();
        }
        for (var i = 1; i < transferStart.Length; i++)
            if (transferStart[i] < transferStart[i - 1]) throw new InvalidDataException("Bad transfer starts");
        try { return new TileTransfers(transferStart, takeoff, landing, landingTile, landingPoly, direction, transferKind, cost, rest); }
        catch (ArgumentException ex) { throw new InvalidDataException("Invalid transfers", ex); }
    }

    private static void Write(BinaryWriter writer, System.Numerics.Vector3 v)
    {
        writer.Write(v.X);
        writer.Write(v.Y);
        writer.Write(v.Z);
    }
}
