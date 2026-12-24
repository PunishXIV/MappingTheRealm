namespace MappingTheRealm.WorldTravel.Models;

internal class PopRange(uint id)
{
    public uint Id { get; } = id;
    public Location? Location { get; set; }
}
