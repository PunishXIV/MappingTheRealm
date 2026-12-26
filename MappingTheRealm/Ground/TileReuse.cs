using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Numerics;
using System.Security.Cryptography;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Scene;

namespace MappingTheRealm.Navigation.Terrain;

public readonly record struct FingerprintItem(ulong Key, InstanceKind Kind, string Path, InstanceSource Source,
    ulong Material, ulong MaterialMask, TriangleFlags InstanceSet, TriangleFlags InstanceClear,
    ulong TriangleSetHash, ulong MeshHash, Matrix4x4 Transform, bool Animated);

public readonly record struct TileFingerprint(FingerprintItem[] Items);

public readonly record struct TileEntry(TileFingerprint Fingerprint, ulong Mesh, ulong[] Neighbours);

public enum Reuse { All, MeshOnly, Rebuild }

public static class TileReuse
{
    public const ulong Absent = 0xD1B54A32D192ED03UL;
    public const ulong NoTransfers = 0xA0761D6478BD642FUL;
    private const uint Magic = 0x4552544D;
    private const int Version = 1;
    private static readonly string[] TransformNames = ["M11", "M12", "M13", "M21", "M22", "M23", "M31", "M32", "M33", "M41", "M42", "M43"];
    private sealed class MeshDigest(MeshData mesh)
    {
        private ulong? value;
        public ulong Value { get { lock (this) return value ??= HashMesh(mesh); } }
    }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MeshData, MeshDigest> MeshDigests = new();

    private static ulong Mix(ulong value)
    {
        value ^= value >> 30;
        value *= 0xBF58476D1CE4E5B9UL;
        value ^= value >> 27;
        value *= 0x94D049BB133111EBUL;
        return value ^ (value >> 31);
    }

    private static ulong Add(ulong hash, ulong value) => Mix(unchecked(hash + 0x9E3779B97F4A7C15UL + value));
    private static ulong Float(float value) => BitConverter.SingleToUInt32Bits(value);

    private static ulong Vector(ulong hash, Vector3 value)
    {
        hash = Add(hash, Float(value.X));
        hash = Add(hash, Float(value.Y));
        return Add(hash, Float(value.Z));
    }

    private static ulong HashMesh(MeshData mesh)
    {
        ulong hash = Add(0, (uint)mesh.Vertices.Length);
        for (var i = 0; i < mesh.Vertices.Length; i++) hash = Vector(hash, mesh.Vertices[i]);
        hash = Add(hash, (uint)mesh.Triangles.Length);
        for (var i = 0; i < mesh.Triangles.Length; i++)
        {
            var triangle = mesh.Triangles[i];
            hash = Add(hash, (uint)triangle.A);
            hash = Add(hash, (uint)triangle.B);
            hash = Add(hash, (uint)triangle.C);
            hash = Add(hash, triangle.Material);
        }
        return hash;
    }

    public static FingerprintItem Item(SceneInstance instance, MeshData? mesh, TriangleFlags instanceSet,
        TriangleFlags instanceClear, TriangleFlags[]? triangleSet)
    {
        ulong overrides = 0;
        if (triangleSet is not null)
        {
            overrides = Add(0, (uint)triangleSet.Length);
            for (var i = 0; i < triangleSet.Length; i++) overrides = Add(overrides, (uint)triangleSet[i]);
        }
        var meshHash = instance.Kind is InstanceKind.Terrain or InstanceKind.FileMesh && mesh is not null
            ? MeshDigests.GetValue(mesh, static m => new MeshDigest(m)).Value : 0;
        var live = instance.Transform;
        var layout = instance.LayoutTransform;
        var settled = live;
        if (layout is { } placement && WithinPose(live, placement, 0.5f, 0.05f)) settled = placement;
        return new(instance.Key, instance.Kind, instance.Path, instance.Source, instance.Material, instance.MaterialMask,
            instanceSet, instanceClear, overrides, meshHash, settled,
            layout is { } filePose && !WithinPose(live, filePose, 1e-3f, 1e-4f));
    }

    internal static bool WithinPose(Matrix4x4 live, Matrix4x4 placement, float translationTolerance, float linearTolerance)
    {
        for (var i = 0; i < 12; i++)
            if (!(MathF.Abs(TransformValue(live, i) - TransformValue(placement, i)) <=
                (i < 9 ? linearTolerance : translationTolerance)))
                return false;
        return true;
    }

    private static int CompareItems(FingerprintItem a, FingerprintItem b)
    {
        var result = a.Key.CompareTo(b.Key);
        if (result == 0) result = a.Kind.CompareTo(b.Kind);
        if (result == 0) result = string.CompareOrdinal(a.Path, b.Path);
        if (result == 0) result = a.Source.CompareTo(b.Source);
        if (result == 0) result = a.Material.CompareTo(b.Material);
        if (result == 0) result = a.MaterialMask.CompareTo(b.MaterialMask);
        if (result == 0) result = a.InstanceSet.CompareTo(b.InstanceSet);
        if (result == 0) result = a.InstanceClear.CompareTo(b.InstanceClear);
        if (result == 0) result = a.TriangleSetHash.CompareTo(b.TriangleSetHash);
        if (result == 0) result = a.MeshHash.CompareTo(b.MeshHash);
        if (result == 0) result = CompareTransform(a.Transform, b.Transform);
        return result;
    }

    private static int CompareTransform(Matrix4x4 a, Matrix4x4 b)
    {
        for (var i = 0; i < 12; i++)
        {
            var result = TransformValue(a, i).CompareTo(TransformValue(b, i));
            if (result != 0) return result;
        }
        return 0;
    }

    private static float TransformValue(Matrix4x4 m, int i) => i switch
    {
        0 => m.M11, 1 => m.M12, 2 => m.M13,
        3 => m.M21, 4 => m.M22, 5 => m.M23,
        6 => m.M31, 7 => m.M32, 8 => m.M33,
        9 => m.M41, 10 => m.M42, _ => m.M43
    };

    public static TileFingerprint Fingerprint(List<FingerprintItem> items)
    {
        items.Sort(CompareItems);
        return new(items.ToArray());
    }

    private const ulong ConditionalBit = 0x400;

    public static bool Matches(TileFingerprint a, TileFingerprint b)
    {
        if (a.Items is null || b.Items is null || a.Items.Length != b.Items.Length) return false;
        for (var i = 0; i < a.Items.Length; i++)
        {
            var x = a.Items[i];
            var y = b.Items[i];
            if (x.Key != y.Key || x.Kind != y.Kind || x.Path != y.Path || x.Source != y.Source ||
                ((x.Material ^ y.Material) & ~ConditionalBit) != 0 || ((x.MaterialMask ^ y.MaterialMask) & ~ConditionalBit) != 0 ||
                x.InstanceSet != y.InstanceSet || x.InstanceClear != y.InstanceClear || x.TriangleSetHash != y.TriangleSetHash ||
                x.MeshHash != y.MeshHash)
                return false;
            if (x.Animated || y.Animated)
                continue;
            if (WithinPose(x.Transform, y.Transform, 1e-3f, 1e-4f)) continue;
            if (!WithinPose(x.Transform, y.Transform, 1e-3f, 5e-4f) ||
                !(IsCosmicProgressGroup(x.Key) || HousingPart(x, a.Items)))
                return false;
        }
        return true;
    }

    internal static bool IsCosmicProgressGroup(ulong id) => id >> 48 == 0xFFEB;

    private static bool HousingPart(FingerprintItem item, FingerprintItem[] items)
    {
        static bool Exterior(string path) => !string.IsNullOrEmpty(path) &&
            (path.StartsWith("bgcommon/hou/craft/bil/", StringComparison.Ordinal) ||
             path.Contains("/hou/dyna/", StringComparison.Ordinal));
        if (item.Source != InstanceSource.BgPart) return false;
        if (!string.IsNullOrEmpty(item.Path)) return Exterior(item.Path);
        var group = item.Key >> 32;
        if (group == 0) return false;
        foreach (var other in items)
            if (other.Key >> 32 == group && other.Source == InstanceSource.BgPart && Exterior(other.Path))
                return true;
        return false;
    }

    public static void MovedAnimated(TileFingerprint cached, TileFingerprint live, List<(ulong Key, Matrix4x4 Cached)> moved)
    {
        if (cached.Items is null || live.Items is null || cached.Items.Length != live.Items.Length) return;
        for (var i = 0; i < cached.Items.Length; i++)
        {
            var x = cached.Items[i];
            var y = live.Items[i];
            if ((x.Animated || y.Animated) && !WithinPose(y.Transform, x.Transform, 1e-3f, 1e-4f))
                moved.Add((y.Key, x.Transform));
        }
    }

    public static string Difference(FingerprintItem a, FingerprintItem b)
    {
        var changes = new List<string>();
        if (a.Key != b.Key) changes.Add($"key {a.Key:X} vs {b.Key:X}");
        if (a.Kind != b.Kind) changes.Add($"kind {a.Kind} vs {b.Kind}");
        if (a.Path != b.Path) changes.Add($"path {a.Path} vs {b.Path}");
        if (a.Source != b.Source) changes.Add($"source {a.Source} vs {b.Source}");
        if (a.Material != b.Material) changes.Add($"material {a.Material:X} vs {b.Material:X}");
        if (a.MaterialMask != b.MaterialMask) changes.Add($"material mask {a.MaterialMask:X} vs {b.MaterialMask:X}");
        if (a.InstanceSet != b.InstanceSet) changes.Add($"instance set {a.InstanceSet} vs {b.InstanceSet}");
        if (a.InstanceClear != b.InstanceClear) changes.Add($"instance clear {a.InstanceClear} vs {b.InstanceClear}");
        if (a.TriangleSetHash != b.TriangleSetHash) changes.Add($"triangle overrides {a.TriangleSetHash:X} vs {b.TriangleSetHash:X}");
        if (a.MeshHash != b.MeshHash) changes.Add($"mesh {a.MeshHash:X} vs {b.MeshHash:X}");
        if (a.Animated || b.Animated) changes.Add($"animated {a.Animated} vs {b.Animated}");
        for (var n = 0; n < 12; n++)
        {
            var delta = MathF.Abs(TransformValue(a.Transform, n) - TransformValue(b.Transform, n));
            if (!(delta <= (n < 9 ? 1e-4f : 1e-3f)))
                changes.Add($"transform {TransformNames[n]} delta {delta:G9}");
        }
        return changes.Count == 0 ? "same" : string.Join(", ", changes);
    }

    public static ulong SoupHash(CollisionSoup soup)
    {
        ArgumentNullException.ThrowIfNull(soup);
        ulong sum = 0;
        for (var i = 0; i < soup.Count; i++)
        {
            var hash = Vector(0, soup.A[i]);
            hash = Vector(hash, soup.B[i]);
            hash = Vector(hash, soup.C[i]);
            hash = Add(hash, soup.Material[i]);
            hash = Add(hash, (byte)(soup.Flags[i] & ~TriangleFlags.Walkable));
            sum = unchecked(sum + hash);
        }
        return Mix(sum ^ Mix((uint)soup.Count));
    }

    public static ulong MeshHash(NavTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        return MeshHash(tile, tile.ReadHeights());
    }

    internal static ulong MeshHash(NavTile tile, ReadOnlySpan<ushort> heights)
    {
        ulong hash = Add(0, (uint)tile.Id);
        hash = Floats(hash, tile.X);
        hash = Floats(hash, tile.Z);
        hash = Floats(hash, tile.Y);
        hash = Ints(hash, tile.PolyStart);
        hash = Ints(hash, tile.PolyVerts);
        hash = Add(hash, (uint)tile.EdgeKinds.Length);
        for (var i = 0; i < tile.EdgeKinds.Length; i++) hash = Add(hash, (byte)tile.EdgeKinds[i]);
        hash = Ints(hash, tile.EdgeData);
        hash = Floats(hash, tile.PolyMinY);
        hash = Floats(hash, tile.PolyMaxY);
        hash = Add(hash, (uint)tile.DetailRasters.Length);
        for (var i = 0; i < tile.DetailRasters.Length; i++)
        {
            var raster = tile.DetailRasters[i];
            hash = Add(hash, (uint)raster.Offset);
            hash = Add(hash, Float(raster.OriginX));
            hash = Add(hash, Float(raster.OriginZ));
            hash = Add(hash, Float(raster.Spacing));
            hash = Add(hash, (uint)raster.Nx);
            hash = Add(hash, (uint)raster.Nz);
            hash = Add(hash, Float(raster.Min));
            hash = Add(hash, Float(raster.Step));
        }
        hash = Add(hash, (uint)heights.Length);
        for (var i = 0; i < heights.Length; i++) hash = Add(hash, heights[i]);
        if (tile.Walks is { } walks)
        {
            hash = Add(hash, (uint)walks.Edges.Length);
            foreach (var e in walks.Edges)
            {
                if (e.From > e.To) continue;
                hash = Add(hash, (uint)e.From);
                hash = Add(hash, (uint)e.To);
                hash = Vector(hash, e.A);
                hash = Vector(hash, e.B);
            }
        }
        hash = Vector(hash, tile.BoundsMin);
        return Vector(hash, tile.BoundsMax);
    }

    private static ulong Floats(ulong hash, float[] values)
    {
        hash = Add(hash, (uint)values.Length);
        for (var i = 0; i < values.Length; i++) hash = Add(hash, Float(values[i]));
        return hash;
    }

    private static ulong Ints(ulong hash, int[] values)
    {
        hash = Add(hash, (uint)values.Length);
        for (var i = 0; i < values.Length; i++) hash = Add(hash, (uint)values[i]);
        return hash;
    }

    public static Reuse Decide(TileEntry? cached, TileFingerprint fingerprint, ReadOnlySpan<ulong> neighbourMeshes)
    {
        if (neighbourMeshes.Length != 8) throw new ArgumentException("Expected eight neighbour hashes", nameof(neighbourMeshes));
        if (cached is not { } entry || !Matches(entry.Fingerprint, fingerprint)) return Reuse.Rebuild;
        if (entry.Neighbours is not { Length: 8 }) throw new InvalidDataException("Cached entry has invalid neighbours");
        for (var i = 0; i < 8; i++)
            if (entry.Neighbours[i] != neighbourMeshes[i]) return Reuse.MeshOnly;
        return Reuse.All;
    }

    private const uint PackedMagic = 0x4252544D;
    private const int MaxSidecar = 256 << 20;

    public static void WritePacked(Stream output, Action<Stream> write)
    {
        using var buffer = new MemoryStream();
        write(buffer);
        WritePacked(output, buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    private static void WritePacked(Stream output, ReadOnlySpan<byte> raw)
    {
        if (raw.Length <= MaxSidecar)
        {
            var bytes = GC.AllocateUninitializedArray<byte>(raw.Length);
            if (BrotliEncoder.TryCompress(raw, bytes, out int size, quality: 5, window: 22) && size + 44 < raw.Length)
            {
                using var writer = new BinaryWriter(output, System.Text.Encoding.UTF8, leaveOpen: true);
                writer.Write(PackedMagic);
                writer.Write(raw.Length);
                writer.Write(size);
                writer.Write(SHA256.HashData(raw));
                writer.Write(bytes, 0, size);
                return;
            }
        }
        output.Write(raw);
    }

    private static byte[] Unpack(BinaryReader reader)
    {
        var input = reader.BaseStream;
        int length = reader.ReadInt32(), size = reader.ReadInt32();
        if (length is < 8 or > MaxSidecar || size <= 0 || size >= length ||
            (input.CanSeek && input.Length - input.Position != 32L + size))
            throw new InvalidDataException("Invalid compressed cache length");
        var digest = reader.ReadBytes(32);
        var bytes = reader.ReadBytes(size);
        var raw = GC.AllocateUninitializedArray<byte>(length);
        using var decoder = new BrotliDecoder();
        if (bytes.Length != size || decoder.Decompress(bytes, raw, out var consumed, out var written) != System.Buffers.OperationStatus.Done ||
            consumed != size || written != length || !SHA256.HashData(raw).AsSpan().SequenceEqual(digest))
            throw new InvalidDataException("Damaged compressed cache");
        return raw;
    }

    private static BinaryReader OpenPayload(Stream input, uint magic)
    {
        var reader = new BinaryReader(input, System.Text.Encoding.UTF8, leaveOpen: true);
        uint marker = reader.ReadUInt32();
        if (marker == PackedMagic)
        {
            var raw = Unpack(reader);
            reader.Dispose();
            reader = new BinaryReader(new MemoryStream(raw, writable: false));
            marker = reader.ReadUInt32();
        }
        if (marker != magic) throw new InvalidDataException("Invalid cache magic");
        return reader;
    }

    internal static bool RepackSidecar(string path, System.Threading.CancellationToken cancel)
    {
        if (!File.Exists(path)) return false;
        byte[] raw;
        using (var file = File.OpenRead(path))
        {
            if (file.Length is < 45 or > MaxSidecar) return false;
            using var reader = new BinaryReader(file);
            var magic = reader.ReadUInt32();
            if (magic is not (Magic or WavesMagic) || reader.ReadInt32() != (magic == Magic ? Version : WavesVersion)) return false;
            file.Position = 0;
            raw = GC.AllocateUninitializedArray<byte>((int)file.Length);
            file.ReadExactly(raw);
        }
        cancel.ThrowIfCancellationRequested();
        var temp = path + $".{Guid.NewGuid():N}.repack.tmp";
        try
        {
            using (var output = File.Create(temp))
            {
                WritePacked(output, raw);
                if (output.Length >= raw.Length) return false;
                output.Position = 0;
                using var check = new BinaryReader(output);
                if (check.ReadUInt32() != PackedMagic || !Unpack(check).AsSpan().SequenceEqual(raw))
                    throw new InvalidDataException("Repacked cache differs");
            }
            cancel.ThrowIfCancellationRequested();
            File.Replace(temp, path, null);
            return true;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static void WriteEntries(Stream s, IReadOnlyDictionary<(int X, int Z), TileEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(entries);
        using var writer = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write(entries.Count);
        foreach (var (position, entry) in entries)
        {
            if (entry.Neighbours is not { Length: 8 }) throw new ArgumentException("Each entry needs eight neighbour hashes", nameof(entries));
            writer.Write(position.X);
            writer.Write(position.Z);
            var items = entry.Fingerprint.Items ?? throw new ArgumentException("Entry needs a fingerprint", nameof(entries));
            writer.Write(items.Length);
            for (var i = 0; i < items.Length; i++)
            {
                var item = items[i];
                writer.Write(item.Key);
                writer.Write((byte)item.Kind);
                writer.Write(item.Path);
                writer.Write((byte)item.Source);
                writer.Write(item.Material);
                writer.Write(item.MaterialMask);
                writer.Write((byte)item.InstanceSet);
                writer.Write((byte)item.InstanceClear);
                writer.Write(item.TriangleSetHash);
                writer.Write(item.MeshHash);
                for (var n = 0; n < 12; n++) writer.Write(TransformValue(item.Transform, n));
                writer.Write(item.Animated);
            }
            writer.Write(entry.Mesh);
            for (var i = 0; i < 8; i++) writer.Write(entry.Neighbours[i]);
        }
    }

    public static Dictionary<(int X, int Z), TileEntry> ReadEntries(Stream s)
    {
        ArgumentNullException.ThrowIfNull(s);
        using var reader = OpenPayload(s, Magic);
        if (reader.ReadInt32() != Version) throw new InvalidDataException("Unsupported tile entry version");
        var count = reader.ReadInt32();
        if (count < 0) throw new InvalidDataException("Invalid tile entry count");
        var entries = new Dictionary<(int X, int Z), TileEntry>(count);
        for (var i = 0; i < count; i++)
        {
            var position = (reader.ReadInt32(), reader.ReadInt32());
            var itemCount = reader.ReadInt32();
            if (itemCount < 0 || itemCount > 1_000_000) throw new InvalidDataException("Invalid fingerprint item count");
            var items = new FingerprintItem[itemCount];
            for (var n = 0; n < itemCount; n++)
            {
                var key = reader.ReadUInt64();
                var kind = (InstanceKind)reader.ReadByte();
                var path = reader.ReadString();
                var source = (InstanceSource)reader.ReadByte();
                var material = reader.ReadUInt64();
                var mask = reader.ReadUInt64();
                var set = (TriangleFlags)reader.ReadByte();
                var clear = (TriangleFlags)reader.ReadByte();
                var overrideHash = reader.ReadUInt64();
                var meshHash = reader.ReadUInt64();
                var m = new Matrix4x4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), 0,
                    reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), 0,
                    reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), 0,
                    reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), 1);
                items[n] = new(key, kind, path, source, material, mask, set, clear, overrideHash, meshHash, m, reader.ReadBoolean());
            }
            var mesh = reader.ReadUInt64();
            var neighbours = new ulong[8];
            for (var n = 0; n < 8; n++) neighbours[n] = reader.ReadUInt64();
            if (!entries.TryAdd(position, new(new(items), mesh, neighbours))) throw new InvalidDataException("Duplicate tile entry");
        }
        return entries;
    }

    public readonly record struct WaveEntry(ulong Mesh, bool[] Processed, TileTransfers Transfers,
        int[]? Batches = null, byte[]? Digest = null)
    {
        public static WaveEntry Capture(TileEntry inputs, bool[] processed, TileTransfers transfers, int[]? batches)
        {
            var entry = new WaveEntry(inputs.Mesh, processed, transfers, batches);
            return batches == null ? entry : entry with { Digest = entry.ComputeDigest(inputs) };
        }

        private byte[] ComputeDigest(TileEntry inputs)
        {
            using var buffer = new MemoryStream();
            WriteEntries(buffer, new Dictionary<(int, int), TileEntry> { [default] = inputs });
            using var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true);
            foreach (var batch in Batches!) writer.Write(batch);
            writer.Write(MappingTheRealm.IO.TransferBlob.Encode(Transfers));
            return SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        }

        public bool MatchesInputs(TileEntry inputs) =>
            Mesh == inputs.Mesh && Batches != null && Digest != null && Digest.AsSpan().SequenceEqual(ComputeDigest(inputs));

        public TileTransfers? ForMask(bool[] mask)
        {
            if (Batches == null || mask.Length != Batches.Length) return null;
            var first = Array.IndexOf(mask, true);
            if (first < 0 || Batches[first] == 0) return null;
            for (var p = 0; p < mask.Length; p++)
                if (mask[p] != (Batches[p] == Batches[first])) return null;

            var items = new List<(int, Vector3, Vector3, int, int, Vector2, TransferKind, float, float)>();
            var t = Transfers;
            for (var p = 0; p < mask.Length; p++)
                if (mask[p])
                    for (int j = t.PolyStart[p]; j < t.PolyStart[p + 1]; j++)
                        items.Add((p, t.Takeoff[j], t.Landing[j], t.LandingTile[j], t.LandingPoly[j],
                            t.Direction[j], t.Kind[j], t.Cost[j], t.Rest[j]));
            return TileTransfers.Group(mask.Length, items);
        }
    }

    private const uint WavesMagic = 0x4A52544D;
    private const int WavesVersion = 1;

    public static void WriteWaves(Stream s, MappingTheRealm.IO.ZoneFileHeader header, IReadOnlyDictionary<(int X, int Z), WaveEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(entries);
        using var writer = new BinaryWriter(s, System.Text.Encoding.UTF8, leaveOpen: true);
        writer.Write(WavesMagic);
        writer.Write(WavesVersion);
        writer.Write(header.Territory);
        writer.Write(header.SceneHash);
        writer.Write(header.BuilderHash);
        writer.Write(header.TileSize);
        writer.Write(entries.Count);
        foreach (var (position, entry) in entries)
        {
            var transfers = entry.Transfers;
            if (transfers.PolyStart.Length != entry.Processed.Length + 1)
                throw new ArgumentException("Processed flags and transfers disagree on the polygon count", nameof(entries));
            writer.Write(position.X);
            writer.Write(position.Z);
            writer.Write(entry.Mesh);
            writer.Write(entry.Processed.Length);
            byte bits = 0;
            for (var p = 0; p < entry.Processed.Length; p++)
            {
                if (entry.Processed[p]) bits |= (byte)(1 << (p & 7));
                if ((p & 7) == 7 || p == entry.Processed.Length - 1) { writer.Write(bits); bits = 0; }
            }
            writer.Write(entry.Digest != null);
            if (entry.Digest != null)
            {
                if (entry.Digest.Length != 32 || entry.Batches?.Length != entry.Processed.Length)
                    throw new ArgumentException("Invalid wave batch metadata", nameof(entries));
                writer.Write(entry.Digest);
                foreach (var batch in entry.Batches) writer.Write7BitEncodedInt(batch);
            }
            writer.Write(transfers.Count);
            for (var p = 0; p < entry.Processed.Length; p++)
                for (var i = transfers.PolyStart[p]; i < transfers.PolyStart[p + 1]; i++)
                {
                    writer.Write(p);
                    Write(writer, transfers.Takeoff[i]);
                    Write(writer, transfers.Landing[i]);
                    writer.Write(transfers.LandingTile[i]);
                    writer.Write(transfers.LandingPoly[i]);
                    writer.Write(transfers.Direction[i].X);
                    writer.Write(transfers.Direction[i].Y);
                    writer.Write((byte)transfers.Kind[i]);
                    writer.Write(transfers.Cost[i]);
                    writer.Write(transfers.Rest[i]);
                }
        }
    }

    public static Dictionary<(int X, int Z), WaveEntry>? ReadWaves(Stream s, MappingTheRealm.IO.ZoneFileHeader header)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(header);
        using var reader = OpenPayload(s, WavesMagic);
        if (reader.ReadInt32() != WavesVersion) return null;
        if (new MappingTheRealm.IO.ZoneFileHeader(reader.ReadUInt32(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadInt32()) != header)
            return null;
        var count = reader.ReadInt32();
        if (count < 0) throw new InvalidDataException("Invalid wave entry count");
        var entries = new Dictionary<(int X, int Z), WaveEntry>(count);
        var items = new List<(int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly, Vector2 Direction,
            TransferKind Kind, float Cost, float FromRest)>();
        for (var e = 0; e < count; e++)
        {
            var position = (reader.ReadInt32(), reader.ReadInt32());
            var mesh = reader.ReadUInt64();
            var polyCount = reader.ReadInt32();
            if (polyCount < 0 || polyCount > 10_000_000) throw new InvalidDataException("Invalid wave polygon count");
            var processed = new bool[polyCount];
            for (var p = 0; p < polyCount; p += 8)
            {
                var bits = reader.ReadByte();
                for (var b = 0; b < 8 && p + b < polyCount; b++) processed[p + b] = (bits & (1 << b)) != 0;
            }
            int[]? batches = null;
            byte[]? digest = null;
            if (reader.ReadBoolean())
            {
                digest = reader.ReadBytes(32);
                if (digest.Length != 32) throw new EndOfStreamException();
                batches = new int[polyCount];
                for (int p = 0; p < polyCount; p++)
                {
                    int batch = reader.Read7BitEncodedInt();
                    if ((uint)batch > (uint)polyCount || (batch != 0) != processed[p])
                        throw new InvalidDataException("Invalid wave batch");
                    batches[p] = batch;
                }
            }
            var transferCount = reader.ReadInt32();
            if (transferCount < 0 || transferCount > 10_000_000) throw new InvalidDataException("Invalid wave transfer count");
            items.Clear();
            for (var i = 0; i < transferCount; i++)
            {
                var poly = reader.ReadInt32();
                if ((uint)poly >= (uint)polyCount) throw new InvalidDataException("Wave transfer polygon out of range");
                items.Add((poly, Read(reader), Read(reader), reader.ReadInt32(), reader.ReadInt32(),
                    new Vector2(reader.ReadSingle(), reader.ReadSingle()), (TransferKind)reader.ReadByte(), reader.ReadSingle(),
                    reader.ReadSingle()));
            }
            if (!entries.TryAdd(position, new(mesh, processed, TileTransfers.Group(polyCount, items), batches, digest)))
                throw new InvalidDataException("Duplicate wave entry");
        }
        return entries;
    }

    private static void Write(BinaryWriter writer, Vector3 v)
    {
        writer.Write(v.X);
        writer.Write(v.Y);
        writer.Write(v.Z);
    }

    private static Vector3 Read(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
}
