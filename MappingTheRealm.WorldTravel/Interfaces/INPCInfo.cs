using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Interfaces;

internal interface INPCInfo
{
    uint Id { get; }
    List<Location> Location { get; }
    string Name { get; }
    NPCType NpcType { get; }
}
