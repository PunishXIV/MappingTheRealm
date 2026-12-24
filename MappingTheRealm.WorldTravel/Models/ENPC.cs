using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;

namespace MappingTheRealm.WorldTravel.Models;

internal class ENPC(uint id, string name, NPCType npcType = NPCType.Undefined) : INPCInfo
{
    public uint Id { get; } = id;
    public List<Location> Location { get; set; } = new();
    public string Name { get; } = name;
    public NPCType NpcType { get; set; } = npcType;
}
