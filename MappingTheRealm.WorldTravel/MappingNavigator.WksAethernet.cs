using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private void PopulateWksAetherytesFromSheets()
    {
        var aetheryteSheet = _gameData.GetExcelSheet<WKSAetheryte>();
        var listSheet = _gameData.GetSubrowExcelSheet<WKSAetheryteList>();
        var objectGroupSheet = _gameData.GetSubrowExcelSheet<WKSAetheryteObjectGroup>();
        var territorySheet = _gameData.GetExcelSheet<WKSTerritoryInfo>();
        if (aetheryteSheet is null || listSheet is null || objectGroupSheet is null || territorySheet is null)
            return;

        var lists = new Dictionary<uint, List<WKSAetheryteList>>();
        foreach (var rows in listSheet)
        foreach (var row in rows)
        {
            if (!lists.TryGetValue(row.RowId, out var list))
                lists.Add(row.RowId, list = []);
            list.Add(row);
        }

        var objectGroups = new Dictionary<uint, List<WKSAetheryteObjectGroup>>();
        foreach (var rows in objectGroupSheet)
        foreach (var row in rows)
        {
            if (!objectGroups.TryGetValue(row.RowId, out var group))
                objectGroups.Add(row.RowId, group = []);
            group.Add(row);
        }

        foreach (var territoryInfo in territorySheet)
        {
            var territoryId = territoryInfo.TerritoryType.RowId;
            if (territoryId == 0 || !lists.TryGetValue(territoryInfo.Unknown4, out var destinations))
                continue;

            foreach (var destination in destinations)
            {
                if (!aetheryteSheet.TryGetRow(destination.Aetheryte.RowId, out var row) || row.Name.RowId == 0)
                    continue;

                var aetheryte = new WksAetheryte(
                    row.RowId,
                    row.Name.Value.Name.ExtractText(),
                    territoryId,
                    checked((byte)destination.SubrowId));
                if (!objectGroups.TryGetValue(row.ObjectGroup.RowId, out var variants))
                    continue;

                foreach (var variant in variants)
                {
                    if (variant.Unknown0 == 0 || !EObjs.TryGetValue(variant.Unknown0, out var eobj))
                        continue;
                    foreach (var location in eobj.Location)
                    {
                        if (location.TerritoryId != territoryId)
                            continue;
                        aetheryte.Instances.Add(new WksAetheryteInstance(
                            variant.Unknown0,
                            new Location(location.TerritoryId, location.X, location.Y, location.Z, location.Rotation),
                            checked((byte)variant.Unknown1),
                            checked((byte)variant.Unknown2)));
                    }
                }

                if (aetheryte.Instances.Count > 0)
                    WksAetherytes.Add(aetheryte.Id, aetheryte);
            }
        }
    }
}
