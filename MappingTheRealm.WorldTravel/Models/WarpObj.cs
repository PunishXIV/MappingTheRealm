namespace MappingTheRealm.WorldTravel.Models;

internal class WarpOBJ(uint id, string name)
{
    public HashSet<Warp> Warps = [];
    public uint Id { get; } = id;
    public Location? Location { get; set; }
    public string Name { get; } = name;
}
