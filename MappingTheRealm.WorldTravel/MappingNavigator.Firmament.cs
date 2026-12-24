using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;
using Warp = MappingTheRealm.WorldTravel.Models.Warp;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private const uint FirmamentUse = 21;
    internal const uint FirmamentCrystalWarpId = 0xFFF00003;

    internal uint FirmamentTerritory { get; private set; }
    internal uint FirmamentAetheryteId { get; private set; }

    internal Warp? FirmamentEntrance => Warps.Values.FirstOrDefault(warp =>
        warp.Name.Length != 0 && warp.PopRange?.Location?.TerritoryId == FirmamentTerritory);

    internal sealed record FirmamentShard(TerritoryNode Source, TerritoryNode Arrival, uint PlaceNameId);

    internal List<FirmamentShard> FirmamentShards { get; }

    private List<FirmamentShard> ReadFirmamentShards()
    {
        var shards = new List<FirmamentShard>();
        if (_territorySheet.FirstOrDefault(row => row.TerritoryIntendedUse.RowId == FirmamentUse) is not { RowId: > 0 } firmament ||
            !_entrances.TryGetValue(FirmamentShardScript, out var shardScript) ||
            _gameData.GetExcelSheet<PlaceName>() is not { } places)
            return shards;

        FirmamentTerritory = firmament.RowId;
        FirmamentAetheryteId = firmament.Aetheryte.RowId;
        var values = shardScript.Talk.Script.Where(entry => entry.ScriptArg != 0)
            .ToDictionary(entry => entry.ScriptInstruction.ExtractText(), entry => entry.ScriptArg, StringComparer.Ordinal);
        for (var index = 1; index <= 8; index++)
        {
            var suffix = index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture);
            if (!values.TryGetValue("EOBJ" + suffix, out var objectId) ||
                !values.TryGetValue("PLACENAME" + suffix, out var placeId) ||
                !values.TryGetValue("POPRANGE" + suffix, out var popId) ||
                !places.HasRow(placeId) ||
                !PopRanges.TryGetValue(popId, out var pop) ||
                pop.Location is not { } arrival || arrival.TerritoryId != FirmamentTerritory ||
                !EObjs.TryGetValue(objectId, out var obj))
                continue;

            var arrivalNode = new TerritoryNode
            {
                TerritoryId = FirmamentTerritory,
                Position = arrival.Position3D,
                Type = NodeType.PopRange,
            };
            foreach (var location in obj.Location.Where(location => location.TerritoryId == FirmamentTerritory))
                shards.Add(new FirmamentShard(new TerritoryNode
                {
                    TerritoryId = FirmamentTerritory,
                    Position = location.Position3D,
                    DistancedPosition = location.PositionInFront(3f),
                    Type = NodeType.FirmamentAethernet,
                    MetadataId = objectId,
                }, arrivalNode, placeId));
        }
        return shards;
    }

    private sealed class FirmamentAethernetProvider(List<FirmamentShard> shards) : IMovementProvider
    {
        public IEnumerable<TerritoryNode> GetAnchorNodes() =>
            shards.SelectMany(shard => new[] { shard.Source, shard.Arrival });
    }
}
