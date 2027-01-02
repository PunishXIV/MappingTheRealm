using ContentFinderCondition = Lumina.Excel.Sheets.ContentFinderCondition;
using TerritoryAethernet = Lumina.Excel.Sheets.TerritoryAethernet;
using TerritoryAetheryteList = Lumina.Excel.Sheets.TerritoryAetheryteList;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private const uint OccultCrescentWarpPrefix = 0xFFF10000;

    internal static bool IsOccultCrescentWarp(uint id) => (id & 0xFFFF0000u) == OccultCrescentWarpPrefix;

    internal string OccultCrescentConfirmText { get; private set; } = string.Empty;
    internal uint OccultCrescentEntranceEventId { get; private set; }

    internal Location? OccultCrescentReturn { get; private set; }

    internal sealed record OccultShard(TerritoryNode Node, uint PlaceNameId, ushort UnlockIndex) : InstanceShard(Node, PlaceNameId)
    {
        internal override string MetadataType => "occult";
        internal override bool IsAttuned(RuntimeQueryContext runtime) =>
            runtime.CurrentTerritory == Node.TerritoryId &&
            runtime.OccultAethernetAttunements is { } mask &&
            (UnlockIndex == ushort.MaxValue || (UnlockIndex < 24 && (mask & (1u << UnlockIndex)) != 0));
    }

    private List<OccultShard> ReadOccultAethernetShards()
    {
        var shards = new List<OccultShard>();
        var territories = _gameData.GetExcelSheet<TerritoryAethernet>();
        var lists = _gameData.GetSubrowExcelSheet<TerritoryAetheryteList>();
        if (territories is null || lists is null)
            return shards;

        foreach (var group in territories)
        {
            var territory = group.TerritoryType.RowId;
            if (!TerritoryAccess.IsOccultCrescentTerritory(territory) || !lists.TryGetRow(group.RowId, out var entries))
                continue;

            foreach (var entry in entries)
            {
                if (entry.PlaceName.RowId == 0 || !EObjs.TryGetValue(entry.AetheryteObject.RowId, out var eobj))
                    continue;
                foreach (var location in eobj.Location.Where(location => location.TerritoryId == territory))
                    shards.Add(new OccultShard(new TerritoryNode
                    {
                        TerritoryId = territory,
                        Position = location.Position3D,
                        DistancedPosition = location.PositionInFront(3f),
                        Type = NodeType.OccultAethernet,
                        MetadataId = eobj.Id,
                    }, entry.PlaceName.RowId, entry.UnlockIndex));
            }
        }
        return shards;
    }

    internal List<OccultShard> OccultAethernetShards { get; }

    private sealed class OccultAethernetProvider(List<OccultShard> shards) : IMovementProvider
    {
        public IEnumerable<TerritoryNode> GetAnchorNodes() => shards.Select(shard => shard.Node);
    }

    private void NormalizeAethernetArrivalTerritories()
    {
        foreach (var aetheryte in Aetherytes.Values)
        {
            var arrival = aetheryte.PopRange?.Location;
            if (!aetheryte.TargetOnly || arrival is null || aetheryte.Location.TerritoryId == 0 ||
                arrival.TerritoryId == aetheryte.Location.TerritoryId)
                continue;

            if (Territories.TryGetValue(aetheryte.Location.TerritoryId, out var named) &&
                Territories.TryGetValue(arrival.TerritoryId, out var copy) && named.Bg == copy.Bg)
                TerritoryAccess.AddCopy(copy.Id, named.Id);

            aetheryte.PopRange = new PopRange(aetheryte.PopRange!.Id)
            {
                Location = new Location(
                    aetheryte.Location.TerritoryId,
                    arrival.X, arrival.Y, arrival.Z, arrival.Rotation),
            };
        }
    }

    private void AddOccultCrescentWarps()
    {
        if (!_entrances.TryGetValue(OccultCrescentScript, out var entrance) ||
            entrance.Npcs.Find(npc => npc.Location.Count != 0) is not { } npc ||
            _gameData.GetExcelSheet<ContentFinderCondition>() is not { } duties)
            return;

        OccultCrescentConfirmText = ReadMenuText(OccultCrescentScript, 9);
        OccultCrescentEntranceEventId = entrance.Talk.RowId;
        OccultCrescentReturn = npc.Location.Find(location => TerritoryAccess.LiveCopy(location.TerritoryId) == location.TerritoryId);

        var warpNpc = WarpNpcs.GetValueOrDefault(npc.Id) ?? new WarpNPC(npc.Id, npc.Name);
        foreach (var source in npc.Location)
            if (warpNpc.Location.All(location => location.TerritoryId != source.TerritoryId))
                warpNpc.Location.Add(source);

        foreach (var entry in entrance.Talk.Script)
        {
            if (!entry.ScriptInstruction.ExtractText().StartsWith("CONTENT", StringComparison.Ordinal) ||
                !duties.TryGetRow(entry.ScriptArg, out var duty) || !duty.TerritoryType.IsValid ||
                duty.TerritoryType.Value.ContentFinderCondition.RowId != duty.RowId)
                continue;

            var territory = duty.TerritoryType.RowId;
            if (OccultAethernetShards.Find(shard => shard.Node.TerritoryId == territory) is not { } camp)
                continue;

            var warpId = OccultCrescentWarpPrefix | territory;
            var arrival = camp.Node.DistancedPosition ?? camp.Node.Position;
            var warp = new Warp(warpId, GetTerritoryPlaceName(territory), string.Empty, 1, [duty.UnlockCriteria.RowId], 0, 0, 0, false)
            {
                DataId = npc.Id,
                MenuTitle = duty.Name.ExtractText(),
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
