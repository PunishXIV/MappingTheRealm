namespace MappingTheRealm.WorldTravel.Models;

internal class PortalOBJ(uint id, string? name)
{
    public uint Id { get; } = id;
    public string? Name { get; } = name;
    public List<Location> Location { get; set; } = new();
    public List<Location> DestLocations { get; set; } = new();
    public uint QuestId { get; set; }
}
