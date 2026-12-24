using System.Numerics;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal sealed record Connection(uint From, Vector3 Departure, string Name, uint To, string Destination, TravelMode Mode, ulong Gil, bool Available,
    uint MapId, Models.Warp? Passage);

internal partial class MappingNavigator
{
    private ILookup<uint, (Vector3 Position, uint Map)>? floorSamples;

    internal uint DepartureMap(uint territory, Vector3 position)
    {
        floorSamples ??= ReadFloorSamples();
        uint match = 0;
        foreach (var sample in floorSamples[territory])
        {
            if (Vector3.DistanceSquared(position, sample.Position) > 9) continue;
            if (match != 0 && match != sample.Map) return 0;
            match = sample.Map;
        }
        return match;
    }

    private ILookup<uint, (Vector3, uint)> ReadFloorSamples()
    {
        var maps = _gameData.GetExcelSheet<Lumina.Excel.Sheets.Map>()!;
        var multi = maps
            .Where(m => m.TerritoryType.RowId != 0 && m.SizeFactor > 0)
            .GroupBy(m => m.TerritoryType.RowId).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        return _gameData.GetExcelSheet<Lumina.Excel.Sheets.Level>()!
            .Where(l => l.Map.RowId != 0 && multi.Contains(l.Territory.RowId) &&
                maps.TryGetRow(l.Map.RowId, out var map) && map.TerritoryType.RowId == l.Territory.RowId)
            .ToLookup(l => l.Territory.RowId, l => (new Vector3(l.X,l.Y,l.Z), l.Map.RowId));
    }

    internal Connection[] Network(RuntimeQueryContext snapshot)
    {
        GlobalState.Begin(snapshot.Clone());
        try { return Graph.Connections(this).ToArray(); }
        finally { GlobalState.End(); }
    }
}

internal partial class PathfindGraph
{
    internal IEnumerable<Connection> Connections(MappingNavigator nav)
    {
        var crystals = nav.GetAetherytes();
        var warps = nav.GetWarps();
        var zones = nav.GetTerritories();
        for (int i = 0; i < _adjacency.Length; i++)
        {
            var a = _nodes[i];
            foreach (var edge in _adjacency[i])
            {
                if (edge.Mode == TravelMode.Walk || edge.ToNodeId < 0 || edge.ToNodeId >= _nodes.Length) continue;
                var b = _nodes[edge.ToNodeId];
                var passage = edge.Mode == TravelMode.Warp && uint.TryParse(edge.MetadataId.Split(':')[0], out var id)
                    ? warps.GetValueOrDefault(id) : null;
                string name = edge.Mode switch
                {
                    TravelMode.Aethernet => crystals.GetValueOrDefault(a.MetadataId)?.Name ?? "Aethernet",
                    TravelMode.Warp when passage != null => passage.Name,
                    TravelMode.ExitRange => "Zone exit",
                    TravelMode.ChocoboPorter => "Chocobo porter",
                    _ => edge.Mode.ToString()
                };
                var dest = edge.Mode == TravelMode.Aethernet ? crystals.GetValueOrDefault(b.MetadataId)?.Name : null;
                yield return new(a.TerritoryId,a.Position,string.IsNullOrWhiteSpace(name) ? edge.Mode.ToString() : name,
                    b.TerritoryId,dest ?? zones.GetValueOrDefault(b.TerritoryId)?.PlaceName ?? $"T{b.TerritoryId}",
                    edge.Mode,edge.GilCost,edge.IsAvailable?.Invoke() ?? true,nav.DepartureMap(a.TerritoryId,a.Position),passage);
            }
        }
    }
}
