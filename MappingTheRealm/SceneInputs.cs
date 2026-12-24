using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal static class SceneInputs
{
    internal static (uint Filter, uint[] SharedGroups, string Key) PrebuildLayout(TerritoryType row, string bg, byte[] lvb)
    {
        uint filter = FindFilterKey(lvb, row.RowId, row.ContentFinderCondition.RowId).Key;
        var rows = new List<ExdZoneSharedGroup>();
        foreach (var group in row.ZoneSharedGroup.Value) rows.Add(group);
        var groups = ZoneSharedGroupsAllDone(rows);
        return (filter, groups, CacheKey(bg, filter, [], groups));
    }

    public static (uint Key, uint FilterTerritory) FindFilterKey(byte[] lvb, uint territory, uint cfc)
        => FindFilterKey(lvb, territory, cfc, 0);

    public static (uint Key, uint FilterTerritory) FindFilterKey(byte[] lvb, uint territory, uint cfc, uint layerFilterKey, bool requireUnique = false)
    {
        ArgumentNullException.ThrowIfNull(lvb);
        var section = 12;
        if (lvb.Length < section) throw new InvalidDataException("LVB has no header.");
        var sections = U32(lvb, 8);
        for (uint i = 0; i < sections; ++i)
        {
            Check(lvb, section, 8);
            var size = checked((int)U32(lvb, section + 4));
            if (size < 8) throw new InvalidDataException("Invalid LVB section size.");
            Check(lvb, section, size);
            if (U32(lvb, section) == 0x314E4353)
            {
                var scene = section + 8;
                Check(lvb, scene, 0x40);
                var filters = I32(lvb, scene + 0x0C);
                if (filters <= 0) return (0, 0);
                var list = checked(scene + filters);
                Check(lvb, list, 8);
                var entries = I32(lvb, list);
                var count = I32(lvb, list + 4);
                if (entries < 0 || count < 0) throw new InvalidDataException("Invalid LVB filter list.");
                var first = checked(list + entries);
                if ((long)count * 0x1C > lvb.Length - first)
                    throw new InvalidDataException("LVB filters exceed file bounds.");
                uint cfcKey = 0, cfcTerritory = 0, territoryKey = 0, territoryId = 0, layerTerritory = 0;
                var foundCfc = false;
                var foundTerritory = false;
                var foundLayer = false;
                for (var j = 0; j < count; ++j)
                {
                    var entry = first + j * 0x1C;
                    var key = U32(lvb, entry + 4);
                    var filterTerritory = U16(lvb, entry + 0x10);
                    var filterCfc = U16(lvb, entry + 0x12);
                    if (cfc != 0 && filterCfc == cfc && (!foundCfc || key < cfcKey))
                    {
                        cfcKey = key;
                        cfcTerritory = filterTerritory;
                        foundCfc = true;
                    }
                    if (requireUnique && territory != 0 && filterTerritory == territory && foundTerritory && key != territoryKey)
                        return (0, 0);
                    if (territory != 0 && filterTerritory == territory && (!foundTerritory || key < territoryKey))
                    {
                        territoryKey = key;
                        territoryId = filterTerritory;
                        foundTerritory = true;
                    }
                    if (territory == 0 && key == layerFilterKey)
                    {
                        layerTerritory = filterTerritory;
                        foundLayer = true;
                    }
                }
                if (foundCfc) return (cfcKey, cfcTerritory);
                if (foundTerritory) return (territoryKey, territoryId);
                if (foundLayer) return (layerFilterKey, layerTerritory);
                return (0, 0);
            }
            section = checked(section + size);
        }
        throw new InvalidDataException("LVB has no SCN1 section.");
    }

    public static uint[] ZoneSharedGroupsAllDone(IEnumerable<ExdZoneSharedGroup> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var result = new List<uint>();
        foreach (var row in rows)
            result.Add(row.CompletedIndex());
        return result.ToArray();
    }

    public static string CacheKey(string bg, uint filterKey, IEnumerable<uint> festivalLayers, IEnumerable<uint> zoneSharedGroups)
    {
        var result = new StringBuilder(bg.Replace('/', '_')).Append("__").Append(filterKey.ToString("X", CultureInfo.InvariantCulture)).Append("__");
        AppendHex(result, festivalLayers);
        result.Append("__");
        AppendHex(result, zoneSharedGroups);
        return result.ToString();
    }

    public static string BaseKey(string cacheKey)
    {
        var first = cacheKey.IndexOf("__", StringComparison.Ordinal);
        var second = first < 0 ? -1 : cacheKey.IndexOf("__", first + 2, StringComparison.Ordinal);
        return second < 0 ? cacheKey : cacheKey[..second];
    }

    private static void AppendHex(StringBuilder text, IEnumerable<uint> values)
    {
        var first = true;
        foreach (var value in values)
        {
            if (!first) text.Append('.');
            text.Append(value.ToString("X", CultureInfo.InvariantCulture));
            first = false;
        }
    }

    private static void Check(byte[] data, int offset, int length)
    {
        if (offset < 0 || length < 0 || offset > data.Length - length)
            throw new InvalidDataException("LVB offset is outside file bounds.");
    }

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    private static int I32(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
}
