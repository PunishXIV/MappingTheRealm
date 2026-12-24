using Lumina.Excel.Sheets;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal Dictionary<uint, int> BuildTravelShopMasks(IEnumerable<uint> npcIds)
    {
        var masks = new Dictionary<uint, int>();
        var fateSheet = _gameData.GetExcelSheet<FateShop>();
        var preHandlers = _gameData.GetExcelSheet<PreHandler>();
        var topics = _gameData.GetExcelSheet<TopicSelect>();
        var talks = _gameData.GetExcelSheet<CustomTalk>();
        var gil = _gameData.GetExcelSheet<GilShop>();
        var special = _gameData.GetExcelSheet<SpecialShop>();
        var inclusion = _gameData.GetExcelSheet<InclusionShop>();
        var gc = _gameData.GetExcelSheet<GCShop>();
        var fcc = _gameData.GetExcelSheet<FccShop>();
        var collectables = _gameData.GetExcelSheet<CollectablesShop>();
        var disposal = _gameData.GetExcelSheet<DisposalShop>();
        var fitting = _gameData.GetExcelSheet<FittingShop>();
        var lottery = _gameData.GetExcelSheet<LotteryExchangeShop>();

        foreach (var id in npcIds.Distinct())
        {
            if (!_enpcBaseSheet.TryGetRow(id, out var npc)) continue;
            var mask = 0;
            if (fateSheet is not null && fateSheet.TryGetRow(id, out var fate) &&
                fate.SpecialShop.Any(shop => shop.IsValid)) mask |= 1 << 6;

            var pending = new Queue<uint>(npc.ENpcData.Select(data => data.RowId).Where(rowId => rowId != 0));
            var visited = new HashSet<uint>();
            while (pending.Count > 0)
            {
                var handler = pending.Dequeue();
                if (!visited.Add(handler)) continue;
                if (gil?.HasRow(handler) == true) mask |= 1 << 1;
                if (special?.HasRow(handler) == true) mask |= 1 << 2;
                if (inclusion?.HasRow(handler) == true) mask |= 1 << 3;
                if (gc?.HasRow(handler) == true) mask |= 1 << 4;
                if (fcc?.HasRow(handler) == true) mask |= 1 << 5;
                if (collectables?.HasRow(handler) == true) mask |= 1 << 7;
                if (disposal?.HasRow(handler) == true) mask |= 1 << 8;
                if (fitting?.HasRow(handler) == true) mask |= 1 << 9;
                if (lottery?.HasRow(handler) == true) mask |= 1 << 10;

                if (preHandlers is not null && preHandlers.TryGetRow(handler, out var pre) && pre.Target.RowId != 0)
                    pending.Enqueue(pre.Target.RowId);
                if (topics is not null && topics.TryGetRow(handler, out var topic))
                    foreach (var shop in topic.Shop)
                        if (shop.RowId != 0) pending.Enqueue(shop.RowId);
                if (talks is not null && talks.TryGetRow(handler, out var talk))
                    foreach (var script in talk.Script)
                    {
                        if (special?.HasRow(script.ScriptArg) == true) pending.Enqueue(script.ScriptArg);
                        if (script.ScriptArg == id && script.ScriptInstruction.ExtractText()
                                .StartsWith("FATESHOP_ENPCID", StringComparison.Ordinal)) mask |= 1 << 6;
                    }
            }
            if (mask != 0) masks[id] = mask;
        }
        return masks;
    }
}
