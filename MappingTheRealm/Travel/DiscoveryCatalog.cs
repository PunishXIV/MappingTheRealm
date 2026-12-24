using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal enum DiscoveryKind { AetherCurrent, Sightseeing }

internal sealed record DiscoveryDestination(
    uint Id, uint Territory, uint Map, Vector3 Position, float Radius, string Name, uint ObjectId = 0,
    string? Emote = null, ushort StartTime = 0, ushort EndTime = 0, string? Weather = null, uint WeatherId = 0,
    int LogNumber = 0, ushort EmoteId = 0)
{
    internal bool RequiresExtendedArrLog => LogNumber != 0 && Id is >= 0x210014 and <= 0x21004F;
}

internal sealed record DiscoveryZone(uint Territory, uint Expansion, string ExpansionName, string Name, DiscoveryDestination[] Destinations);

internal static class DiscoveryCatalog
{
    internal static DiscoveryZone[] Read(GameData data, DiscoveryKind kind)
    {
        var territories = Sheet<TerritoryType>(data);
        var destinations = kind == DiscoveryKind.AetherCurrent ? ReadCurrents(data) : ReadVistas(data);
        return destinations.GroupBy(entry => entry.Territory).Select(group =>
        {
            var territory = territories.GetRow(group.Key);
            return new DiscoveryZone(group.Key, territory.ExVersion.RowId,
                territory.ExVersion.ValueNullable?.Name.ExtractText() ?? $"Expansion {territory.ExVersion.RowId}",
                territory.PlaceName.ValueNullable?.Name.ExtractText() ?? $"Territory {group.Key}", group.ToArray());
        }).OrderBy(zone => zone.Expansion).ThenBy(zone => zone.Name, StringComparer.CurrentCulture).ToArray();
    }

    private static IEnumerable<DiscoveryDestination> ReadCurrents(GameData data)
    {
        var placed = Sheet<AetherCurrentCompFlgSet>(data)
            .Where(set => set.Territory.RowId != 0)
            .SelectMany(set => set.AetherCurrents
                .Where(current => current.ValueNullable is { } row && row.Quest.RowId == 0 && current.RowId != 0)
                .Select(current => (Current: current.RowId, Territory: set.Territory.RowId)))
            .Distinct().ToLookup(current => current.Current);
        var objects = Sheet<EObj>(data)
            .Where(obj => placed.Contains(obj.Data.RowId)).ToDictionary(obj => obj.RowId, obj => obj.Data.RowId);
        var locations = Sheet<Level>(data).Where(level => objects.ContainsKey(level.Object.RowId))
            .ToLookup(level => (level.Territory.RowId, Current: objects[level.Object.RowId]));
        foreach (var group in placed)
            foreach (var current in group)
                foreach (var level in locations[(current.Territory, current.Current)])
                    yield return new(current.Current, current.Territory, MapId(level), Position(level),
                        0, "Aether current", level.Object.RowId);
    }

    private static IEnumerable<DiscoveryDestination> ReadVistas(GameData data)
    {
        var weather = Sheet<Weather>(data);
        var counts = new Dictionary<uint, int>();
        foreach (var vista in Sheet<Adventure>(data).OrderBy(row => row.RowId))
        {
            if (vista.Level.ValueNullable is not { } level || level.Territory.RowId == 0)
                continue;
            var expansion = level.Territory.Value.ExVersion.RowId;
            var number = counts[expansion] = counts.GetValueOrDefault(expansion) + 1;
            yield return new(vista.RowId, level.Territory.RowId, MapId(level), Position(level),
                Math.Max(level.Radius, 0.75f), vista.Name.ExtractText(),
                Emote: vista.Emote.ValueNullable?.Name.ExtractText(), StartTime: vista.MinTime, EndTime: vista.MaxTime,
                Weather: vista.Unknown0 == 0 ? null : weather.GetRowOrDefault(vista.Unknown0)?.Name.ExtractText(),
                WeatherId: vista.Unknown0, LogNumber: number, EmoteId: checked((ushort)vista.Emote.RowId));
        }
    }

    private static Vector3 Position(Level row) => new(row.X, row.Y, row.Z);
    private static uint MapId(Level row) => row.Map.RowId != 0 ? row.Map.RowId : row.Territory.ValueNullable?.Map.RowId ?? 0;
    private static ExcelSheet<T> Sheet<T>(GameData data) where T : struct, IExcelRow<T> =>
        data.GetExcelSheet<T>() ?? throw new InvalidOperationException($"{typeof(T).Name} data is unavailable.");
}
