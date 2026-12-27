using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using ContentFinderCondition = Lumina.Excel.Sheets.ContentFinderCondition;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private const uint BozjaWarpPrefix = 0xFFF20000;

    internal static bool IsBozjaWarp(uint id) => (id & 0xFFFF0000u) == BozjaWarpPrefix;
    internal uint BozjaEntranceEventId { get; private set; }

    private static readonly uint[] BozjaZones = [735, 778];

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

        foreach (var dutyId in BozjaZones)
        {
            if (!duties.TryGetRow(dutyId, out var duty))
                continue;

            var territory = duty.TerritoryType.RowId;

            var warpId = BozjaWarpPrefix | territory;

            // TODO: no hardcode
            var bozjaCamp = new System.Numerics.Vector3(-201.94f, 5.027f, 846.96f);
            var warp = new Warp(warpId, GetTerritoryPlaceName(territory), string.Empty, 1, [duty.UnlockCriteria.RowId], 0, 0, 0, false)
            {
                DataId = npc.Id,
                PopRange = new PopRange(warpId) { Location = new Location(territory, bozjaCamp.X, bozjaCamp.Y, bozjaCamp.Z, 0) },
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
