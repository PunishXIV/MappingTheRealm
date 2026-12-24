using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel.Models;

internal class Aetheryte(
    uint id,
    uint dataId,
    string name,
    byte subIndex,
    uint aethernetGroup,
    uint territoryId,
    float x, float y, float z,
    PopRange? popRange,
    bool isAetheryte,
    bool targetOnly = false)
{
    public uint AethernetGroup = aethernetGroup;
    public uint DataId = dataId;
    public uint Id = id;
    public bool IsAetheryte = isAetheryte;
    public Location Location = new(territoryId, x, y, z, 0);
    public string Name = name;
    public byte SubIndex = subIndex;
    public bool TargetOnly = targetOnly;
    public uint RequiredQuest;
    public PopRange? PopRange = popRange;

    public bool IsHousingAethernet =>
        !IsAetheryte && Id > 240 && AethernetGroup == Location.TerritoryId;

    public bool TryGetGilCost(out uint gilCost)
    {
        var ctx = GlobalState.Current;
        if (ctx is not null && ctx.AetheryteCosts.TryGetValue(Id, out gilCost))
            return true;
        gilCost = 0;
        return false;
    }

    public bool IsAttuned => AvailabilityCheck();

    public Func<bool> AvailabilityCheck => () => GlobalState.Current is { } state &&
        (state.AttunedAetheryteIds.Contains(Id) ||
         TargetOnly && RequiredQuest != 0 && state.CompletedQuestIds.Contains(RequiredQuest));
}
