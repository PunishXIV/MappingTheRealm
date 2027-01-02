using FFXIVClientStructs.FFXIV.Client.Game;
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
    private const uint ContentTypeEureka = 26;
    private const uint EurekaWarpPrefix = 0xFFF40000;

    internal static bool IsEurekaWarp(uint id) => (id & 0xFFFF0000u) == EurekaWarpPrefix;
    internal uint EurekaEntranceEventId { get; private set; }

    internal sealed record EurekaShard(TerritoryNode Node, uint PlaceNameId, byte UnlockIndex) : InstanceShard(Node, PlaceNameId)
    {
        internal override string MetadataType => "eureka";
        internal override bool IsAttuned(RuntimeQueryContext runtime) =>
            runtime.CurrentTerritory == Node.TerritoryId &&
            runtime.EurekaAethernetAttunements is { } mask &&
            (mask & (1u << UnlockIndex)) != 0;
    }

    private List<EurekaShard> ReadEurekaAethernetShards()
    {
        var shards = new List<EurekaShard>();

        // EurekaAethernet stores all the place names; these need to be in the same order as that sheet
        // all object IDs are all hardcoded in the client
        (uint objId, byte unlockIndex)[] shardsOrdered = [
            // anemos
            (2009421, 0), (2009432, 1), (2009433, 2),
            // pagos
            (2009562, 8), (2009563, 9), (2009564, 10), (2009565, 11),
            // pyros
            (2009615, 12), (2009616, 13), (2009617, 14), (2009618, 15),
            // hydatos
            (2009713, 21), (2009714, 22), (2009715, 23),
        ];

        if (_gameData.GetExcelSheet<EurekaAethernet>() is not { } eurekaAethernet)
            return shards;

        foreach (var ((objId, unlockIndex), placeName) in shardsOrdered.Zip(eurekaAethernet.Skip(1))) // skip row 0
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
                }, placeName.Location.RowId, unlockIndex));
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

        foreach (var duty in duties.Where(d => d.ContentType.RowId == ContentTypeEureka))
        {
            var territory = duty.TerritoryType.RowId;
            if (EurekaAethernetShards.Find(shard => shard.Node.TerritoryId == territory) is not { } camp)
                continue;

            var warpId = EurekaWarpPrefix | territory;
            var arrival = camp.Node.DistancedPosition ?? camp.Node.Position;
            var territoryPlaceName = GetTerritoryPlaceName(territory);
            var warp = new Warp(warpId, territoryPlaceName, string.Empty, 1, [duty.UnlockCriteria.RowId], 0, 0, 0, false)
            {
                DataId = npc.Id,
                PopRange = new PopRange(warpId) { Location = new Location(territory, arrival.X, arrival.Y, arrival.Z, 0) },
                WarpType = WarpType.ENpc,
                // confirmation prompt is long and full of bullshit, but always contains the placename
                Prompts = [new(territoryPlaceName)]
            };
            foreach (var source in npc.Location)
                warp.Instances.Add(new WarpInstance(source, npc.Id, "npc"));
            Warps.Add(warpId, warp);
            warpNpc.Warps.Add(warp);
        }

        WarpNpcs[npc.Id] = warpNpc;
    }
}
