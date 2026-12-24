using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel.Models;

internal class ChocoboPorter(uint id, string name) : INPCInfo
{
    public uint Id { get; } = id;
    public uint StandId { get; set; }
    public List<Location> Location { get; } = new();
    public string Name { get; } = name;
    public List<ChocoboTaxiRoute> Routes { get; } = new();
    public NPCType NpcType => NPCType.Chocobo;

    public bool IsUnlocked => GlobalState.Current?.ChocoboPorterUnlockedStandIds.Contains(StandId) ?? false;
}

internal readonly record struct ChocoboTaxiRoute(
    uint TaxiRowId,
    uint DestinationStandId,
    uint Fare,
    uint TimeRequired);
