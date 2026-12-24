using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel.Models;

internal sealed class WksAetheryte(uint id, string name, uint territoryId, byte teleportIndex)
{
    internal uint Id { get; } = id;
    internal string Name { get; } = name;
    internal uint TerritoryId { get; } = territoryId;
    internal byte TeleportIndex { get; } = teleportIndex;
    internal List<WksAetheryteInstance> Instances { get; } = [];

    internal bool IsAttuned() =>
        Id is >= 1 and <= 32 &&
        GlobalState.Current is { HasWksFunctionState: true } runtime &&
        runtime.WksFunctionTerritoryId == TerritoryId &&
        (runtime.WksAethernetAttunements & (1u << (int)(Id - 1))) != 0;
}

internal sealed class WksAetheryteInstance(
    uint baseId,
    Location location,
    byte requiredDevGrade,
    byte replacementDevGrade)
{
    internal uint BaseId { get; } = baseId;
    internal Location Location { get; } = location;
    internal byte RequiredDevGrade { get; } = requiredDevGrade;
    internal byte ReplacementDevGrade { get; } = replacementDevGrade;

    internal bool IsAvailable(uint territoryId)
    {
        var runtime = GlobalState.Current;
        if (runtime is not { HasWksFunctionState: true } ||
            runtime.WksFunctionTerritoryId != territoryId)
            return ReplacementDevGrade == 0;

        return (RequiredDevGrade == 0 || runtime.WksDevGrade >= RequiredDevGrade) &&
               (ReplacementDevGrade == 0 || runtime.WksDevGrade < ReplacementDevGrade);
    }
}

internal sealed class WksAethernetAvailability(
    WksAetheryte source,
    WksAetheryteInstance sourceInstance,
    WksAetheryte target,
    WksAetheryteInstance targetInstance)
{
    internal bool IsAvailable() => source.IsAttuned() && target.IsAttuned() &&
        sourceInstance.IsAvailable(source.TerritoryId) && targetInstance.IsAvailable(target.TerritoryId);
}
