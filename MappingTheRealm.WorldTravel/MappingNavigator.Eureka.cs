using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.GameData;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;
using ContentFinderCondition = Lumina.Excel.Sheets.ContentFinderCondition;
using EurekaAethernet = Lumina.Excel.Sheets.EurekaAethernet;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private const uint EurekaWarpPrefix = 0xFFF40000;

    internal static bool IsEurekaWarp(uint id) => (id & 0xFFFF0000u) == EurekaWarpPrefix;
    internal uint EurekaEntranceEventId { get; private set; }

    private static readonly uint[] EurekaZones = [283, 581, 598, 639];

    internal sealed record EurekaShard(TerritoryNode Node, uint PlaceNameId) : InstanceShard(Node, PlaceNameId)
    {
        internal override string MetadataType => "eureka";
        internal override bool IsAttuned(RuntimeQueryContext runtime) => true; // fix...
    }

    private List<EurekaShard> ReadEurekaAethernetShards()
    {
        var shards = new List<EurekaShard>();

        // EurekaAethernet stores all the place names; these need to be in the same order as that sheet
        // the object IDs do not appear to be cross-referenced anywhere except in the Level sheet and in level data
        uint[] shardsOrdered = [
            // anemos
            2009421, 2009432, 2009433,
            // pagos
            2009562, 2009563, 2009564, 2009565,
            // pyros
            2009615, 2009616, 2009617, 2009618,
            // hydatos
            2009713, 2009714, 2009715,
        ];

        if (_gameData.GetExcelSheet<EurekaAethernet>() is not { } eurekaAethernet)
            return shards;

        foreach (var (objId, placeName) in shardsOrdered.Zip(eurekaAethernet.Skip(1))) // skip row 0
        {
            if (!EObjs.TryGetValue(objId, out var eobj))
                continue;

            foreach (var location in eobj.Location)
                shards.Add(new EurekaShard(new TerritoryNode
                {
                    TerritoryId = location.TerritoryId,
                    Position = location.Position3D,
                    DistancedPosition = location.PositionInFront(3),
                    Type = NodeType.EurekaAethernet,
                    MetadataId = eobj.Id
                }, placeName.Location.RowId));
        }

        return shards;
    }

    internal List<EurekaShard> EurekaAethernetShards { get; }

    private sealed class EurekaAethernetProvider(List<EurekaShard> shards) : IMovementProvider
    {
        public IEnumerable<TerritoryNode> GetAnchorNodes() => shards.Select(shard => shard.Node);
    }

    private void AddEurekaWarps()
    {
        if (!_entrances.TryGetValue(EurekaScript, out var entrance) ||
            entrance.Npcs.Find(npc => npc.Location.Count != 0) is not { } npc ||
            _gameData.GetExcelSheet<ContentFinderCondition>() is not { } duties)
            return;

        EurekaEntranceEventId = entrance.Talk.RowId;

        var warpNpc = WarpNpcs.GetValueOrDefault(npc.Id) ?? new WarpNPC(npc.Id, npc.Name);
        foreach (var source in npc.Location)
            if (warpNpc.Location.All(location => location.TerritoryId != source.TerritoryId))
                warpNpc.Location.Add(source);

        foreach (var dutyId in EurekaZones)
        {
            if (!duties.TryGetRow(dutyId, out var duty))
                continue;

            var territory = duty.TerritoryType.RowId;
            if (EurekaAethernetShards.Find(shard => shard.Node.TerritoryId == territory) is not { } camp)
                continue;

            var warpId = EurekaWarpPrefix | territory;
            var arrival = camp.Node.DistancedPosition ?? camp.Node.Position;
            var warp = new Warp(warpId, GetTerritoryPlaceName(territory), string.Empty, 1, [duty.UnlockCriteria.RowId], 0, 0, 0, false)
            {
                DataId = npc.Id,
                PopRange = new PopRange(warpId) { Location = new Location(territory, arrival.X, arrival.Y, arrival.Z, 0) },
                WarpType = WarpType.ENpc,
                // confirmation window is long and full of bullshit
                Prompts = [new(GetTerritoryPlaceName(territory))]
            };
            foreach (var source in npc.Location)
                warp.Instances.Add(new WarpInstance(source, npc.Id, "npc"));
            Warps.Add(warpId, warp);
            warpNpc.Warps.Add(warp);
        }

        WarpNpcs[npc.Id] = warpNpc;
    }
}
