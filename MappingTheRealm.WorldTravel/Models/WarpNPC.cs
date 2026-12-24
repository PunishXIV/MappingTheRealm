using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;

namespace MappingTheRealm.WorldTravel.Models;

internal class WarpNPC(uint id, string name) : INPCInfo
{
    public HashSet<Warp> Warps = [];
    public uint Id { get; } = id;
    public List<Location> Location { get; } = new();
    public NPCType NpcType => NPCType.Warp;
    public string Name { get; } = name;
}
