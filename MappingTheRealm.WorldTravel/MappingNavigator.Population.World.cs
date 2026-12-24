using LgbFile = MappingTheRealm.WorldTravel.GameData.NavigationLgbFile;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Models;
using Aetheryte = MappingTheRealm.WorldTravel.Models.Aetheryte;
using AetheryteSheet = Lumina.Excel.Sheets.Aetheryte;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private void PopulateEverything()
    {
        TerritoryType[] territories = _territorySheet
            .Where(x => !x.Name.ExtractText().EndsWith("_test", StringComparison.Ordinal)).ToArray();
        TerritoryType[] overWorldTerritories = territories.Where(x => x.IsInUse).ToArray();

        var questLayerData = new Dictionary<string, Dictionary<uint,
            (List<(uint baseId, Location loc)> eobjs, List<Location> popranges)>>();

        foreach (TerritoryType territoryRow in territories)
        {
            string bg = territoryRow.Bg.ExtractText();
            LgbFile? planner = GetLgbFileFromBg(bg, "planner");
            LgbFile? planmap = GetLgbFileFromBg(bg, "planmap");
            LgbFile? planevent = GetLgbFileFromBg(bg, "planevent");
            LgbFile? planlive = GetLgbFileFromBg(bg, "planlive");

            PopulatePopRanges(territoryRow, [planner, planmap, planevent, planlive]);
            PopulateENPCs(territoryRow, [planner, planmap, planevent, planlive]);
            PopulateEOBJs(territoryRow, [planner, planmap, planevent, planlive]);
            CollectQuestLayerData(territoryRow, [planevent], questLayerData);
        }

        PopulatePortalObjs(questLayerData);

        PopulateWarpsFromSheets();
        PopulateAetherytesFromSheets();
        PopulateWksAetherytesFromSheets();

        foreach (TerritoryType territoryRow in overWorldTerritories)
        {
            string bg = territoryRow.Bg.ExtractText();
            Territory territory = new(
                territoryRow.RowId,
                territoryRow.PlaceName.Value.Name.ExtractText(),
                territoryRow.PlaceName.Value.Name.ExtractText(),
                territoryRow.Mount,
                bg,
                territoryRow.ExVersion.RowId,
                territoryRow.AetherCurrentCompFlgSet.RowId,
                territoryRow.MountSpeed.RowId == 0
                    ? 0
                    : territoryRow.MountSpeed.Value.Quest.RowId,
                territoryRow.MountSpeed.RowId == 0
                    ? 0
                    : territoryRow.MountSpeed.Value.Unknown0);

            LgbFile? planner = GetLgbFileFromBg(bg, "planner");
            LgbFile? planmap = GetLgbFileFromBg(bg, "planmap");
            LgbFile? planevent = GetLgbFileFromBg(bg, "planevent");

            PopulateAetherytesFromFiles(territoryRow, [planmap]);
            PopulateHousingAethernet(territoryRow, [planmap]);
            territory.Aetherytes = Aetherytes.Select(x => x.Value)
                                             .Where(x => x.Location.TerritoryId == territory.Id)
                                             .ToArray();

            PopulateWarpsFromFiles(territoryRow, [planmap, planevent, planner]);
            territory.Warps = Warps.Select(x => x.Value)
                                   .Where(x => x.Instances.Count > 0 && x.Instances[0].Location.TerritoryId == territory.Id)
                                   .ToArray();

            PopulateExitRanges(territory, [planmap, planevent, planner]);
            Territories.Add(territory.Id, territory);
        }

        DetectAndApplyMutexWarpGroups();
        BuildMendersCache();
    }

    private void PopulatePopRanges(TerritoryType territoryRow, List<LgbFile?> plans)
    {
        foreach (LgbFile? plan in plans)
        {
            if (plan is null) continue;

            foreach (LayerCommon.Layer lgbLayer in plan.Layers)
            {
                foreach (LayerCommon.InstanceObject instanceObject in lgbLayer.InstanceObjects)
                {
                    if (instanceObject.AssetType != LayerEntryType.PopRange) continue;

                    if (!PopRanges.TryGetValue(instanceObject.InstanceId, out PopRange? popRange))
                    {
                        popRange = new PopRange(instanceObject.InstanceId)
                        {
                            Location = new Location(
                                territoryRow.RowId,
                                (float)Math.Round(instanceObject.Transform.Translation.X, 3),
                                (float)Math.Round(instanceObject.Transform.Translation.Y, 3),
                                (float)Math.Round(instanceObject.Transform.Translation.Z, 3), 0)
                        };
                        PopRanges.Add(instanceObject.InstanceId, popRange);
                    }
                    else
                    {
                        var location = popRange.Location ??= new Location(territoryRow.RowId);
                        location.X = (float)Math.Round(instanceObject.Transform.Translation.X, 3);
                        location.Y = (float)Math.Round(instanceObject.Transform.Translation.Y, 3);
                        location.Z = (float)Math.Round(instanceObject.Transform.Translation.Z, 3);
                    }
                }
            }
        }
    }

    private void PopulateAetherytesFromSheets()
    {
        foreach (var aetheryteRow in _aetheryteSheet.Where(x => x.Level[0].IsValid))
        {
            if (!PopRanges.TryGetValue(aetheryteRow.Level[0].RowId, out PopRange? popRange))
            {
                popRange = new PopRange(aetheryteRow.Level[0].RowId)
                {
                    Location = new Location(
                        aetheryteRow.Level[0].Value.Territory.Value.RowId,
                        (float)Math.Round(aetheryteRow.Level[0].Value.X, 3),
                        (float)Math.Round(aetheryteRow.Level[0].Value.Y, 3),
                        (float)Math.Round(aetheryteRow.Level[0].Value.Z, 3), 0)
                };
                PopRanges.Add(popRange.Id, popRange);
            }
            else
            {
                popRange.Location ??= new Location(
                    aetheryteRow.Level[0].Value.Territory.Value.RowId,
                    (float)Math.Round(aetheryteRow.Level[0].Value.X, 3),
                    (float)Math.Round(aetheryteRow.Level[0].Value.Y, 3),
                    (float)Math.Round(aetheryteRow.Level[0].Value.Z, 3), 0);
            }

            string name = !string.IsNullOrEmpty(aetheryteRow.PlaceName.Value.Name.ExtractText())
                ? aetheryteRow.PlaceName.Value.Name.ExtractText()
                : aetheryteRow.AethernetName.Value.Name.ExtractText();

            Aetherytes.TryAdd(aetheryteRow.RowId, new Aetheryte(
                aetheryteRow.RowId, 0, name, 0,
                aetheryteRow.AethernetGroup, aetheryteRow.Territory.RowId,
                0, 0, 0,
                popRange,
                aetheryteRow.IsAetheryte,
                true));
        }
    }

    private void PopulateAetherytesFromFiles(TerritoryType territoryRow, List<LgbFile?> plans)
    {
        foreach (LgbFile? plan in plans)
        {
            if (plan is null) continue;

            foreach (AetheryteSheet aetheryte in _aetheryteSheet.Where(x => x.Territory.RowId == territoryRow.RowId))
            {
                foreach (LayerCommon.Layer layer in plan.Layers)
                {
                    foreach (LayerCommon.InstanceObject instanceObject in layer.InstanceObjects)
                    {
                        if (instanceObject.AssetType != LayerEntryType.Aetheryte) continue;

                        if (((LayerCommon.AetheryteInstanceObject)instanceObject.Object).ParentData.BaseId != aetheryte.RowId)
                            continue;

                        if (!PopRanges.TryGetValue(aetheryte.Level[0].RowId, out PopRange? popRange))
                            break;

                        string name = !string.IsNullOrEmpty(aetheryte.PlaceName.Value.Name.ExtractText())
                            ? aetheryte.PlaceName.Value.Name.ExtractText()
                            : aetheryte.AethernetName.Value.Name.ExtractText();

                        Aetherytes.TryAdd(aetheryte.RowId, new Aetheryte(
                            aetheryte.RowId,
                            instanceObject.InstanceId,
                            name, 0,
                            aetheryte.AethernetGroup, aetheryte.Territory.RowId,
                            instanceObject.Transform.Translation.X,
                            instanceObject.Transform.Translation.Y,
                            instanceObject.Transform.Translation.Z,
                            popRange,
                            aetheryte.IsAetheryte));

                        break;
                    }
                }
            }
        }
    }

    private void PopulateHousingAethernet(TerritoryType territoryRow, List<LgbFile?> plans)
    {
        var housingRows = _housingAethernetSheet
            .Where(x => x.TerritoryType.RowId == territoryRow.RowId)
            .OrderBy(x => x.Order)
            .ToArray();

        foreach (LgbFile? plan in plans)
        {
            if (plan is null) continue;

            for (var teleportIndex = 0; teleportIndex < housingRows.Length; teleportIndex++)
            {
                HousingAethernet aetheryte = housingRows[teleportIndex];
                foreach (LayerCommon.Layer layer in plan.Layers)
                {
                    foreach (LayerCommon.InstanceObject instanceObject in layer.InstanceObjects)
                    {
                        if (instanceObject.AssetType != LayerEntryType.EventObject) continue;

                        if (!_eobjSheet.TryGetRow(((LayerCommon.EventInstanceObject)instanceObject.Object).ParentData.BaseId, out EObj eObj))
                            continue;

                        if (eObj.Data.RowId != aetheryte.RowId) continue;

                        LayerCommon.InstanceObject popRangeObj = layer.InstanceObjects.FirstOrDefault(
                            x => x.AssetType == LayerEntryType.PopRange && x.InstanceId == aetheryte.Level.RowId);

                        if (!PopRanges.TryGetValue(popRangeObj.InstanceId, out PopRange? popRange)) break;

                        string name = !string.IsNullOrEmpty(aetheryte.PlaceName.Value.Name.ExtractText())
                            ? aetheryte.PlaceName.Value.Name.ExtractText()
                            : string.Empty;

                        Aetherytes.TryAdd(aetheryte.RowId, new Aetheryte(
                            aetheryte.RowId,
                            eObj.RowId,
                            name, checked((byte)teleportIndex),
                            aetheryte.TerritoryType.RowId, aetheryte.TerritoryType.RowId,
                            instanceObject.Transform.Translation.X,
                            instanceObject.Transform.Translation.Y,
                            instanceObject.Transform.Translation.Z,
                            popRange,
                            false));

                        break;
                    }
                }
            }
        }
    }

}
