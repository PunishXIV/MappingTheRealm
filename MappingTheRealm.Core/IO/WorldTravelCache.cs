using System.Numerics;
using System.Security.Cryptography;

namespace MappingTheRealm.IO;

public static class WorldTravelCache
{
    public sealed record Seed(uint Id, string Source, Vector3 Position);

    public static List<Seed> ReadSeeds(string file, uint territory, out bool mountable, out uint currentFlag, out uint exVersion,
        HashSet<uint>? seedTerritories = null)
    {
        var bytes = File.ReadAllBytes(file);
        if (bytes.Length < 40 || !SHA256.HashData(bytes.AsSpan(0, bytes.Length - 32)).AsSpan().SequenceEqual(bytes.AsSpan(bytes.Length - 32)))
            throw new InvalidDataException("WorldTravel cache checksum mismatch");
        using var stream = new MemoryStream(bytes, 0, bytes.Length - 32, false);
        using var r = new BinaryReader(stream);
        if (r.ReadInt32() != 0x57545256 || r.ReadInt32() != 1) throw new InvalidDataException("WorldTravel cache format mismatch");
        Console.WriteLine($"worldTravelCacheVersion={r.ReadString()}");
        var seeds = new List<Seed>();
        var seen = new HashSet<uint>();
        var seenExit = new HashSet<uint>();
        var n = Count(r);
        for (var i = 0; i < n; i++)
        {
            if (!r.ReadBoolean()) throw new InvalidDataException("Null PopRange");
            var id = r.ReadUInt32();
            var loc = Location(r);
            if (loc.Territory != 0) seedTerritories?.Add(loc.Territory);
            if (loc.Territory == territory && seen.Add(id)) seeds.Add(new(id, "PopRange", loc.Position));
        }
        n = Count(r);
        for (var i = 0; i < n; i++) { r.ReadUInt32(); r.ReadString(); r.ReadInt32(); Locations(r); }
        n = Count(r);
        for (var i = 0; i < n; i++) { r.ReadUInt32(); NullableString(r); Locations(r); }
        n = Count(r);
        for (var i = 0; i < n; i++) { r.ReadUInt32(); NullableString(r); r.ReadUInt32(); Locations(r); Locations(r); }
        n = Count(r);
        for (var i = 0; i < n; i++)
        {
            r.ReadUInt32(); r.ReadString(); r.ReadUInt32(); Locations(r);
            var routes = Count(r);
            for (var j = 0; j < routes; j++) { r.ReadUInt32(); r.ReadUInt32(); r.ReadUInt32(); r.ReadUInt32(); }
        }
        n = Count(r);
        for (var i = 0; i < n; i++)
        {
            r.ReadUInt32(); r.ReadString(); r.ReadUInt32(); r.ReadByte();
            var instances = Count(r);
            for (var j = 0; j < instances; j++) { Location(r); r.ReadUInt32(); r.ReadByte(); r.ReadByte(); }
        }
        n = Count(r);
        for (var i = 0; i < n; i++)
        {
            var id = r.ReadUInt32(); r.ReadUInt32(); r.ReadString(); r.ReadByte(); r.ReadUInt32();
            var loc = Location(r);
            var main = r.ReadBoolean(); r.ReadBoolean(); r.ReadUInt32();
            var pop = Pop(r);
            var arrival = pop.Territory != 0 ? pop : loc;
            if (arrival.Territory != 0) seedTerritories?.Add(arrival.Territory);
            if (arrival.Territory == territory)
                seeds.Add(new(id, main ? "AetheryteArrival" : "AethernetArrival", arrival.Position));
        }
        n = Count(r);
        for (var i = 0; i < n; i++)
        {
            r.ReadUInt32(); r.ReadString(); r.ReadString(); r.ReadUInt32();
            var quests = Count(r); for (var j = 0; j < quests; j++) r.ReadUInt32();
            r.ReadUInt32(); r.ReadUInt16(); r.ReadUInt32(); r.ReadBoolean(); r.ReadUInt32(); Pop(r); r.ReadInt32(); r.ReadBoolean();
            var instances = Count(r); for (var j = 0; j < instances; j++) { Location(r); r.ReadUInt32(); r.ReadString(); }
        }
        n = Count(r);
        for (var i = 0; i < n; i++) { r.ReadUInt32(); r.ReadString(); Locations(r); var c = Count(r); for (var j = 0; j < c; j++) r.ReadUInt32(); }
        n = Count(r);
        for (var i = 0; i < n; i++) { r.ReadUInt32(); r.ReadString(); Location(r); var c = Count(r); for (var j = 0; j < c; j++) r.ReadUInt32(); }
        mountable = false; currentFlag = 0; exVersion = 0;
        n = Count(r);
        for (var i = 0; i < n; i++)
        {
            var id = r.ReadUInt32(); r.ReadString(); r.ReadString(); var canMount = r.ReadBoolean(); r.ReadString();
            var version = r.ReadUInt32(); var flag = r.ReadUInt32(); r.ReadUInt32(); r.ReadUInt32();
            if (id == territory) { mountable = canMount; currentFlag = flag; exVersion = version; }
            var exits = Count(r);
            for (var j = 0; j < exits; j++)
            {
                var exitId = r.ReadUInt32(); Vector(r); Vector(r); var destination = Pop(r);
                if (destination.Territory != 0) seedTerritories?.Add(destination.Territory);
                if (destination.Territory == territory && seenExit.Add(exitId)) seeds.Add(new(exitId, "ExitDestination", destination.Position));
            }
            var aetherytes = Count(r); for (var j = 0; j < aetherytes; j++) r.ReadUInt32();
            var warps = Count(r); for (var j = 0; j < warps; j++) r.ReadUInt32();
        }
        return seeds;
    }

    private static int Count(BinaryReader r)
    {
        var n = r.ReadInt32();
        return n is >= 0 and < 1_000_000 ? n : throw new InvalidDataException("WorldTravel cache count invalid");
    }
    private static (uint Territory, Vector3 Position) Location(BinaryReader r)
    {
        if (!r.ReadBoolean()) return default;
        var id = r.ReadUInt32(); var pos = Vector(r); r.ReadSingle();
        return (id, pos);
    }
    private static (uint Territory, Vector3 Position) Pop(BinaryReader r)
    {
        if (!r.ReadBoolean()) return default;
        r.ReadUInt32(); return Location(r);
    }
    private static Vector3 Vector(BinaryReader r) => new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
    private static void Locations(BinaryReader r) { var n = Count(r); for (var i = 0; i < n; i++) Location(r); }
    private static void NullableString(BinaryReader r) { if (r.ReadBoolean()) r.ReadString(); }
}
