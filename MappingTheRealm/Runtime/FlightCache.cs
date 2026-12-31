using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using MappingTheRealm.Navigation.NavVolume;
using System.IO;
using System.Threading;
using static MappingTheRealm.Navigation.NavVolume.FlightVolumeCodec;

namespace MappingTheRealm.Navigation;

internal static class FlightCache
{
    internal static uint Header(BinaryReader input, int expected)
    {
        if (input.ReadUInt32() != TerritoryMap.Magic) throw new InvalidDataException("Incorrect flight header");
        var version = input.ReadUInt32();
        if (version != 1 && version != TerritoryMap.Version)
            throw new InvalidDataException("Unsupported flight format");
        if (input.ReadInt32() != expected) throw new InvalidDataException("Outdated customization version");
        return version;
    }

    internal static void Repack(string path, int expected, CancellationToken token)
    {
        using var guard = new MeshFileLock(path, token);
        var parts = TerritoryNavigation.ReadColliderBaseline(new(path));
        var temp = path + $".{System.Guid.NewGuid():N}.repack.tmp";
        try
        {
            using (var input = new BinaryReader(File.OpenRead(path)))
            {
                if (Header(input, expected) != 1) return;
                using var output = new BinaryWriter(File.Create(temp));
                output.Write(TerritoryMap.Magic);
                output.Write(TerritoryMap.Version);
                output.Write(expected);
                IndexedFlightVolume.Repack(input, output, token);
                input.BaseStream.CopyTo(output.BaseStream);
            }
            token.ThrowIfCancellationRequested();
            File.Replace(temp, path, null);
            TerritoryNavigation.WriteColliderBaseline(new(path), parts);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public static TerritoryMap Read(BinaryReader input, int expected, FlightTileCache? cache = null, CancellationToken token = default)
    {
        return Read(input, expected, out _, cache, token);
    }

    internal static TerritoryMap Read(BinaryReader input, int expected, out uint version, FlightTileCache? cache = null, CancellationToken token = default)
    {
        version = Header(input, expected);
        var volume = IndexedFlightVolume.Read(input, cache, legacy: version == 1, token: token);
        return ReadSheets(new(expected, volume), new Reader(input.BaseStream));
    }

    private static TerritoryMap ReadSheets(TerritoryMap map, Reader input)
    {
        int count = input.ReadInt32();
        if (count is < 0 or > 100000) throw new InvalidDataException("Invalid flight sheet count");
        for (int i = 0; i < count; i++)
        {
            var plane = new Matrix4x3
            {
                Row0 = input.Point(), Row1 = input.Point(),
                Row2 = input.Point(), Row3 = input.Point()
            };
            map.Sheets.Add(new(plane));
        }
        return map;
    }

    public static void Write(BinaryWriter output, TerritoryMap map, CancellationToken token = default)
    {
        output.Write(TerritoryMap.Magic);
        output.Write(TerritoryMap.Version);
        output.Write(map.CustomizationVersion);
        IndexedFlightVolume.Write(output, map.Volume, token: token);
        output.Write(map.Sheets.Count);
        foreach (var sheet in map.Sheets)
        {
            var m = sheet.Transform;
            Point(output, m.Row0);
            Point(output, m.Row1);
            Point(output, m.Row2);
            Point(output, m.Row3);
        }
    }
}
