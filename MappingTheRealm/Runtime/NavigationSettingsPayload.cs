using MappingTheRealm.Navigation.Settings;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using System;
using System.Collections.Generic;

namespace MappingTheRealm.Navigation;

internal sealed class NavigationSettingsPayload(NavigationPreferences settings)
{
    public bool AutoLoadNavmesh { get => settings.AutoLoad; set => settings.AutoLoad = value; }
    public bool AutoBuildNavmesh { get => settings.AutoBuild; set => settings.AutoBuild = value; }
    public bool AlignCameraToMovement { get => settings.Movement.AlignCamera; set => settings.Movement.AlignCamera = value; }
    public float AlignCameraHeight { get => settings.Movement.CameraPitch; set => settings.Movement.CameraPitch = value; }
    public bool UseDtrBar { get => settings.Display.UseDtrBar; set => settings.Display.UseDtrBar = value; }
    public bool DetailedStatusHud { get => settings.Display.DetailedStatusHud; set => settings.Display.DetailedStatusHud = value; }
    public bool ShowWaypoints { get => settings.Display.ShowWaypoints; set => settings.Display.ShowWaypoints = value; }
    public int RouteStyle { get => (int)settings.Display.RouteStyle; set => settings.Display.RouteStyle = (RouteStyle)Math.Clamp(value, 0, 4); }
    public float TrailDensity { get => settings.Display.TrailDensity; set => settings.Display.TrailDensity = Math.Clamp(value, RouteTrail.MinDensity, RouteTrail.MaxDensity); }
    public bool ForceShowGameCollision { get => settings.Display.ShowCollision; set => settings.Display.ShowCollision = value; }
    public bool CancelMoveOnUserInput { get => settings.Movement.CancelOnInput; set => settings.Movement.CancelOnInput = value; }
    public bool StopOnStuck { get => settings.Movement.StopOnStall; set => settings.Movement.StopOnStall = value; }
    public float StuckTolerance { get => settings.Movement.MinimumSpeed; set => settings.Movement.MinimumSpeed = value; }
    public int StuckTimeoutMs { get => settings.Movement.StallTimeoutMs; set => settings.Movement.StallTimeoutMs = value; }
    public bool RetryOnStuck { get => settings.Movement.RetryOnStall; set => settings.Movement.RetryOnStall = value; }
    public float RandomnessMultiplier { get => settings.Flight.Randomness; set => settings.Flight.Randomness = value; }
    public WorldTravelSettings WorldTravel { get => settings.WorldTravel; set => settings.WorldTravel = value; }
    public HashSet<uint> GroundMeshDisabledTerritories { get => settings.Ground.DisabledTerritories; set => settings.Ground.DisabledTerritories = value; }
    public bool GroundJumps { get => settings.Ground.AllowJumps; set => settings.Ground.AllowJumps = value; }
    public float GroundMaxDrop { get => settings.Ground.MaxDrop; set => settings.Ground.MaxDrop = value; }
    public bool GroundAutomaticDropLimit { get => settings.Ground.AutomaticDropLimit; set => settings.Ground.AutomaticDropLimit = value; }
    public int GroundBuildThreads { get => settings.Ground.BuildThreads; set => settings.Ground.BuildThreads = value; }
    public bool GroundBuildLowestPriority { get => settings.Ground.LowestPriority; set => settings.Ground.LowestPriority = value; }
    public bool DevReleaseMemoryAfterBuild { get => settings.Ground.ReleaseMemoryAfterBuild; set => settings.Ground.ReleaseMemoryAfterBuild = value; }
    public bool DisableGroundLimits { get => settings.Ground.DisableLimits; set => settings.Ground.DisableLimits = value; }
    public bool ShowFishingOnGameMap { get => settings.Display.ShowFishingOnGameMap; set => settings.Display.ShowFishingOnGameMap = value; }
    public bool ShowExploration { get => settings.Display.ShowExploration; set => settings.Display.ShowExploration = value; }
    public bool ShowLiveRoute { get => settings.Display.ShowLiveRoute; set => settings.Display.ShowLiveRoute = value; }
    public bool ShowPreviewRoute { get => settings.Display.ShowPreviewRoute; set => settings.Display.ShowPreviewRoute = value; }
    public bool ShowReachable { get => settings.Display.ShowReachable; set => settings.Display.ShowReachable = value; }
    public int SearchKey { get => settings.Display.SearchKey; set => settings.Display.SearchKey = value; }
    public bool ShowFishingInWorld { get => settings.Display.ShowFishingInWorld; set => settings.Display.ShowFishingInWorld = value; }
    public bool OccludeOverlaysByScene { get => settings.Display.OccludeByScene; set => settings.Display.OccludeByScene = value; }
    public bool HideOverlaysBehindGameUI { get => settings.Display.HideBehindGameUI; set => settings.Display.HideBehindGameUI = value; }
    public bool AutoBuildFishing { get => settings.Ground.AutoBuildFishing; set => settings.Ground.AutoBuildFishing = value; }
    public int MovementStyle { get => settings.Movement.Style; set => settings.Movement.Style = Math.Clamp(value, 0, 2); }

    public int BuildSpeed { get => (int)settings.Ground.Speed; set => settings.Ground.Speed = (BuildSpeed)Math.Clamp(value, 0, 3); }

    internal static string Serialize(NavigationPreferences preferences) => new JObject
    {
        ["Version"] = 1,
        ["Payload"] = JObject.FromObject(new NavigationSettingsPayload(preferences))
    }.ToString();

    internal static void Apply(string json, NavigationPreferences preferences)
    {
        var document = JObject.Parse(json);
        _ = (int?)document["Version"];
        if (document["Payload"] is not JObject payload)
            return;

        var target = new NavigationSettingsPayload(preferences);
        var serializer = JsonSerializer.CreateDefault();
        var contract = (JsonObjectContract)serializer.ContractResolver.ResolveContract(typeof(NavigationSettingsPayload));
        foreach (var item in payload.Properties())
        {
            var field = contract.Properties.GetProperty(item.Name, StringComparison.Ordinal);
            if (field is not { Writable: true, Ignored: false, PropertyType: { } type, ValueProvider: { } setter })
                continue;
            if (item.Value.ToObject(type) is { } value)
                setter.SetValue(target, value);
        }
        if (payload[nameof(GroundAutomaticDropLimit)] == null && payload[nameof(GroundMaxDrop)] != null)
            preferences.Ground.AutomaticDropLimit = preferences.Ground.MaxDrop == 9f;
        if (payload[nameof(BuildSpeed)] == null) preferences.Ground.MigrateSpeed();
        preferences.WorldTravel.ExcludedAetheryteIds ??= [];
        preferences.Ground.DisabledTerritories ??= [];
    }
}
