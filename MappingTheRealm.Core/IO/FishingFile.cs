using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MappingTheRealm.IO;

public static class FishingFile
{
    private const uint Magic = 0x4652544D;
    private const int Version = 1;
    private const uint StandsMagic = 0x5352544D;
    private const int StandsVersion = 1;

    public readonly record struct Stand(Vector3 Position, float Yaw, string Spot, uint SpotId = 0);
    public sealed record MapCircle(float X, float Z, float Radius);
    public sealed record AreaTile(int X, int Z, int[] Polygons);
    public sealed record Spot(uint Id, string Name, uint[] FishItemIds, MapCircle? Circle)
    {
        public List<AreaTile> Areas { get; } = [];
    }

    public static void Write(Stream stream, uint territory, ReadOnlySpan<byte> groundHash, IReadOnlyList<Spot> spots,
        ReadOnlySpan<byte> state = default)
    {
        ValidateHash(groundHash);
        if (!state.IsEmpty) ValidateHash(state);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(Magic);
        writer.Write(Version);
        writer.Write(territory);
        writer.Write(groundHash);
        writer.Write7BitEncodedInt(spots.Count);
        foreach (var spot in spots)
        {
            writer.Write(spot.Id);
            writer.Write(spot.Name);
            writer.Write7BitEncodedInt(spot.FishItemIds.Length);
            foreach (var fish in spot.FishItemIds) writer.Write(fish);
            writer.Write(spot.Circle is not null);
            if (spot.Circle is { } circle)
            {
                writer.Write(circle.X);
                writer.Write(circle.Z);
                writer.Write(circle.Radius);
            }
            writer.Write7BitEncodedInt(spot.Areas.Count);
            foreach (var area in spot.Areas)
            {
                writer.Write(area.X);
                writer.Write(area.Z);
                writer.Write7BitEncodedInt(area.Polygons.Length);
                foreach (var polygon in area.Polygons)
                    writer.Write7BitEncodedInt(polygon);
            }
        }
        writer.Write(state);
    }

    public static Spot[] Read(Stream stream, uint territory, ReadOnlySpan<byte> groundHash) => Read(stream, territory, groundHash, out _);

    public static Spot[] Read(Stream stream, uint territory, ReadOnlySpan<byte> groundHash, out byte[] state)
    {
        ValidateHash(groundHash);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        try
        {
            if (reader.ReadUInt32() != Magic || reader.ReadInt32() != Version)
                throw new InvalidDataException("Bad fishing file magic or version.");
            if (reader.ReadUInt32() != territory || !reader.ReadBytes(SHA256.HashSizeInBytes).AsSpan().SequenceEqual(groundHash))
                throw new InvalidDataException("Fishing areas are stale. Regenerate the fishing file for this ground cache.");

            var spots = new Spot[ReadCount(reader, 8)];
            for (var i = 0; i < spots.Length; i++)
            {
                var id = reader.ReadUInt32();
                var name = Encoding.UTF8.GetString(reader.ReadBytes(ReadCount(reader, 1)));
                var fish = new uint[ReadCount(reader, sizeof(uint))];
                for (var f = 0; f < fish.Length; f++) fish[f] = reader.ReadUInt32();
                var circle = reader.ReadBoolean() ? new MapCircle(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()) : null;
                if (circle is not null && (!float.IsFinite(circle.X) || !float.IsFinite(circle.Z) ||
                    !float.IsFinite(circle.Radius) || circle.Radius <= 0))
                    throw new InvalidDataException("Invalid fishing map circle.");

                var spot = spots[i] = new(id, name, fish, circle);
                var areaCount = ReadCount(reader, 9);
                for (var a = 0; a < areaCount; a++)
                {
                    var x = reader.ReadInt32();
                    var z = reader.ReadInt32();
                    var polygons = new int[ReadCount(reader, 1)];
                    var previous = -1;
                    for (var p = 0; p < polygons.Length; p++)
                    {
                        var polygon = reader.Read7BitEncodedInt();
                        if (polygon <= previous)
                            throw new InvalidDataException("Fishing polygon indices must be sorted and unique.");
                        polygons[p] = previous = polygon;
                    }
                    spot.Areas.Add(new(x, z, polygons));
                }
            }
            state = stream.Length - stream.Position == SHA256.HashSizeInBytes ? reader.ReadBytes(SHA256.HashSizeInBytes) : [];
            if (stream.Position != stream.Length) throw new InvalidDataException("Extra fishing file data.");
            return spots;
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated fishing file.", ex); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid fishing file integer.", ex); }
    }

    public static void WriteStands(Stream stream, ReadOnlySpan<byte> areaHash, IReadOnlyList<Stand> stands)
    {
        ValidateHash(areaHash);
        var names = stands.Select(s => s.Spot).Distinct(StringComparer.Ordinal).ToArray();
        var indices = names.Select((name, index) => (name, index)).ToDictionary(p => p.name, p => p.index, StringComparer.Ordinal);
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(StandsMagic);
        writer.Write(StandsVersion);
        writer.Write(areaHash);
        writer.Write7BitEncodedInt(names.Length);
        foreach (var name in names) writer.Write(name);
        writer.Write7BitEncodedInt(stands.Count);
        foreach (var stand in stands)
        {
            writer.Write(stand.Position.X);
            writer.Write(stand.Position.Y);
            writer.Write(stand.Position.Z);
            writer.Write(stand.Yaw);
            writer.Write(indices[stand.Spot]);
            writer.Write(stand.SpotId);
        }
    }

    public static Stand[] ReadStands(Stream stream, ReadOnlySpan<byte> areaHash)
    {
        ValidateHash(areaHash);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        try
        {
            if (reader.ReadUInt32() != StandsMagic)
                throw new InvalidDataException("Invalid fishing stand file magic.");
            if (reader.ReadInt32() != StandsVersion ||
                !reader.ReadBytes(SHA256.HashSizeInBytes).AsSpan().SequenceEqual(areaHash))
                throw new InvalidDataException("Fishing stands do not match the fishing area file.");
            var names = new string[ReadCount(reader, 1)];
            for (var i = 0; i < names.Length; i++)
                names[i] = Encoding.UTF8.GetString(reader.ReadBytes(ReadCount(reader, 1)));
            var stands = new Stand[ReadCount(reader, 24)];
            for (var i = 0; i < stands.Length; i++)
            {
                var position = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var yaw = reader.ReadSingle();
                var name = reader.ReadInt32();
                if (!float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) ||
                    !float.IsFinite(yaw) || (uint)name >= names.Length)
                    throw new InvalidDataException("Invalid fishing stand.");
                stands[i] = new(position, yaw, names[name], reader.ReadUInt32());
            }
            if (stream.Position != stream.Length) throw new InvalidDataException("Extra fishing stand data.");
            return stands;
        }
        catch (EndOfStreamException ex) { throw new InvalidDataException("Truncated fishing stand file.", ex); }
        catch (FormatException ex) { throw new InvalidDataException("Invalid fishing stand integer.", ex); }
    }

    private static int ReadCount(BinaryReader reader, int minimumBytes)
    {
        var count = reader.Read7BitEncodedInt();
        var stream = reader.BaseStream;
        if (count < 0 || count > (stream.Length - stream.Position) / minimumBytes)
            throw new InvalidDataException("Invalid fishing file count.");
        return count;
    }

    private static void ValidateHash(ReadOnlySpan<byte> groundHash)
    {
        if (groundHash.Length != SHA256.HashSizeInBytes)
            throw new ArgumentException("Expected a SHA-256 hash.", nameof(groundHash));
    }
}
