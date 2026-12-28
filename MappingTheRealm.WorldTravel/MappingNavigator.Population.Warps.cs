using System.Numerics;
using LgbFile = MappingTheRealm.WorldTravel.GameData.NavigationLgbFile;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.GameData;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;
using Warp = MappingTheRealm.WorldTravel.Models.Warp;
using WarpSheet = Lumina.Excel.Sheets.Warp;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal const uint IslandSanctuaryWarpId = 0xFFF00004;

    private void AddIslandSanctuaryWarp()
    {
        const uint islandSanctuaryUse = 49;

        if (_territorySheet.FirstOrDefault(row => row.TerritoryIntendedUse.RowId == islandSanctuaryUse) is not { RowId: > 0 and var island } ||
            !_entrances.TryGetValue(IslandSanctuaryScript, out var entrance) || entrance.Npcs is not [var ferryman, ..] ||
            ferryman.Location.Find(location => !_restrictedTerritories.Contains(location.TerritoryId)) is not { } dock)
            return;

        var (quest, arrival) = _enpcBaseSheet.GetRow(ferryman.Id).ENpcData.Where(data => data.Is<Quest>())
            .SelectMany(data => _questSheet!.GetRow(data.RowId).QuestParams
                .Where(param => param.ScriptInstruction.ExtractText().StartsWith("ACTOR", StringComparison.Ordinal))
                .Select(param => (data.RowId, ENpcs.GetValueOrDefault(param.ScriptArg)?.Location.Find(location => location.TerritoryId == island))))
            .FirstOrDefault(found => found.Item2 is not null);
        if (arrival is null) return;

        var option = ReadMenuText(IslandSanctuaryScript, 7);
        var confirmation = ReadMenuText(IslandSanctuaryScript, 4);
        if (option.Length == 0 || confirmation.Length == 0) return;

        var warp = new Warp(IslandSanctuaryWarpId, option, confirmation, 1, [quest], 0, 0, 0, false)
        {
            AvailabilityCheck = () => GlobalState.Current is not { } state ||
                state.CompletedQuestIds.Contains(quest) || state.ActiveQuestSequences.GetValueOrDefault(quest) == 255,
            DataId = ferryman.Id,
            PopRange = new PopRange(IslandSanctuaryWarpId) { Location = arrival },
            WarpType = WarpType.ENpc,
        };
        warp.Instances.Add(new WarpInstance(dock, ferryman.Id, "npc"));
        Warps.Add(warp.Id, warp);

        var owner = WarpNpcs.GetValueOrDefault(ferryman.Id) ?? new WarpNPC(ferryman.Id, ferryman.Name);
        if (!owner.Location.Contains(dock)) owner.Location.Add(dock);
        owner.Warps.Add(warp);
        WarpNpcs[ferryman.Id] = owner;
    }

    private void NormalizeWarpArrivalTerritories()
    {
        foreach (var warp in Warps.Values)
        {
            if (warp.Instances.Count == 0 ||
                warp.PopRange is not { Location: { } arrival } popRange ||
                !_warpSheet.TryGetRow(warp.Id, out var row) || row.PopRange.RowId != popRange.Id ||
                row.WarpLogic.RowId != 1 || row.ConfirmEvent.RowId != 0)
                continue;

            var destination = row.TerritoryType.RowId;
            if (destination == 0 || TerritoryAccess.AreEquivalent(destination, arrival.TerritoryId) ||
                !Territories.TryGetValue(destination, out var declaredTerritory) ||
                !Territories.TryGetValue(arrival.TerritoryId, out var indexedTerritory) ||
                !_territorySheet.TryGetRow(arrival.TerritoryId, out var indexedRow) ||
                !row.TerritoryType.IsValid || row.TerritoryType.Value.Map.RowId == 0 ||
                _restrictedTerritories.Contains(destination) ||
                string.IsNullOrEmpty(declaredTerritory.Bg) || declaredTerritory.Bg != indexedTerritory.Bg)
                continue;

            var declaredRow = row.TerritoryType.Value;
            var directEventWarp = declaredRow.TerritoryIntendedUse.RowId is 15 or 32 &&
                                  indexedRow.ContentFinderCondition.RowId != 0 &&
                                  (row.ConditionSuccessEvent.RowId == 0 && warp.WarpType == WarpType.EObj ||
                                   warp.WarpType == WarpType.ENpc && row.ConditionSuccessEvent.IsValid);
            if (!directEventWarp && declaredRow.PlaceName.RowId != indexedRow.PlaceName.RowId)
                continue;

            var eventVariant = directEventWarp || (declaredRow.TerritoryIntendedUse.RowId == 15 &&
                               indexedRow.ContentFinderCondition.RowId != 0 &&
                               (indexedRow.TerritoryIntendedUse.RowId == 17 ||
                                warp.Instances.Any(instance => instance.Location.TerritoryId == arrival.TerritoryId)));
            var questInstance = declaredRow.TerritoryIntendedUse.RowId == 7 &&
                                indexedRow.TerritoryIntendedUse.RowId == 7;
            if (row.ConditionSuccessEvent.RowId != 0 && !questInstance && !directEventWarp)
                continue;
            if (!eventVariant && (_restrictedTerritories.Contains(arrival.TerritoryId) ||
                                  (!questInstance && declaredRow.Map.RowId != indexedRow.Map.RowId)))
                continue;

            warp.PopRange = new PopRange(popRange.Id)
            {
                Location = new Location(destination, arrival.X, arrival.Y, arrival.Z, arrival.Rotation),
            };

            if (!eventVariant) continue;
            for (var index = warp.Instances.Count - 1; index >= 0; index--)
            {
                var instance = warp.Instances[index];
                if (instance.Location.TerritoryId != arrival.TerritoryId)
                    continue;
                var placements = instance.OwnerType == "obj" ? EObjs.GetValueOrDefault(instance.OwnerId)?.Location
                    : ENpcs.GetValueOrDefault(instance.OwnerId)?.Location;
                var source = placements?.FirstOrDefault(location => location.TerritoryId == destination &&
                    Vector3.DistanceSquared(location.Position3D, instance.Location.Position3D) < 0.25f);
                if (source is null)
                    continue;
                if (warp.Instances.Any(existing => existing.OwnerId == instance.OwnerId &&
                    existing.Location.TerritoryId == destination && existing.Location.Position3D == source.Position3D))
                    warp.Instances.RemoveAt(index);
                else
                    warp.Instances[index] = instance with { Location = source };
            }
        }
    }

    private void AddSharedEventWarpSources()
    {
        foreach (var warp in Warps.Values)
        {
            if (warp.WarpType != WarpType.EObj ||
                warp.PopRange is not { Location: { } arrival } popRange || _restrictedTerritories.Contains(arrival.TerritoryId) ||
                !_warpSheet.TryGetRow(warp.Id, out var row) || row.TerritoryType.RowId != arrival.TerritoryId ||
                row.PopRange.RowId != popRange.Id ||
                row.WarpLogic.RowId != 1 || row.ConditionSuccessEvent.RowId != 0 || row.ConfirmEvent.RowId != 0)
                continue;

            var count = warp.Instances.Count;
            for (var index = 0; index < count; index++)
            {
                var instance = warp.Instances[index];
                if (instance.OwnerType != "obj" ||
                    !_territorySheet.TryGetRow(instance.Location.TerritoryId, out var duty) ||
                    duty.ContentFinderCondition.RowId == 0 ||
                    !Territories.TryGetValue(duty.RowId, out var dutyTerritory) ||
                    string.IsNullOrEmpty(dutyTerritory.Bg) || !EObjs.TryGetValue(instance.OwnerId, out var owner))
                    continue;

                foreach (var source in owner.Location)
                {
                    if (!_territorySheet.TryGetRow(source.TerritoryId, out var variant) ||
                        variant.TerritoryIntendedUse.RowId is not (15 or 32) ||
                        _restrictedTerritories.Contains(source.TerritoryId) ||
                        !Territories.TryGetValue(source.TerritoryId, out var eventTerritory) ||
                        eventTerritory.Bg != dutyTerritory.Bg ||
                        Vector3.DistanceSquared(source.Position3D, instance.Location.Position3D) >= 0.25f ||
                        warp.Instances.Any(existing => existing.OwnerId == instance.OwnerId &&
                            existing.Location.TerritoryId == source.TerritoryId && existing.Location.Position3D == source.Position3D))
                        continue;

                    warp.Instances.Add(instance with { Location = source });
                }
            }
        }
    }

    private void PopulateWarpsFromSheets()
    {
        foreach (WarpSheet warpRow in _warpSheet)
        {
            if (!PopRanges.TryGetValue(warpRow.PopRange.RowId, out PopRange? popRange))
            {
                if (warpRow.PopRange.IsValid)
                {
                    popRange = new PopRange(warpRow.PopRange.RowId)
                    {
                        Location = new Location(
                            warpRow.PopRange.Value.Territory.Value.RowId,
                            (float)Math.Round(warpRow.PopRange.Value.X, 3),
                            (float)Math.Round(warpRow.PopRange.Value.Y, 3),
                            (float)Math.Round(warpRow.PopRange.Value.Z, 3), 0)
                    };
                    PopRanges.Add(popRange.Id, popRange);
                }
            }
            else
            {
                if (warpRow.PopRange.IsValid)
                {
                    popRange.Location ??= new Location(
                        warpRow.PopRange.Value.Territory.Value.RowId,
                        (float)Math.Round(warpRow.PopRange.Value.X, 3),
                        (float)Math.Round(warpRow.PopRange.Value.Y, 3),
                        (float)Math.Round(warpRow.PopRange.Value.Z, 3), 0);
                }
            }

            bool destInn = IsInnWarpLogic(warpRow.WarpLogic.RowId);
            uint warpLogicRowId = warpRow.WarpLogic.IsValid ? warpRow.WarpLogic.Value.RowId : 0;

            var (name, question, completeParam, requiredQuests, minLevel, gilCost) = ExtractWarpData(warpRow);

            Warp warp = new(warpRow.RowId, name, question, completeParam, requiredQuests, minLevel, gilCost, warpLogicRowId, destInn)
            {
                DataId = warpRow.RowId,
                PopRange = popRange,
                WarpType = WarpType.Unknown
            };
            Warps.TryAdd(warp.Id, warp);
        }
    }

    private (string name, string question, uint completeParam, uint[] requiredQuests, uint minLevel, ushort gilCost)
        ExtractWarpData(WarpSheet warpRow)
    {
        string name = warpRow.Name.ExtractText();
        string question = warpRow.Question.ExtractText();

        if (!warpRow.WarpCondition.IsValid)
            return (name, question, 0, [], 0, 0);

        var cond = warpRow.WarpCondition.Value;
        uint completeParam = cond.CompleteParam;
        uint minLevel = cond.ClassLevel;
        ushort gilCost = cond.Gil;
        uint[] requiredQuests =
        [
            cond.RequiredQuest1.IsValid ? cond.RequiredQuest1.RowId : 0,
            cond.RequiredQuest2.IsValid ? cond.RequiredQuest2.RowId : 0,
            cond.RequiredQuest3.IsValid ? cond.RequiredQuest3.RowId : 0,
            cond.RequiredQuest4.IsValid ? cond.RequiredQuest4.RowId : 0,
        ];

        return (name, question, completeParam, requiredQuests, minLevel, gilCost);
    }

    private void PopulateWarpsFromFiles(TerritoryType territoryRow, List<LgbFile?> plans)
    {
        var sets = _gameData.GetFile($"bg/{territoryRow.Bg.ExtractText()}.lvb") is { } map ? LayerSets.Read(map.Data) : [];
        foreach (LgbFile? plan in plans)
        {
            if (plan is null) continue;

            foreach (LayerCommon.Layer lgbLayer in plan.Layers)
            {
                if (LayerSets.BelongsElsewhere(plan.SetsOf(lgbLayer), sets, territoryRow.RowId)) continue;
                foreach (LayerCommon.InstanceObject instanceObject in lgbLayer.InstanceObjects)
                {
                    if (instanceObject.AssetType == LayerEntryType.EventObject)
                    {
                        if (!_eobjSheet.TryGetRow(((LayerCommon.EventInstanceObject)instanceObject.Object).ParentData.BaseId, out EObj eObjRow))
                            continue;

                        if (eObjRow.Data.RowId == 0) continue;

                        var instanceLocation = new Location(
                            territoryRow.RowId,
                            (float)Math.Round(instanceObject.Transform.Translation.X, 3),
                            (float)Math.Round(instanceObject.Transform.Translation.Y, 3),
                            (float)Math.Round(instanceObject.Transform.Translation.Z, 3), 0);

                        if (eObjRow.Data.RowId / 10000 == 85)
                        {
                            if (!_gameData.GetExcelSheet<ArrayEventHandler>()!.TryGetRow(eObjRow.Data.RowId, out ArrayEventHandler aehRow))
                                continue;

                            foreach (RowRef data in aehRow.Data)
                            {
                                if (!data.Is<WarpSheet>()) continue;

                                Warp warp = GetOrCreateEobjWarp(data.RowId, eObjRow.RowId, instanceLocation);

                                if (warp.Instances.All(i => i.OwnerId != eObjRow.RowId))
                                    warp.Instances.Add(new WarpInstance(instanceLocation, eObjRow.RowId, "obj", lgbLayer.FestivalID, lgbLayer.FestivalPhaseID));

                                warp.WarpType = WarpType.EObj;
                                UpsertWarpObj(eObjRow, instanceLocation, warp);
                            }
                        }
                        else if (eObjRow.Data.RowId / 1000 == 131)
                        {
                            Warp warp = GetOrCreateEobjWarp(eObjRow.Data.RowId, eObjRow.RowId, instanceLocation);

                            if (warp.Instances.All(i => i.OwnerId != eObjRow.RowId))
                                warp.Instances.Add(new WarpInstance(instanceLocation, eObjRow.RowId, "obj", lgbLayer.FestivalID, lgbLayer.FestivalPhaseID));

                            warp.WarpType = WarpType.EObj;
                            UpsertWarpObj(eObjRow, instanceLocation, warp);
                        }
                    }
                    else if (instanceObject.AssetType == LayerEntryType.EventNPC)
                    {
                        LayerCommon.ENPCInstanceObject eNpcObj = (LayerCommon.ENPCInstanceObject)instanceObject.Object;
                        if (!_enpcBaseSheet.TryGetRow(eNpcObj.ParentData.ParentData.BaseId, out ENpcBase eNpcRow))
                            continue;

                        if (!eNpcRow.ENpcData.Any(x => x.Is<WarpSheet>())) continue;
                        if (WarpNpcs.ContainsKey(eNpcRow.RowId)) continue;

                        var warpSheets = eNpcRow.ENpcData
                                                .Select(d => d.GetValueOrDefault<WarpSheet>())
                                                .Where(w => w.HasValue)
                                                .Select(w => w!.Value)
                                                .ToList();

                        bool hasWarpsWithLogic = warpSheets.Count > 0 && warpSheets.All(w => w.WarpCondition.Value.RowId == 2);
                        if (hasWarpsWithLogic) continue;

                        string npcName = _enpcResidentSheet.TryGetRow(eNpcRow.RowId, out ENpcResident resRow)
                            ? resRow.Singular.ExtractText()
                            : eNpcRow.RowId.ToString();

                        WarpNPC warpNpc = new(eNpcRow.RowId, npcName);

                        float rotation = GetInGameRotation(
                            instanceObject.Transform.Rotation.X,
                            instanceObject.Transform.Rotation.Y,
                            instanceObject.Transform.Rotation.Z);

                        warpNpc.Location.Add(new Location(
                            territoryRow.RowId,
                            (float)Math.Round(instanceObject.Transform.Translation.X, 3),
                            (float)Math.Round(instanceObject.Transform.Translation.Y, 3),
                            (float)Math.Round(instanceObject.Transform.Translation.Z, 3),
                            rotation));

                        foreach (RowRef data in eNpcRow.ENpcData)
                        {
                            if (!data.Is<WarpSheet>()) continue;

                            if (!Warps.TryGetValue(data.RowId, out Warp? warp))
                            {
                                WarpSheet warpRow = _warpSheet.GetRow(data.RowId);
                                PopRange? popRange = GetOrCreatePopRange(warpRow, territoryRow.RowId);

                                var (name, question, completeParam, requiredQuests, minLevel, gilCost) = ExtractWarpData(warpRow);
                                bool destInn = IsInnWarpLogic(warpRow.WarpLogic.RowId);
                                uint warpLogicRowId = warpRow.WarpLogic.IsValid ? warpRow.WarpLogic.Value.RowId : 0;

                                warp = new Warp(warpRow.RowId, name, question, completeParam, requiredQuests, minLevel, gilCost, warpLogicRowId, destInn)
                                {
                                    DataId = eNpcRow.RowId,
                                    PopRange = popRange,
                                    WarpType = WarpType.ENpc
                                };
                                Warps.Add(warp.Id, warp);
                            }

                            var instanceLocation = new Location(
                                territoryRow.RowId,
                                (float)Math.Round(instanceObject.Transform.Translation.X, 3),
                                (float)Math.Round(instanceObject.Transform.Translation.Y, 3),
                                (float)Math.Round(instanceObject.Transform.Translation.Z, 3), 0);

                            if (warp.Instances.All(i => i.OwnerId != eNpcRow.RowId))
                                warp.Instances.Add(new WarpInstance(instanceLocation, eNpcRow.RowId, "npc", lgbLayer.FestivalID, lgbLayer.FestivalPhaseID));

                            warp.WarpType = WarpType.ENpc;
                            warpNpc.Warps.Add(warp);
                        }

                        WarpNpcs.Add(eNpcRow.RowId, warpNpc);
                    }
                }
            }
        }
    }

    private Warp GetOrCreateEobjWarp(uint warpRowId, uint eobjRowId, Location instanceLocation)
    {
        if (Warps.TryGetValue(warpRowId, out Warp? existing)) return existing;

        WarpSheet warpRow = _warpSheet.GetRow(warpRowId);
        PopRange? popRange = GetOrCreatePopRange(warpRow, instanceLocation.TerritoryId);

        var (name, question, completeParam, requiredQuests, minLevel, gilCost) = ExtractWarpData(warpRow);
        bool destInn = IsInnWarpLogic(warpRow.WarpLogic.RowId);
        uint warpLogicRowId = warpRow.WarpLogic.IsValid ? warpRow.WarpLogic.Value.RowId : 0;

        Warp warp = new(warpRow.RowId, name, question, completeParam, requiredQuests, minLevel, gilCost, warpLogicRowId, destInn)
        {
            DataId = eobjRowId,
            PopRange = popRange,
            WarpType = WarpType.EObj
        };
        Warps.Add(warp.Id, warp);
        return warp;
    }

    internal static bool IsInnWarpLogic(uint rowId) => rowId is 3 or 4 or 5 or 9 or 10 or 11 or 13 or 16;

    internal string GetWarpMenuText(Warp warp)
    {
        if (!warp.DestinationInn)
            return _warpSheet.TryGetRow(warp.Id, out var row) ? row.Name.ExtractText() : warp.Name;

        uint menuRow = warp.WarpLogicRowId switch
        {
            3 or 4 or 5 or 9 or 10 => 11,
            11 => 12,
            13 => 2,
            16 => 4,
            _ => uint.MaxValue,
        };
        var logicSheet = _gameData.GetExcelSheet<Lumina.Excel.RawRow>(name: "WarpLogic");
        if (menuRow == uint.MaxValue || logicSheet is null || !logicSheet.TryGetRow(warp.WarpLogicRowId, out var logic))
            return string.Empty;

        var script = logic.ReadStringColumn(1).ExtractText();
        return ReadMenuText($"warp/{script}", menuRow);
    }

    internal string GetWarpConfirmationText(Warp warp) =>
        IsScriptedQuestWarp(warp.Id) || warp.Id == IslandSanctuaryWarpId
            ? warp.Question.Trim()
            : _warpSheet.TryGetRow(warp.Id, out var row) ? row.Question.ExtractText().Trim() : warp.Question.Trim();

    private void UpsertWarpObj(EObj eObjRow, Location instanceLocation, Warp warp)
    {
        if (!WarpObjs.TryGetValue(eObjRow.RowId, out WarpOBJ? warpObj))
        {
            string objName = _eobjNameSheet.TryGetRow(eObjRow.RowId, out EObjName nameRow)
                ? nameRow.Singular.ExtractText()
                : string.Empty;
            warpObj = new WarpOBJ(eObjRow.RowId, objName) { Location = instanceLocation };
        }
        warpObj.Warps.Add(warp);
        WarpObjs[eObjRow.RowId] = warpObj;
    }

    private PopRange? GetOrCreatePopRange(WarpSheet warpRow, uint fallbackTerritory)
    {
        if (PopRanges.TryGetValue(warpRow.PopRange.RowId, out var popRange)) return popRange;

        if (!warpRow.PopRange.IsValid)
        {
            popRange = new PopRange(warpRow.PopRange.RowId) { Location = new Location(fallbackTerritory) };
        }
        else
        {
            popRange = new PopRange(warpRow.PopRange.RowId)
            {
                Location = new Location(
                    warpRow.PopRange.Value.Territory.Value.RowId,
                    (float)Math.Round(warpRow.PopRange.Value.X, 3),
                    (float)Math.Round(warpRow.PopRange.Value.Y, 3),
                    (float)Math.Round(warpRow.PopRange.Value.Z, 3), 0)
            };
        }
        PopRanges.Add(popRange.Id, popRange);
        return popRange;
    }

}
