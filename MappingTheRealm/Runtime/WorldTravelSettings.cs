using Newtonsoft.Json;
using System.Collections.Generic;

namespace MappingTheRealm.Navigation.Settings;

public class WorldTravelSettings
{
    [JsonProperty("UseMount")]
    public bool UseMount = true;
    [JsonProperty("UseFlight")]
    public bool UseFlight = true;
    [JsonProperty("MountId")]
    public uint MountId = 1;
    [JsonProperty("UseSprint")]
    public bool UseSprint = true;
    [JsonProperty("MinRunDistance")]
    public uint MinRunDistance = 30;
    [JsonProperty("MinMountDistance")]
    public uint MinMountDistance;
    [JsonProperty("MaxWalkDistance")]
    public uint MaxWalkDistance = 9999;
    [JsonProperty("MinimumGilReserve")]
    public int MinimumGilReserve;
    [JsonProperty("UsePaidTravelSavingsThreshold")]
    public bool UsePaidTravelSavingsThreshold;
    [JsonProperty("MinimumPaidTravelSavingsSeconds")]
    public int MinimumPaidTravelSavingsSeconds = 5;
    [JsonProperty("UseAetherytes")]
    public bool UseAetherytes = true;
    [JsonProperty("MinimumTeleportDistance")]
    public int MinimumTeleportDistance;
    [JsonProperty("UseAethernet")]
    public bool UseAethernet = true;
    [JsonProperty("UseWarps")]
    public bool UseWarps = true;
    [JsonProperty("UseChocoboPorter")]
    public bool UseChocoboPorter = true;
    [JsonProperty("UseMountRoulette")]
    public bool UseMountRoulette = true;

    [JsonIgnore]
    public uint SelectedMountId
    {
        get => UseMountRoulette ? 0 : MountId;
        set { UseMountRoulette = value == 0; if (value != 0) MountId = value; }
    }

    [JsonProperty("SelectedMountId")]
    private uint LegacyMount { set => SelectedMountId = value; }

    internal void CopyMovementFrom(WorldTravelSettings source)
    {
        UseMount = source.UseMount;
        UseFlight = source.UseFlight;
        MountId = source.MountId;
        UseSprint = source.UseSprint;
        MinRunDistance = source.MinRunDistance;
        MinMountDistance = source.MinMountDistance;
        MaxWalkDistance = source.MaxWalkDistance;
        MinimumGilReserve = source.MinimumGilReserve;
        UsePaidTravelSavingsThreshold = source.UsePaidTravelSavingsThreshold;
        MinimumPaidTravelSavingsSeconds = source.MinimumPaidTravelSavingsSeconds;
        UseAetherytes = source.UseAetherytes;
        MinimumTeleportDistance = source.MinimumTeleportDistance;
        UseAethernet = source.UseAethernet;
        UseWarps = source.UseWarps;
        UseChocoboPorter = source.UseChocoboPorter;
        UseMountRoulette = source.UseMountRoulette;
    }

    [JsonIgnore] public HashSet<uint> ExcludedAetheryteIds = [];
}
