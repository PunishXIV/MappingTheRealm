namespace MappingTheRealm.WorldTravel.Models;

internal class EOBJ(uint id, string? name)
{
    public uint Id { get; } = id;
    public List<Location> Location { get; set; } = new();
    public string? Name { get; } = name;
}
