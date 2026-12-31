using MappingTheRealm.Navigation.Settings;
using System;
using System.Collections.Generic;
using System.Threading;

namespace MappingTheRealm.Navigation;

internal sealed class NavigationPreferences
{
    internal static NavigationPreferences Current { get; } = new();

    internal bool AutoLoad = true;
    internal bool AutoBuild = true;
    internal WorldTravelSettings WorldTravel = new();
    internal readonly DisplayPreferences Display = new();
    internal readonly MovementPreferences Movement = new();
    internal readonly FlightPreferences Flight = new();
    internal readonly GroundPreferences Ground = new();

    public event Action? Modified;
    public void NotifyModified() => Modified?.Invoke();
    public bool GroundMeshWanted(uint territory) => !Ground.DisabledTerritories.Contains(territory);

    internal void SetGroundMesh(uint territory, bool enabled)
    {
        if (enabled)
            Ground.DisabledTerritories.Remove(territory);
        else
            Ground.DisabledTerritories.Add(territory);
        NotifyModified();
    }
}

internal sealed class DisplayPreferences
{
    internal bool DetailedStatusHud;
    internal bool UseDtrBar;
    internal bool ShowWaypoints;
    internal RouteStyle RouteStyle;
    internal float TrailDensity = RouteTrail.MaxDensity;
    internal bool ShowCollision;
    internal bool ShowFishingOnGameMap;
    internal bool ShowExploration;
    internal bool ShowLiveRoute;
    internal bool ShowPreviewRoute;
    internal bool ShowReachable;
    internal int SearchKey;
    internal bool ShowFishingInWorld;
    internal bool OccludeByScene = true;
    internal bool HideBehindGameUI = true;

    internal bool ShowGuideOnMap(uint territory, long guideStarted, long previewSelected, IReadOnlyList<CoreTravelStep> preview)
    {
        if (!ShowLiveRoute) return false;
        if (!ShowPreviewRoute || previewSelected <= guideStarted) return true;
        for (int i = 0; i < preview.Count; i++)
            if (preview[i].FromTerritoryId == territory || preview[i].ToTerritoryId == territory) return false;
        return true;
    }
}

internal sealed class MovementPreferences
{
    internal int Style;
    internal float CornerRadius => Style switch { 1 => 6f, 2 => 12f, _ => 0f };
    internal float CameraRate => Style switch { 1 => .7f, 2 => .45f, _ => 1f };
    internal bool AlignCamera;
    internal float CameraPitch = -15;
    internal bool CancelOnInput;
    internal bool StopOnStall = true;
    internal float MinimumSpeed = 0.05f;
    internal int StallTimeoutMs = 1500;
    internal bool RetryOnStall = true;
}

internal sealed class FlightPreferences
{
    internal float Randomness = 1f;
}

internal enum BuildSpeed { Quiet, Balanced, Fast, Custom }

internal readonly record struct RemoteWalkSettings(uint[] Disabled, bool Jumps, int Workers);

internal sealed class GroundPreferences
{
    internal RemoteWalkSettings CaptureRemoteWalks(bool useJumps = true, bool jumpsRequested = false) =>
        new([.. DisabledTerritories], useJumps && (jumpsRequested || AllowJumps), SearchWorkerCount);

    internal bool AutoBuildFishing;
    internal HashSet<uint> DisabledTerritories = [];
    internal bool AllowJumps = true;
    internal float MaxDrop = 9f;
    internal bool AutomaticDropLimit = true;
    internal BuildSpeed Speed = BuildSpeed.Balanced;
    internal int BuildThreads;
    internal static int HalfWorkerCount => Math.Max(1, Environment.ProcessorCount / 2);
    internal int WorkerCount => Speed switch
    {
        BuildSpeed.Quiet => 1,
        BuildSpeed.Fast => Math.Max(1, Environment.ProcessorCount - 1),
        BuildSpeed.Custom => Math.Clamp(BuildThreads, 1, Environment.ProcessorCount),
        _ => HalfWorkerCount
    };
    internal int JumpWorkerCount => Speed == BuildSpeed.Balanced ? Math.Max(1, Environment.ProcessorCount / 4) : WorkerCount;
    internal int SearchWorkerCount => Speed == BuildSpeed.Quiet ? HalfWorkerCount : WorkerCount;
    internal ThreadPriority BuildPriority => LowestPriority || Speed == BuildSpeed.Quiet ? ThreadPriority.Lowest : ThreadPriority.BelowNormal;
    internal bool LowestPriority;

    internal void SetSpeed(BuildSpeed speed)
    {
        if (speed == BuildSpeed.Custom && Speed != BuildSpeed.Custom) BuildThreads = WorkerCount;
        Speed = speed;
    }

    internal void MigrateSpeed() =>
        Speed = BuildThreads <= 0 || BuildThreads == HalfWorkerCount ? BuildSpeed.Balanced : BuildSpeed.Custom;

    internal bool ReleaseMemoryAfterBuild;
    internal bool DisableLimits;
}
