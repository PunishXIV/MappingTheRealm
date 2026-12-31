using System;
using System.Collections.Generic;
using MappingTheRealm.Ipc;

namespace MappingTheRealm;

internal sealed record MappingConfiguration
{
    public bool StayInZone { get; init; }
    public bool UseAetherytes { get; init; } = true;
    public int MinimumTeleportDistance { get; init; }
    public bool UseAethernet { get; init; } = true;
    public bool UseMount { get; init; } = true;
    public bool UseFlight { get; init; } = true;
    public bool UseJumps { get; init; } = true;
    public bool UseSprint { get; init; } = true;
    public bool UseMountRoulette { get; init; } = true;
    public bool UseWarps { get; init; } = true;
    public bool UseChocoboPorter { get; init; } = true;
    public bool UseConnectionCheck { get; init; } = true;
    public uint MountId { get; init; } = 1;
    public float DistanceToNpcs { get; init; } = 5.4f;
    public float MaxWalkDistance { get; init; } = 9999;
    public uint MinRunDistance { get; init; } = 30;
    public uint MinMountDistance { get; init; }
    public int MinimumGilReserve { get; init; }
    public int MinimumPaidTravelSavingsSeconds { get; init; }
    public float LocalWalkThreshold { get; init; } = 30;
    public HashSet<uint> ExcludedAetheryteIds { get; init; } = [];
    public bool PreferCheapest { get; init; }
    public bool PreferFastest { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal bool RequireGroundTravel { get; init; }
    [System.Text.Json.Serialization.JsonInclude]
    internal bool RequireUnmountedTravel { get; init; }
    internal bool JumpsRequested { get; init; }

    internal bool PlansJumps => UseJumps && (JumpsRequested || Navigation.NavigationPreferences.Current.Ground.AllowJumps);

    internal bool NeedsTeleportRefresh(WorldTravel.Runtime.RuntimeQueryContext state, WorldTravel.Models.Aetheryte[] crystals)
    {
        if (!UseAetherytes || !state.TeleportUnlocked || state.TeleportBlocked) return false;
        foreach (var crystal in crystals)
            if (crystal.IsAetheryte && !ExcludedAetheryteIds.Contains(crystal.Id) &&
                state.AttunedAetheryteIds.Contains(crystal.Id) && !state.AetheryteCosts.ContainsKey(crystal.Id))
                return true;
        return false;
    }

    internal bool ShouldMountForDive(float distance, bool dismountBeforeMove) =>
        UseMount && !RequireUnmountedTravel && !dismountBeforeMove && distance >= MinMountDistance;

    internal MappingConfiguration ForRequest(MovementOptions? options, bool fromPlugin) =>
        WithMovementOptions(options) with { JumpsRequested = fromPlugin && options?.UseJumps == true };

    internal MappingConfiguration WithMovementOptions(MovementOptions? options)
    {
        if (options is null)
            return this;

        var useMount = options.UseMount ?? UseMount;
        return this with
        {
            StayInZone = options.StayInZone ?? StayInZone,
            PreferCheapest = options.PreferCheapest ?? PreferCheapest,
            PreferFastest = options.PreferFastest ?? PreferFastest,
            MinimumPaidTravelSavingsSeconds = options.MinimumPaidTravelSavingsSeconds ?? MinimumPaidTravelSavingsSeconds,
            UseMount = useMount,
            UseMountRoulette = options.UseMountRoulette ?? UseMountRoulette,
            MountId = options.MountId ?? MountId,
            UseFlight = useMount && (options.UseFlight ?? UseFlight),
            UseJumps = options.UseJumps ?? UseJumps,
            UseSprint = options.UseSprint ?? UseSprint,
            MinMountDistance = options.MinMountDistance ?? MinMountDistance,
            MinRunDistance = options.MinRunDistance ?? MinRunDistance,
            UseAetherytes = options.UseAetherytes ?? UseAetherytes,
            UseAethernet = options.UseAethernet ?? UseAethernet,
            UseWarps = options.UseWarps ?? UseWarps,
            UseChocoboPorter = options.UseChocoboPorter ?? UseChocoboPorter,
            UseConnectionCheck = options.UseConnectionCheck ?? UseConnectionCheck,
            MinimumGilReserve = options.MinimumGilReserve ?? MinimumGilReserve,
            MinimumTeleportDistance = Math.Max(0, options.MinimumTeleportDistance ?? MinimumTeleportDistance),
            ExcludedAetheryteIds = options.ExcludedAetheryteIds is { } excluded
                ? new HashSet<uint>(excluded)
                : ExcludedAetheryteIds,
            RequireGroundTravel = options.UseMount == false || options.UseFlight == false || (RequireGroundTravel && options.UseFlight != true),
            RequireUnmountedTravel = options.UseMount == false || (RequireUnmountedTravel && options.UseMount != true),
        };
    }
}
