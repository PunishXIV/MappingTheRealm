namespace MappingTheRealm.Navigation;

public class FlightMapSettings
{
    public float CellSize = 0.25f;
    public float CellHeight = 0.25f;

    public int[] NumTiles = [16, 8, 8, 4];

    public float VolumeAgentRadius = 0.5f;
    internal const float DefaultAgentHeight = 1.5f;
    public float VolumeAgentHeight = DefaultAgentHeight;
}
