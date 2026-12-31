using MappingTheRealm.Ipc;
using Newtonsoft.Json;
using System;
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
    [JsonProperty("ActiveProfile")]
    public string ActiveProfile = "Current settings";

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
        ActiveProfile = source.ActiveProfile;
    }

    internal MovementOptions ToProfile() => new()
    {
        UseMount = UseMount, UseFlight = UseFlight, UseSprint = UseSprint, UseAethernet = UseAethernet,
        UseAetherytes = UseAetherytes, UseWarps = UseWarps, UseChocoboPorter = UseChocoboPorter,
        MinMountDistance = MinMountDistance, MinRunDistance = MinRunDistance, MountId = MountId,
        UseMountRoulette = UseMountRoulette, MinimumGilReserve = MinimumGilReserve,
        MinimumTeleportDistance = Math.Max(0, MinimumTeleportDistance),
        MinimumPaidTravelSavingsSeconds = UsePaidTravelSavingsThreshold ? Math.Max(1, MinimumPaidTravelSavingsSeconds) : 0,
        ExcludedAetheryteIds = [.. ExcludedAetheryteIds]
    };

    internal void LoadProfile(string name, MovementOptions profile)
    {
        ActiveProfile = name;
        UseMount = profile.UseMount ?? UseMount;
        UseFlight = profile.UseFlight ?? UseFlight;
        UseSprint = profile.UseSprint ?? UseSprint;
        UseAethernet = profile.UseAethernet ?? UseAethernet;
        UseAetherytes = profile.UseAetherytes ?? UseAetherytes;
        UseWarps = profile.UseWarps ?? UseWarps;
        UseChocoboPorter = profile.UseChocoboPorter ?? UseChocoboPorter;
        MinMountDistance = profile.MinMountDistance ?? MinMountDistance;
        MinRunDistance = profile.MinRunDistance ?? MinRunDistance;
        MountId = profile.MountId ?? MountId;
        UseMountRoulette = profile.UseMountRoulette ?? UseMountRoulette;
        MinimumGilReserve = profile.MinimumGilReserve ?? MinimumGilReserve;
        MinimumTeleportDistance = profile.MinimumTeleportDistance ?? MinimumTeleportDistance;
        if (profile.MinimumPaidTravelSavingsSeconds is { } seconds)
        {
            UsePaidTravelSavingsThreshold = seconds > 0;
            if (seconds > 0) MinimumPaidTravelSavingsSeconds = seconds;
        }
        if (profile.ExcludedAetheryteIds is { } excluded) ExcludedAetheryteIds = [.. excluded];
    }

    internal bool Matches(MovementOptions profile)
    {
        var loaded = new WorldTravelSettings();
        loaded.CopyMovementFrom(this);
        loaded.LoadProfile(ActiveProfile, profile);
        return loaded.ToProfile() with { ExcludedAetheryteIds = null } == ToProfile() with { ExcludedAetheryteIds = null };
    }

    [JsonIgnore] public HashSet<uint> ExcludedAetheryteIds = [];
}
