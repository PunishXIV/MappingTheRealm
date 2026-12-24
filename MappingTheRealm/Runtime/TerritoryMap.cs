using MappingTheRealm.Navigation.NavVolume;
using System.Collections.Generic;
using System.IO;
using System.Numerics;

namespace MappingTheRealm.Navigation;

public record class TerritoryMap(int CustomizationVersion, VoxelMap? Volume)
{
	public const uint Magic = 0x4E52544D;
	public static readonly uint Version = 2;
	public readonly List<(Vector3 Start, Vector3 End)> Links = [];
	public readonly List<(Vector3 Start, Vector3 End)> VolumeLinks = [];
	public readonly List<ExitBox> ExitRanges = [];
	public readonly List<ExitBox> RideRanges = [];
	public readonly List<OneWaySheet> Sheets = [];

	public static TerritoryMap Deserialize(BinaryReader reader, int expectedCustomizationVersion)
		=> FlightCache.Read(reader, expectedCustomizationVersion);

	public void Serialize(BinaryWriter writer) => FlightCache.Write(writer, this);

	internal string VolumeHash() => FlightVolumeCodec.Fingerprint(Volume);
}
