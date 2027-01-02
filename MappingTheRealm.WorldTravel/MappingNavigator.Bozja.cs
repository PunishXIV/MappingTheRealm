using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;
using ContentFinderCondition = Lumina.Excel.Sheets.ContentFinderCondition;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private const uint ContentTypeSaveTheQueen = 29;
    private const uint BozjaWarpPrefix = 0xFFF20000;

    internal static bool IsBozjaWarp(uint id) => (id & 0xFFFF0000u) == BozjaWarpPrefix;
    internal uint BozjaEntranceEventId { get; private set; }

    internal sealed record BozjaShard(TerritoryNode Node, uint PlaceNameId, ushort UnlockIndex) : InstanceShard(Node, PlaceNameId)
    {
        internal override string MetadataType => "bozja";
        internal override bool IsAttuned(RuntimeQueryContext runtime) =>
            runtime.CurrentTerritory == Node.TerritoryId &&
            runtime.BozjaAethernetAttunements is { } mask &&
            (UnlockIndex == ushort.MaxValue || (mask & (1u << UnlockIndex)) != 0);
    }

    // customtalk 721578 has all the bozja stuff
    private List<BozjaShard> ReadBozjaAethernetShards()
    {
        var shards = new List<BozjaShard>();

        (uint objId, uint placeName, ushort unlockIndex)[] shardData = [
            // bozja
            (2011160, 3529, ushort.MaxValue),
            (2011162, 3530, 1),
            (2011163, 3531, 2),
            (2011142, 3575, 3),

            // zad
            (2011572, 3664, ushort.MaxValue),
            (2011573, 3665, 5),
            (2011574, 3666, 6),
            (2011575, 3667, 7)
        ];

        foreach (var (objId, placeName, unlockIndex) in shardData)
        {
            if (!EObjs.TryGetValue(objId, out var eobj))
                continue;

            foreach (var location in eobj.Location)
                shards.Add(new BozjaShard(new TerritoryNode
                {
                    TerritoryId = location.TerritoryId,
                    Position = location.Position3D,
                    DistancedPosition = location.PositionInFront(3),
                    Type = NodeType.BozjaAethernet,
                    MetadataId = eobj.Id,
                }, placeName, unlockIndex));
        }

        return shards;
    }

    internal List<BozjaShard> BozjaAethernetShards { get; }

    private sealed class BozjaAethernetProvider(List<BozjaShard> shards) : IMovementProvider
    {
        public IEnumerable<TerritoryNode> GetAnchorNodes() => shards.Select(shard => shard.Node);
    }

    private void AddBozjaWarps()
    {
        if (!_entrances.TryGetValue(BozjaScript, out var entrance) ||
            entrance.Npcs.Find(npc => npc.Location.Count != 0) is not { } npc ||
            _gameData.GetExcelSheet<ContentFinderCondition>() is not { } duties)
            return;

        BozjaEntranceEventId = entrance.Talk.RowId;

        var warpNpc = WarpNpcs.GetValueOrDefault(npc.Id) ?? new WarpNPC(npc.Id, npc.Name);
        foreach (var source in npc.Location)
            if (warpNpc.Location.All(location => location.TerritoryId != source.TerritoryId))
                warpNpc.Location.Add(source);

        foreach (var duty in duties.Where(d => d.ContentType.RowId == ContentTypeSaveTheQueen))
        {
            var territory = duty.TerritoryType.RowId;
            if (BozjaAethernetShards.Find(shard => shard.Node.TerritoryId == territory) is not { } camp)
                continue;

            var warpId = BozjaWarpPrefix | territory;
            var arrival = camp.Node.DistancedPosition ?? camp.Node.Position;
            var warp = new Warp(warpId, GetTerritoryPlaceName(territory), string.Empty, 1, [duty.UnlockCriteria.RowId], 0, 0, 0, false)
            {
                DataId = npc.Id,
                PopRange = new PopRange(warpId) { Location = new Location(territory, arrival.X, arrival.Y, arrival.Z, 0) },
                WarpType = WarpType.ENpc,
            };
            foreach (var source in npc.Location)
                warp.Instances.Add(new WarpInstance(source, npc.Id, "npc"));
            Warps.Add(warpId, warp);
            warpNpc.Warps.Add(warp);
        }

        WarpNpcs[npc.Id] = warpNpc;
    }
}
