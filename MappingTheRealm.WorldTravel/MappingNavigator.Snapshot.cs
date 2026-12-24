using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private static readonly uint SnapshotMagic = 0x3152544D;
    private static readonly int SnapshotFormatVersion = 2;
    private static readonly string SnapshotResourceName = "mapping-snapshot.bin.gz";

    private void SaveSnapshot(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        using var file = File.Create(path);
        using var compressed = new GZipStream(file, CompressionLevel.SmallestSize);
        using var writer = new BinaryWriter(compressed);
        writer.Write(SnapshotMagic);
        writer.Write(SnapshotFormatVersion);
        writer.Write(_gameVersion);
        WriteSnapshot(writer);
    }

    private bool TryLoadEmbeddedSnapshot()
    {
        if (_gameData.Options.DefaultExcelLanguage != Lumina.Data.Language.English)
            return false;

        var assembly = Assembly.GetExecutingAssembly();
        using var resource = assembly.GetManifestResourceStream(SnapshotResourceName);
        if (resource is null) return false;
        try
        {
            using var compressed = new GZipStream(resource, CompressionMode.Decompress);
            using var reader = new BinaryReader(compressed);
            if (reader.ReadUInt32() != SnapshotMagic || reader.ReadInt32() != SnapshotFormatVersion)
                return false;
            var snapshotGameVersion = reader.ReadString();
            if (!string.Equals(snapshotGameVersion, _gameVersion, StringComparison.Ordinal))
            {
                Console.Error.WriteLine($"[MappingNavigator] Snapshot game version {snapshotGameVersion} does not match {_gameVersion}; rebuilding from Lumina.");
                return false;
            }
            ReadSnapshot(reader);
            Console.Error.WriteLine($"[MappingNavigator] Loaded embedded snapshot for {_gameVersion}.");
            return true;
        }
        catch (Exception exception)
        {
            ClearSnapshotState();
            Console.Error.WriteLine($"[MappingNavigator] Could not load embedded snapshot; rebuilding from Lumina: {exception}");
            return false;
        }
    }

    private void WriteSnapshot(BinaryWriter writer)
    {
        WriteEntries(writer, PopRanges, (output, entry) =>
        {
            output.Write(entry.Key);
            WriteOptionalLocation(output, entry.Value.Location);
        });
        WriteEntries(writer, Territories, (output, entry) =>
        {
            var territory = entry.Value;
            output.Write(entry.Key);
            output.Write(territory.Name);
            output.Write(territory.PlaceName);
            output.Write(territory.Mountable);
            output.Write(territory.Bg);
            output.Write(territory.ExVersionRowId);
            output.Write(territory.AetherCurrentCompFlgSetRowId);
            output.Write(territory.MountSpeedFirstUnlockId);
            output.Write(territory.MountSpeedSecondUnlockId);
            WriteEntries(output, territory.ExitRanges, (nested, exitEntry) =>
            {
                nested.Write(exitEntry.Key);
                WriteVector3(nested, exitEntry.Value.Position);
                WriteVector3(nested, exitEntry.Value.Scale);
                WritePopRangeReference(nested, exitEntry.Value.PopRange);
                WritePopRangeReference(nested, exitEntry.Value.Arrival);
            });
        });
        WriteEntries(writer, Aetherytes, (output, entry) =>
        {
            var value = entry.Value;
            output.Write(entry.Key);
            output.Write(value.Id);
            output.Write(value.DataId);
            output.Write(value.Name);
            output.Write(value.SubIndex);
            output.Write(value.AethernetGroup);
            WriteLocation(output, value.Location);
            WritePopRangeReference(output, value.PopRange);
            output.Write(value.IsAetheryte);
            output.Write(value.TargetOnly);
        });
        WriteEntries(writer, WksAetherytes, (output, entry) =>
        {
            var value = entry.Value;
            output.Write(entry.Key);
            output.Write(value.Name);
            output.Write(value.TerritoryId);
            output.Write(value.TeleportIndex);
            WriteArray(output, value.Instances, static (nested, instance) =>
            {
                nested.Write(instance.BaseId);
                WriteLocation(nested, instance.Location);
                nested.Write(instance.RequiredDevGrade);
                nested.Write(instance.ReplacementDevGrade);
            });
        });
        WriteEntries(writer, Warps.Where(entry => !IsScriptedQuestWarp(entry.Key)).ToDictionary(), (output, entry) =>
        {
            var value = entry.Value;
            output.Write(entry.Key);
            output.Write(value.Id);
            output.Write(value.Name);
            output.Write(value.Question);
            output.Write(value.CompleteParam);
            WriteArray(output, value.QuestSlots, static (nested, item) => nested.Write(item));
            output.Write(value.MinLevelRequirement);
            output.Write(value.GilCost);
            output.Write(value.WarpLogicRowId);
            output.Write(value.DestinationInn);
            output.Write(value.DataId);
            WritePopRangeReference(output, value.PopRange);
            output.Write((int)value.WarpType);
            WriteArray(output, value.Instances, static (nested, instance) =>
            {
                WriteLocation(nested, instance.Location);
                nested.Write(instance.OwnerId);
                nested.Write(instance.OwnerType);
                nested.Write(instance.FestivalId);
                nested.Write(instance.FestivalPhase);
            });
        });
        WriteEntries(writer, WarpNpcs, (output, entry) =>
        {
            output.Write(entry.Key);
            output.Write(entry.Value.Name);
            WriteArray(output, entry.Value.Location, static (nested, location) => WriteLocation(nested, location));
            WriteArray(output, entry.Value.Warps.Where(warp => !IsScriptedQuestWarp(warp.Id)).OrderBy(x => x.Id).ToArray(),
                static (nested, warp) => nested.Write(warp.Id));
        });
        WriteEntries(writer, WarpObjs, (output, entry) =>
        {
            output.Write(entry.Key);
            output.Write(entry.Value.Name);
            WriteOptionalLocation(output, entry.Value.Location);
            WriteArray(output, entry.Value.Warps.OrderBy(x => x.Id).ToArray(), static (nested, warp) => nested.Write(warp.Id));
        });
        WriteEntries(writer, ENpcs, (output, entry) =>
        {
            output.Write(entry.Key);
            output.Write(entry.Value.Name);
            output.Write((int)entry.Value.NpcType);
            WriteArray(output, entry.Value.Location, static (nested, location) => WriteLocation(nested, location));
        });
        WriteEntries(writer, EObjs, (output, entry) =>
        {
            output.Write(entry.Key);
            WriteNullableString(output, entry.Value.Name);
            WriteArray(output, entry.Value.Location, static (nested, location) => WriteLocation(nested, location));
        });
        WriteEntries(writer, PortalObjs, (output, entry) =>
        {
            output.Write(entry.Key);
            WriteNullableString(output, entry.Value.Name);
            output.Write(entry.Value.QuestId);
            WriteArray(output, entry.Value.Location, static (nested, location) => WriteLocation(nested, location));
            WriteArray(output, entry.Value.DestLocations, static (nested, location) => WriteLocation(nested, location));
        });
        WriteEntries(writer, ChocoboPorters, (output, entry) =>
        {
            output.Write(entry.Key);
            output.Write(entry.Value.Name);
            output.Write(entry.Value.StandId);
            WriteArray(output, entry.Value.Location, static (nested, location) => WriteLocation(nested, location));
            WriteArray(output, entry.Value.Routes, static (nested, route) =>
            {
                nested.Write(route.TaxiRowId);
                nested.Write(route.DestinationStandId);
                nested.Write(route.Fare);
                nested.Write(route.TimeRequired);
            });
        });
        WriteArray(writer, Menders.Keys.OrderBy(x => x).ToArray(), static (output, id) => output.Write(id));
        WriteArray(writer, BuildEventPathMoveRoutes().ToArray(), static (output, route) =>
        {
            output.Write(route.Id); output.Write(route.NpcId); output.Write(route.RequiredQuestId);
            output.Write(route.Speed); output.Write(route.RideDistance); output.Write(route.EstimatedDistance);
            WriteRideNode(output, route.Source); WriteRideNode(output, route.Destination);
        });
    }

    internal static Dictionary<uint, List<(uint Id, string Source, Vector3 Position)>> ReadGroundArrivals()
    {
        using var resource = typeof(MappingNavigator).Assembly.GetManifestResourceStream(SnapshotResourceName)
            ?? throw new InvalidDataException("Missing travel snapshot.");
        using var compressed = new GZipStream(resource, CompressionMode.Decompress);
        using var reader = new BinaryReader(compressed);
        if (reader.ReadUInt32() != SnapshotMagic || reader.ReadInt32() != SnapshotFormatVersion)
            throw new InvalidDataException("Unsupported travel snapshot.");
        _ = reader.ReadString();
        Dictionary<uint, PopRange> pops = [];
        Dictionary<uint, Territory> territories = [];
        Dictionary<uint, Aetheryte> crystals = [];
        ReadArrivals(reader, pops, territories, [], crystals);
        Dictionary<uint, List<(uint Id, string Source, Vector3 Position)>> result = [];
        HashSet<(uint, uint)> seenExits = [];
        void Add(uint id, string source, Location? location)
        {
            if (location is null || location.TerritoryId == 0) return;
            var zone = location.TerritoryId;
            if (source == "ExitDestination" && !seenExits.Add((zone, id))) return;
            if (!result.TryGetValue(zone, out var list)) result.Add(zone, list = []);
            list.Add((id, source, location.Position3D));
        }
        foreach (var pop in pops.Values) Add(pop.Id, "PopRange", pop.Location);
        foreach (var crystal in crystals.Values)
            Add(crystal.Id, crystal.IsAetheryte ? "AetheryteArrival" : "AethernetArrival",
                crystal.PopRange?.Location is { TerritoryId: > 0 } arrival ? arrival : crystal.Location);
        foreach (var territory in territories.Values.OrderBy(t => t.Id))
            foreach (var exit in territory.ExitRanges.Values)
                Add(exit.Id, "ExitDestination", exit.PopRange?.Location);
        return result;
    }

    private static void ReadArrivals(BinaryReader reader, Dictionary<uint, PopRange> pops,
        Dictionary<uint, Territory> territories, Dictionary<uint, Territory.ExitRange> exits,
        Dictionary<uint, Aetheryte> crystals)
    {
        ReadCount(reader, () =>
        {
            var id = reader.ReadUInt32();
            pops.Add(id, new PopRange(id) { Location = ReadOptionalLocation(reader) });
        });
        ReadCount(reader, () =>
        {
            var key = reader.ReadUInt32();
            var territory = new Territory(
                key,
                reader.ReadString(),
                reader.ReadString(),
                reader.ReadBoolean(),
                reader.ReadString(),
                reader.ReadUInt32(),
                reader.ReadUInt32(),
                reader.ReadUInt32(),
                reader.ReadUInt32());
            ReadCount(reader, () =>
            {
                var exitId = reader.ReadUInt32();
                var exit = new Territory.ExitRange(exitId)
                {
                    Position = ReadVector3(reader),
                    Scale = ReadVector3(reader),
                };
                exit.PopRange = ReadPopRangeReference(reader, pops);
                exit.Arrival = ReadPopRangeReference(reader, pops);
                territory.ExitRanges.Add(exitId, exit);
                exits.TryAdd(exitId, exit);
            });
            territories.Add(key, territory);
        });
        ReadCount(reader, () =>
        {
            var key = reader.ReadUInt32();
            var id = reader.ReadUInt32();
            var dataId = reader.ReadUInt32();
            var name = reader.ReadString();
            var subIndex = reader.ReadByte();
            var group = reader.ReadUInt32();
            var location = ReadLocation(reader);
            var popRange = ReadPopRangeReference(reader, pops);
            var isAetheryte = reader.ReadBoolean();
            var targetOnly = reader.ReadBoolean();
            crystals.Add(key, new Aetheryte(id, dataId, name, subIndex, group, location.TerritoryId,
                location.X, location.Y, location.Z, popRange, isAetheryte, targetOnly));
        });
    }

    private void ReadSnapshot(BinaryReader reader)
    {
        ClearSnapshotState();
        ReadArrivals(reader, PopRanges, Territories, ExitRanges, Aetherytes);
        ReadCount(reader, () =>
        {
            var id = reader.ReadUInt32();
            var value = new WksAetheryte(id, reader.ReadString(), reader.ReadUInt32(), reader.ReadByte());
            foreach (var instance in ReadArray(reader, () => new WksAetheryteInstance(
                         reader.ReadUInt32(), ReadLocation(reader), reader.ReadByte(), reader.ReadByte())))
                value.Instances.Add(instance);
            WksAetherytes.Add(id, value);
        });
        ReadCount(reader, () =>
        {
            var key = reader.ReadUInt32();
            var id = reader.ReadUInt32();
            var name = reader.ReadString();
            var question = reader.ReadString();
            var completeParam = reader.ReadUInt32();
            var requiredQuests = ReadArray(reader, () => reader.ReadUInt32());
            var minimumLevel = reader.ReadUInt32();
            var gilCost = reader.ReadUInt16();
            var logic = reader.ReadUInt32();
            var destinationInn = reader.ReadBoolean();
            var warp = new Warp(id, name, question, completeParam, requiredQuests, minimumLevel, gilCost, logic, destinationInn)
            {
                DataId = reader.ReadUInt32(),
            };
            warp.PopRange = ReadPopRangeReference(reader, PopRanges);
            warp.WarpType = (WarpType)reader.ReadInt32();
            foreach (var instance in ReadArray(reader, () => new WarpInstance(ReadLocation(reader), reader.ReadUInt32(), reader.ReadString(),
                         reader.ReadUInt16(), reader.ReadUInt16())))
                warp.Instances.Add(instance);
            Warps.Add(key, warp);
        });
        ReadCount(reader, () =>
        {
            var id = reader.ReadUInt32();
            var npc = new WarpNPC(id, reader.ReadString());
            npc.Location.AddRange(ReadArray(reader, () => ReadLocation(reader)));
            foreach (var warpId in ReadArray(reader, () => reader.ReadUInt32())) npc.Warps.Add(Warps[warpId]);
            WarpNpcs.Add(id, npc);
        });
        ReadCount(reader, () =>
        {
            var id = reader.ReadUInt32();
            var obj = new WarpOBJ(id, reader.ReadString()) { Location = ReadOptionalLocation(reader) };
            foreach (var warpId in ReadArray(reader, () => reader.ReadUInt32())) obj.Warps.Add(Warps[warpId]);
            WarpObjs.Add(id, obj);
        });
        ReadCount(reader, () =>
        {
            var id = reader.ReadUInt32();
            var npc = new ENPC(id, reader.ReadString(), (NPCType)reader.ReadInt32());
            npc.Location.AddRange(ReadArray(reader, () => ReadLocation(reader)));
            ENpcs.Add(id, npc);
        });
        ReadCount(reader, () =>
        {
            var id = reader.ReadUInt32();
            var obj = new EOBJ(id, ReadNullableString(reader));
            obj.Location.AddRange(ReadArray(reader, () => ReadLocation(reader)));
            EObjs.Add(id, obj);
        });
        ReadCount(reader, () =>
        {
            var id = reader.ReadUInt32();
            var portal = new PortalOBJ(id, ReadNullableString(reader)) { QuestId = reader.ReadUInt32() };
            portal.Location.AddRange(ReadArray(reader, () => ReadLocation(reader)));
            portal.DestLocations.AddRange(ReadArray(reader, () => ReadLocation(reader)));
            PortalObjs.Add(id, portal);
        });
        ReadCount(reader, () =>
        {
            var id = reader.ReadUInt32();
            var porter = new ChocoboPorter(id, reader.ReadString()) { StandId = reader.ReadUInt32() };
            porter.Location.AddRange(ReadArray(reader, () => ReadLocation(reader)));
            porter.Routes.AddRange(ReadArray(reader, () => new ChocoboTaxiRoute(
                reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32())));
            ChocoboPorters.Add(id, porter);
        });
        foreach (var id in ReadArray(reader, () => reader.ReadUInt32()))
            if (ENpcs.TryGetValue(id, out var mender)) Menders[id] = mender;
        _eventPathMoveRoutes = ReadArray(reader, () => new EventPathMoveRoute(
            reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadUInt32(), reader.ReadSingle(),
            reader.ReadSingle(), reader.ReadBoolean(), ReadRideNode(reader), ReadRideNode(reader))).ToList();

        foreach (var territory in Territories.Values)
        {
            territory.Aetherytes = Aetherytes.Values.Where(x => x.Location.TerritoryId == territory.Id).ToArray();
            territory.Warps = Warps.Values.Where(x => x.Instances.Count > 0 && x.Instances[0].Location.TerritoryId == territory.Id).ToArray();
        }
    }

    private void ClearSnapshotState()
    {
        Territories.Clear(); Aetherytes.Clear(); WksAetherytes.Clear(); WarpNpcs.Clear(); WarpObjs.Clear(); Warps.Clear(); ExitRanges.Clear();
        PopRanges.Clear(); ENpcs.Clear(); EObjs.Clear(); PortalObjs.Clear(); ChocoboPorters.Clear(); Menders.Clear();
        _detectedMutexGroups.Clear();
        _eventPathMoveRoutes = null;
    }

    internal static string ReadGameVersion(string gameDir)
    {
        try
        {
            var path = Path.GetFullPath(Path.Combine(gameDir, "..", "ffxivgame.ver"));
            return File.Exists(path) ? File.ReadAllText(path).Trim() : string.Empty;
        }
        catch { return string.Empty; }
    }

    private static void WriteEntries<TKey, TValue>(BinaryWriter writer, IDictionary<TKey, TValue> values,
        Action<BinaryWriter, KeyValuePair<TKey, TValue>> write)
    {
        writer.Write(values.Count);
        foreach (var entry in values) write(writer, entry);
    }

    private static void WriteArray<T>(BinaryWriter writer, ICollection<T> values, Action<BinaryWriter, T> write)
    {
        writer.Write(values.Count);
        foreach (var value in values) write(writer, value);
    }

    private static T[] ReadArray<T>(BinaryReader reader, Func<T> read)
    {
        var count = ReadValidatedCount(reader);
        var values = new T[count];
        for (var index = 0; index < count; index++) values[index] = read();
        return values;
    }

    private static void ReadCount(BinaryReader reader, Action read)
    {
        var count = ReadValidatedCount(reader);
        for (var index = 0; index < count; index++) read();
    }

    private static int ReadValidatedCount(BinaryReader reader)
    {
        var count = reader.ReadInt32();
        if (count is < 0 or > 10_000_000) throw new InvalidDataException($"Invalid snapshot collection size {count}.");
        return count;
    }

    private static void WriteLocation(BinaryWriter writer, Location value)
    {
        writer.Write(value.TerritoryId); writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z); writer.Write(value.Rotation);
    }

    private static Location ReadLocation(BinaryReader reader) =>
        new(reader.ReadUInt32(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static void WriteOptionalLocation(BinaryWriter writer, Location? value)
    {
        writer.Write(value is not null);
        if (value is not null) WriteLocation(writer, value);
    }

    private static Location? ReadOptionalLocation(BinaryReader reader) => reader.ReadBoolean() ? ReadLocation(reader) : null;

    private static void WritePopRangeReference(BinaryWriter writer, PopRange? value)
    {
        writer.Write(value is not null);
        if (value is null) return;
        writer.Write(value.Id);
        WriteOptionalLocation(writer, value.Location);
    }

    private static PopRange? ReadPopRangeReference(BinaryReader reader, Dictionary<uint, PopRange> pops)
    {
        if (!reader.ReadBoolean()) return null;
        var id = reader.ReadUInt32();
        var location = ReadOptionalLocation(reader);
        if (pops.TryGetValue(id, out var existing)) return existing;
        var value = new PopRange(id) { Location = location };
        if (id != 0) pops[id] = value;
        return value;
    }

    private static void WriteVector3(BinaryWriter writer, Vector3 value)
    {
        writer.Write(value.X); writer.Write(value.Y); writer.Write(value.Z);
    }

    private static Vector3 ReadVector3(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

    private static void WriteRideNode(BinaryWriter writer, TerritoryNode node)
    {
        writer.Write(node.TerritoryId);
        WriteVector3(writer, node.Position);
        writer.Write((int)node.Type);
        writer.Write(node.MetadataId);
    }

    private static TerritoryNode ReadRideNode(BinaryReader reader) => new()
    {
        TerritoryId = reader.ReadUInt32(),
        Position = ReadVector3(reader),
        Type = (NodeType)reader.ReadInt32(),
        MetadataId = reader.ReadUInt32(),
    };

    private static void WriteNullableString(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is not null) writer.Write(value);
    }

    private static string? ReadNullableString(BinaryReader reader) => reader.ReadBoolean() ? reader.ReadString() : null;
}
