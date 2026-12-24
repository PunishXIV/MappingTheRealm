using System.Numerics;

namespace MappingTheRealm.WorldTravel.Models;

internal class Territory(
    uint id,
    string name,
    string placeName,
    bool mountable,
    string bg,
    uint exVersionRowId,
    uint aetherCurrentCompFlgSetRowId,
    uint mountSpeedFirstUnlockId = 0,
    uint mountSpeedSecondUnlockId = 0)
{
    public Dictionary<uint, ExitRange> ExitRanges = new();

    public uint Id { get; } = id;
    public string Name { get; } = name;
    public string PlaceName { get; } = placeName;
    public bool Mountable { get; } = mountable;
    public string Bg { get; } = bg;
    public uint ExVersionRowId { get; } = exVersionRowId;
    public uint AetherCurrentCompFlgSetRowId { get; } = aetherCurrentCompFlgSetRowId;
    public uint MountSpeedFirstUnlockId { get; } = mountSpeedFirstUnlockId;
    public uint MountSpeedSecondUnlockId { get; } = mountSpeedSecondUnlockId;

    internal Aetheryte[] Aetherytes { get; set; } = [];
    internal Warp[] Warps { get; set; } = [];

    internal class ExitRange(uint id)
    {
        public uint Id { get; } = id;
        public Vector3 Position { get; set; }
        public Vector3 Scale { get; set; }
        public uint ToTerritory => PopRange?.Location?.TerritoryId ?? 0;
        public PopRange? PopRange { get; set; }
        public PopRange? Arrival { get; set; }

        private Func<bool>? _availabilityCheck;
        public Func<bool> AvailabilityCheck
        {
            get => _availabilityCheck ?? (() => true);
            set => _availabilityCheck = value;
        }
    }
}
