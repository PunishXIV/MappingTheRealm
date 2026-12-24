using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json;
using MappingTheRealm.Geometry;
using MappingTheRealm.Scene;

namespace MappingTheRealm.IO;

public sealed record CaptureManifest(
    int FormatVersion, uint Territory, uint Cfc, uint[] Festivals, string SceneHash,
    float[] Centre, float Radius, DateTime UtcTime, string PluginVersion);

public sealed record CaptureInstance(int Index, SceneInstance Instance);

public sealed record CaptureData(
    CaptureManifest Manifest, ImmutableArray<CaptureInstance> Instances, CollisionSoup Body, CollisionSoup Water);

public static class CaptureFile
{
    public const int FormatVersion = 1;
    private static readonly byte[] Magic = "MTRC"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed record SceneRow(int Index, string Kind, string Source, ulong Key, string Path,
        float[] Transform, float[] BoundsMin, float[] BoundsMax, ulong Material, ulong Mask);

    public static void Write(string folder, CaptureManifest manifest, IEnumerable<CaptureInstance> instances,
        CollisionSoup body, CollisionSoup water)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(System.IO.Path.Combine(folder, "manifest.json"), JsonSerializer.Serialize(manifest, Json));
        var rows = instances.Select(i =>
        {
            var m = i.Instance.Transform;
            var b = i.Instance.Bounds;
            return new SceneRow(i.Index, i.Instance.Kind.ToString(), i.Instance.Source.ToString(), i.Instance.Key,
                i.Instance.Path,
                [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44],
                [b.Min.X, b.Min.Y, b.Min.Z], [b.Max.X, b.Max.Y, b.Max.Z], i.Instance.Material, i.Instance.MaterialMask);
        });
        File.WriteAllText(System.IO.Path.Combine(folder, "scene.json"), JsonSerializer.Serialize(rows, Json));
        using var stream = File.Create(System.IO.Path.Combine(folder, "collision.bin"));
        using var writer = new BinaryWriter(stream);
        writer.Write(Magic);
        writer.Write(FormatVersion);
        WriteSoup(writer, body);
        WriteSoup(writer, water);
    }

    public static CaptureData Read(string folder)
    {
        var manifest = JsonSerializer.Deserialize<CaptureManifest>(File.ReadAllText(System.IO.Path.Combine(folder, "manifest.json")))
            ?? throw new InvalidDataException("manifest.json is empty");
        if (manifest.FormatVersion != FormatVersion)
            throw new InvalidDataException($"Unsupported capture format {manifest.FormatVersion}");
        var rows = JsonSerializer.Deserialize<SceneRow[]>(File.ReadAllText(System.IO.Path.Combine(folder, "scene.json")))
            ?? throw new InvalidDataException("scene.json is empty");
        var instances = rows.Select(r =>
        {
            var t = r.Transform;
            var matrix = new Matrix4x4(t[0], t[1], t[2], t[3], t[4], t[5], t[6], t[7], t[8], t[9], t[10], t[11], t[12], t[13], t[14], t[15]);
            var bounds = new Aabb(new(r.BoundsMin[0], r.BoundsMin[1], r.BoundsMin[2]), new(r.BoundsMax[0], r.BoundsMax[1], r.BoundsMax[2]));
            return new CaptureInstance(r.Index, new SceneInstance(r.Key, Enum.Parse<InstanceKind>(r.Kind), r.Path, matrix, bounds,
                r.Material, r.Mask, Enum.Parse<InstanceSource>(r.Source)));
        }).ToImmutableArray();

        using var stream = File.OpenRead(System.IO.Path.Combine(folder, "collision.bin"));
        using var reader = new BinaryReader(stream);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Not a collision.bin (bad magic)");
        var version = reader.ReadInt32();
        if (version != FormatVersion) throw new InvalidDataException($"Unsupported collision.bin version {version}");
        var body = ReadSoup(reader);
        var water = ReadSoup(reader);
        return new(manifest, instances, body, water);
    }

    public static CollisionSoup ReadLegacyCollisionJson(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("collision.json is not an array");
        var builder = new CollisionSoup.Builder();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            var oneSided = item.TryGetProperty("OneSided", out var flag) && flag.ValueKind == JsonValueKind.True;
            builder.Add(Vertex(item, "A"), Vertex(item, "B"), Vertex(item, "C"), 0, -1,
                oneSided ? TriangleFlags.OneSided : TriangleFlags.None);
        }
        return builder.Build(new BodyParams());
    }

    private static Vector3 Vertex(JsonElement triangle, string name)
    {
        var v = triangle.GetProperty(name);
        return new(v.GetProperty("X").GetSingle(), v.GetProperty("Y").GetSingle(), v.GetProperty("Z").GetSingle());
    }

    private static void WriteSoup(BinaryWriter writer, CollisionSoup soup)
    {
        writer.Write(soup.Count);
        for (var i = 0; i < soup.Count; i++)
        {
            WriteVertex(writer, soup.A[i]);
            WriteVertex(writer, soup.B[i]);
            WriteVertex(writer, soup.C[i]);
            writer.Write(soup.Material[i]);
            writer.Write(soup.Instance[i]);
            writer.Write((byte)soup.Flags[i]);
        }
    }

    private static void WriteVertex(BinaryWriter writer, Vector3 v)
    {
        writer.Write(v.X);
        writer.Write(v.Y);
        writer.Write(v.Z);
    }

    private static CollisionSoup ReadSoup(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        if (count < 0 || count > 100_000_000) throw new InvalidDataException($"Bad triangle count {count}");
        var builder = new CollisionSoup.Builder();
        Vector3 Read() => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        for (var i = 0; i < count; i++)
        {
            var a = Read();
            var b = Read();
            var c = Read();
            var material = reader.ReadUInt64();
            var instance = reader.ReadInt32();
            builder.Add(a, b, c, material, instance, (TriangleFlags)reader.ReadByte());
        }
        return builder.Build(new BodyParams());
    }
}
