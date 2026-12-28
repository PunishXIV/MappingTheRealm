using System.Numerics;
using LgbFile = MappingTheRealm.WorldTravel.GameData.NavigationLgbFile;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal bool IsSummoningBell(uint objectId) =>
        _eobjSheet.TryGetRow(objectId, out var row) && row.Data.RowId == 0xB0220;

    private static float GateHeight(float center, float half, PopRange? arrival) =>
        arrival?.Location is { } location
            ? Math.Clamp(location.Position3D.Y, center - Math.Abs(half), center)
            : center;

    private void PopulateExitRanges(Territory territory, List<LgbFile?> plans)
    {
        foreach (LgbFile? plan in plans)
        {
            if (plan is null) continue;

            foreach (LayerCommon.Layer layer in plan.Layers)
            {
                foreach (LayerCommon.InstanceObject instanceObject in layer.InstanceObjects)
                {
                    if (instanceObject.AssetType != LayerEntryType.ExitRange) continue;

                    LayerCommon.ExitRangeInstanceObject exitObj = (LayerCommon.ExitRangeInstanceObject)instanceObject.Object;

                    if (!PopRanges.TryGetValue(exitObj.DestInstanceId, out PopRange? popRange))
                    {
                        Console.Error.WriteLine(
                            $"[MappingNavigator] No PopRange for ExitRange {instanceObject.InstanceId} in Territory {territory.Id} {territory.Name}");
                        popRange = new PopRange(0) { Location = new Location(0, 0f, 0f, 0f, 0) };
                    }

                    var arrival = PopRanges.GetValueOrDefault(exitObj.ReturnInstanceId);
                    var transform = instanceObject.Transform;
                    var tiltedLocalGate = popRange.Location?.TerritoryId == territory.Id &&
                        (transform.Rotation.X != 0 || transform.Rotation.Z != 0);
                    Territory.ExitRange exitRange = new(instanceObject.InstanceId)
                    {
                        Position = new Vector3(
                            (float)Math.Round(instanceObject.Transform.Translation.X, 3),
                            (float)Math.Round(tiltedLocalGate ? transform.Translation.Y :
                                GateHeight(transform.Translation.Y, transform.Scale.Y, arrival), 3),
                            (float)Math.Round(instanceObject.Transform.Translation.Z, 3)),
                        Scale = new Vector3(
                            (float)Math.Round(instanceObject.Transform.Scale.X, 3),
                            (float)Math.Round(instanceObject.Transform.Scale.Y, 3),
                            (float)Math.Round(instanceObject.Transform.Scale.Z, 3)),
                        PopRange = popRange,
                        Arrival = arrival
                    };

                    territory.ExitRanges.TryAdd(instanceObject.InstanceId, exitRange);
                    ExitRanges.TryAdd(instanceObject.InstanceId, exitRange);
                }
            }
        }
    }

    private void PopulateENPCs(TerritoryType territoryRow, List<LgbFile?> plans)
    {
        foreach (LgbFile? plan in plans)
        {
            if (plan is null) continue;

            foreach (LayerCommon.Layer layer in plan.Layers)
            {
                foreach (LayerCommon.InstanceObject instanceObject in layer.InstanceObjects)
                {
                    if (instanceObject.AssetType != LayerEntryType.EventNPC) continue;

                    LayerCommon.ENPCInstanceObject enpcObj = (LayerCommon.ENPCInstanceObject)instanceObject.Object;
                    if (!_enpcBaseSheet.TryGetRow(enpcObj.ParentData.ParentData.BaseId, out ENpcBase enpcRow))
                        continue;

                    float rotation = GetInGameRotation(
                        instanceObject.Transform.Rotation.X,
                        instanceObject.Transform.Rotation.Y,
                        instanceObject.Transform.Rotation.Z);

                    var loc = new Location(
                        territoryRow.RowId,
                        (float)Math.Round(instanceObject.Transform.Translation.X, 3),
                        (float)Math.Round(instanceObject.Transform.Translation.Y, 3),
                        (float)Math.Round(instanceObject.Transform.Translation.Z, 3),
                        rotation);

                    if (ENpcs.TryGetValue(enpcRow.RowId, out var enpc))
                    {
                        if (enpc.Location.Any(x => x.TerritoryId == loc.TerritoryId && x.X == loc.X && x.Y == loc.Y && x.Z == loc.Z))
                            continue;
                        enpc.Location.Add(loc);
                    }
                    else
                    {
                        string npcName = _enpcResidentSheet.TryGetRow(enpcRow.RowId, out ENpcResident resRow)
                            ? resRow.Singular.ExtractText()
                            : enpcRow.RowId.ToString();

                        enpc = new ENPC(enpcRow.RowId, npcName);
                        enpc.Location.Add(loc);
                        ENpcs.Add(enpcRow.RowId, enpc);
                    }

                    if (!enpcRow.ENpcData.Any(x => x.Is<ChocoboTaxiStand>())) continue;

                    enpc.NpcType = NPCType.Chocobo;

                    string porterName = _enpcResidentSheet.TryGetRow(enpcRow.RowId, out ENpcResident pResRow)
                        ? pResRow.Singular.ExtractText()
                        : enpcRow.RowId.ToString();

                    if (!ChocoboPorters.TryGetValue(enpcRow.RowId, out var porterNpc))
                    {
                        porterNpc = new ChocoboPorter(enpcRow.RowId, porterName);
                        ChocoboPorters.Add(enpcRow.RowId, porterNpc);
                    }
                    if (!porterNpc.Location.Any(x => x.X == loc.X && x.Y == loc.Y && x.Z == loc.Z))
                        porterNpc.Location.Add(loc);

                    foreach (var data in enpcRow.ENpcData)
                    {
                        if (!data.Is<ChocoboTaxiStand>()) continue;

                        var standRow = data.GetValueOrDefault<ChocoboTaxiStand>();
                        if (standRow == null) continue;

                        porterNpc.StandId = standRow.Value.RowId;
                        foreach (var target in standRow.Value.TargetLocations)
                        {
                            if (target.RowId == 0) continue;
                            for (var taxiRowId = target.RowId; _chocoboTaxiSheet.TryGetRow(taxiRowId, out var taxi); taxiRowId++)
                            {
                                if (!taxi.Location.IsValid) continue;
                                porterNpc.Routes.Add(new ChocoboTaxiRoute(
                                    target.RowId, taxi.Location.RowId, taxi.Fare, taxi.TimeRequired));
                                break;
                            }
                        }
                    }
                }
            }
        }
    }

    private void PopulateEOBJs(TerritoryType territoryRow, List<LgbFile?> plans)
    {
        foreach (LgbFile? plan in plans)
        {
            if (plan is null) continue;

            foreach (LayerCommon.Layer layer in plan.Layers)
            {
                foreach (LayerCommon.InstanceObject instanceObject in layer.InstanceObjects)
                {
                    if (instanceObject.AssetType != LayerEntryType.EventObject) continue;

                    LayerCommon.EventInstanceObject eObj = (LayerCommon.EventInstanceObject)instanceObject.Object;
                    if (!_eobjSheet.TryGetRow(eObj.ParentData.BaseId, out EObj eobjRow))
                        continue;

                    float rotation = GetInGameRotation(
                        instanceObject.Transform.Rotation.X,
                        instanceObject.Transform.Rotation.Y,
                        instanceObject.Transform.Rotation.Z);

                    var loc = new Location(
                        territoryRow.RowId,
                        (float)Math.Round(instanceObject.Transform.Translation.X, 3),
                        (float)Math.Round(instanceObject.Transform.Translation.Y, 3),
                        (float)Math.Round(instanceObject.Transform.Translation.Z, 3),
                        rotation);

                    if (EObjs.TryGetValue(eobjRow.RowId, out var eobj))
                    {
                        if (eobj.Location.Any(x => x.TerritoryId == loc.TerritoryId && x.X == loc.X && x.Y == loc.Y && x.Z == loc.Z))
                            continue;
                        eobj.Location.Add(loc);
                    }
                    else
                    {
                        string? objName = _eobjNameSheet.TryGetRow(eobjRow.RowId, out EObjName nameRow)
                            ? nameRow.Singular.ExtractText()
                            : null;

                        eobj = new EOBJ(eobjRow.RowId, objName);
                        eobj.Location.Add(loc);
                        EObjs.Add(eobjRow.RowId, eobj);
                    }
                }
            }
        }
    }

    private void CollectQuestLayerData(
        TerritoryType territoryRow,
        List<LgbFile?> plans,
        Dictionary<string, Dictionary<uint, (List<(uint baseId, Location loc)> eobjs, List<Location> popranges)>> questLayerData)
    {
        foreach (LgbFile? plan in plans)
        {
            if (plan is null) continue;

            foreach (LayerCommon.Layer layer in plan.Layers)
            {
                if (!layer.Name.StartsWith("QST_", StringComparison.Ordinal)) continue;

                var eobjs = new List<(uint, Location)>();
                var popranges = new List<Location>();

                foreach (LayerCommon.InstanceObject instanceObject in layer.InstanceObjects)
                {
                    float rotation = GetInGameRotation(
                        instanceObject.Transform.Rotation.X,
                        instanceObject.Transform.Rotation.Y,
                        instanceObject.Transform.Rotation.Z);

                    var loc = new Location(
                        territoryRow.RowId,
                        (float)Math.Round(instanceObject.Transform.Translation.X, 3),
                        (float)Math.Round(instanceObject.Transform.Translation.Y, 3),
                        (float)Math.Round(instanceObject.Transform.Translation.Z, 3),
                        rotation);

                    if (instanceObject.AssetType == LayerEntryType.EventObject)
                    {
                        uint baseId = ((LayerCommon.EventInstanceObject)instanceObject.Object).ParentData.BaseId;
                        eobjs.Add((baseId, loc));
                    }
                    else if (instanceObject.AssetType == LayerEntryType.PopRange)
                    {
                        popranges.Add(loc);
                    }
                }

                if (eobjs.Count == 0 && popranges.Count == 0) continue;

                if (!questLayerData.TryGetValue(layer.Name, out var territories))
                    questLayerData[layer.Name] = territories = new();

                if (!territories.TryGetValue(territoryRow.RowId, out var data))
                {
                    data = (new List<(uint, Location)>(), new List<Location>());
                    territories[territoryRow.RowId] = data;
                }

                data.eobjs.AddRange(eobjs);
                data.popranges.AddRange(popranges);
            }
        }
    }

    private void PopulatePortalObjs(
        Dictionary<string, Dictionary<uint, (List<(uint baseId, Location loc)> eobjs, List<Location> popranges)>> questLayerData)
    {
        var layerQuestCache = new Dictionary<string, uint>();

        foreach (var (layerName, territories) in questLayerData)
        {
            if (!layerQuestCache.TryGetValue(layerName, out uint layerQuestId))
            {
                string shortname = layerName["QST_".Length..];
                layerQuestId = 0;
                if (_questSheet != null)
                {
                    foreach (var row in _questSheet)
                    {
                        if (row.Id.ExtractText().Contains(shortname, StringComparison.OrdinalIgnoreCase))
                        {
                            layerQuestId = row.RowId;
                            break;
                        }
                    }
                }
                layerQuestCache[layerName] = layerQuestId;
            }

            if (layerQuestId == 0) continue;
            if (territories.Count < 2) continue;

            foreach (var (srcTerritoryId, srcData) in territories)
            {
                if (srcData.eobjs.Count == 0) continue;

                foreach (var (destTerritoryId, destData) in territories)
                {
                    if (destTerritoryId == srcTerritoryId) continue;
                    if (destData.popranges.Count == 0) continue;

                    foreach (var (baseId, loc) in srcData.eobjs)
                    {
                        if (!PortalObjs.TryGetValue(baseId, out var portal))
                        {
                            string? objName = _eobjNameSheet.TryGetRow(baseId, out EObjName nameRow)
                                ? nameRow.Singular.ExtractText()
                                : null;
                            PortalObjs[baseId] = portal = new PortalOBJ(baseId, objName);
                        }

                        portal.QuestId = layerQuestId;

                        if (!portal.Location.Any(l => l.X == loc.X && l.Y == loc.Y && l.Z == loc.Z))
                            portal.Location.Add(loc);

                        foreach (var destLoc in destData.popranges)
                        {
                            if (!portal.DestLocations.Any(l =>
                                l.TerritoryId == destLoc.TerritoryId &&
                                l.X == destLoc.X && l.Y == destLoc.Y && l.Z == destLoc.Z))
                                portal.DestLocations.Add(destLoc);
                        }
                    }
                }
            }
        }
    }

}
