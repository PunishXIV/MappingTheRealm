using System.Numerics;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel;

internal sealed record HousingEntrance(uint TerritoryId, Vector3 Position, uint BaseId = 0, Vector3? Trigger = null,
    float Reach = 0, uint WarpId = 0, uint[]? RequiredQuests = null);

internal sealed record HousingDistrict(uint TerritoryId, uint CityAetheryteId, uint UnlockQuestId,
    HousingEntrance[] External, HousingEntrance[] Internal);

internal partial class MappingNavigator
{
    internal const uint HousingDistrictUse = 13;
    private Dictionary<uint, HousingDistrict>? _housingDistricts;

    internal IReadOnlyDictionary<uint, HousingDistrict> GetHousingDistricts() => _housingDistricts ??= _territorySheet
        .Where(row => row.TerritoryIntendedUse.RowId == HousingDistrictUse && Territories.ContainsKey(row.RowId))
        .ToDictionary(row => row.RowId, row => new HousingDistrict(row.RowId, row.Aetheryte.RowId, FindHousingQuest(row.RowId),
            [.. HousingGates(row.RowId, inward: true), .. HousingNpcs(row.RowId, inward: true)],
            [.. HousingGates(row.RowId, inward: false), .. HousingNpcs(row.RowId, inward: false)]));

    private uint FindHousingQuest(uint district) => _questSheet?.FirstOrDefault(quest =>
        quest.QuestParams.Any(param => param.ScriptArg == district && param.ScriptInstruction.ExtractText().StartsWith("TERRITORYTYPE", StringComparison.Ordinal)) &&
        quest.QuestParams.Any(param => param.ScriptInstruction.ExtractText() == "LOG_HOUSINGAREA_WARP_UNLOCK")).RowId ?? 0;

    private IEnumerable<HousingEntrance> HousingGates(uint district, bool inward)
    {
        var inside = Territories[district].ExitRanges.Values.Where(exit => exit.ToTerritory != district && exit.ToTerritory != 0).ToArray();
        var gates = !inward
            ? inside.Select(exit => (Zone: district, Exit: exit))
            : inside.Select(exit => exit.ToTerritory).Distinct().Where(Territories.ContainsKey).SelectMany(zone =>
                Territories[zone].ExitRanges.Values.Where(exit => exit.ToTerritory == district).Select(exit => (Zone: zone, Exit: exit)));
        foreach (var (zone, exit) in gates)
            if (exit.Arrival?.Location is { } approach)
                yield return new(zone, approach.Position3D, Trigger: exit.Position,
                    Reach: new Vector2(exit.Scale.X, exit.Scale.Z).Length() + 1f);
    }

    private IEnumerable<HousingEntrance> HousingNpcs(uint district, bool inward)
    {
        foreach (var warp in Warps.Values)
        {
            if (warp.PopRange?.Location is not { } arrival || (arrival.TerritoryId == district) != inward) continue;
            foreach (var (zone, owner) in warp.Instances.Where(instance => instance.OwnerType == "npc" &&
                         (instance.Location.TerritoryId == district) != inward)
                         .Select(instance => (instance.Location.TerritoryId, instance.OwnerId)).Distinct())
                foreach (var location in GetEnpcLocations(owner).Where(location => location.TerritoryId == zone))
                    yield return new(zone, location.Position3D, owner, WarpId: warp.Id,
                        RequiredQuests: [.. warp.RequiredQuests.Where(quest => quest != 0)]);
        }
    }
}
