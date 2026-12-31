using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using MappingTheRealm.IO;
using MappingTheRealm.WorldTravel.GameInterop;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Linq;

namespace MappingTheRealm.Navigation;

internal sealed partial class NavigationSession : IDisposable
{
    private readonly ShutdownPlan shutdown = new();
    internal TerritoryNavigation Territory { get; }
    internal GroundMeshManager Ground { get; }
    internal RouteFollower Follower { get; }
    internal MovementQueue Movement { get; }
    internal NavigationRecording Recording { get; } = new();
    internal TravelHost Travel { get; }
    internal GuidedTravel Guide { get; }
    internal ZoneGeneration Generation { get; }
    private readonly NavigationStorage storage;
    internal bool MeshFolderIsActive => storage.MeshFolderIsActive;
    private System.IO.DirectoryInfo? pendingMeshFolder;
    internal bool MeshFolderPending => pendingMeshFolder != null;

    private sealed class ZoneBuilder(NavigationSession session) : IZoneBuilder
    {
        public string Key => session.Territory.CurrentKey;
        public uint Territory => Svc.ClientState.TerritoryType;
        public bool GroundEnabled => NavigationPreferences.Current.GroundMeshWanted(Territory);
        public bool JumpsEnabled => session.Ground.JumpsWanted(Territory);
        public bool JumpsReady => session.Ground.JumpsReady && session.Ground.WalkSnapshot(Key)?.Territory == Territory;
        public bool CanStart => !session.Territory.LayoutDeferred && !TerritoryNavigation.InCutscene && !session.Travel.IsPathing &&
            !session.Movement.TaskInProgress && session.Follower.Waypoints.Count == 0 &&
            !session.Territory.PathfindInProgress && Svc.Objects.LocalPlayer != null;
        public BuildState Flight => session.Territory.LoadState;
        public BuildState Ground => session.Ground.GenerationState;
        public object FlightOwner => session.Territory.LoadOwner;
        public object? GroundOwner => session.Ground.GenerationId;
        public void BuildFlight() => session.Territory.Reload(false);
        public void RefreshGround() => session.Ground.RefreshChangedTiles(manual: true);
        public void BuildGround(bool transfersOnly, bool reuseJumps) => session.Ground.Restart(transfersOnly, reuseJumps: reuseJumps);
        public bool RestoreFlight() => session.Territory.Reload(true);
        public void RestoreGround() => session.Ground.Restart(false, restore: true);
    }

    internal NavigationSession(IDalamudPluginInterface plugin, NavigationStorage storage)
    {
        this.storage = storage;
        try
        {
            Territory = shutdown.Own(new TerritoryNavigation(storage.MeshCache));
            Ground = shutdown.Own(new GroundMeshManager(storage.MeshCache, GroundMeshManager.EmbeddedSeeds));
            Territory.Ground = Ground;
            Generation = new(new ZoneBuilder(this));
            Follower = shutdown.Own(new RouteFollower(System.IO.Path.Combine(plugin.GetPluginConfigDirectory(), "jumptraces"), Territory));
            Movement = shutdown.Own(new MovementQueue(Territory, Follower));
            shutdown.Prepend(Movement.Stop);
            shutdown.Prepend(Recording.Dispose);
            Travel = shutdown.Own(new TravelHost(plugin, new LocalNavigation(Territory, Follower, Movement), storage.Shared));
            Follower.OnInputStop += Travel.RecordInputStop;
            Guide = shutdown.Own(new GuidedTravel(this));
            BindMeshEndpoints(plugin);
            BindFishingEndpoints(plugin);
            BindExploration(plugin);
            BindAreas(plugin);
            QueueSetupPrebuild();
        }
        catch (Exception error)
        {
            shutdown.Rollback(error);
            throw;
        }
    }

    private void QueueSetupPrebuild()
    {
        if (!storage.MeshFolderIsActive || storage.Shared.SetupPrebuild is not { } queued) return;
        Ground.QueuePrebuild(queued.Where(NavigationPreferences.Current.GroundMeshWanted));
        storage.Shared.SetupPrebuild = null;
        Svc.PluginInterface.SavePluginConfig(storage.Shared);
    }

    internal void ChangeMeshFolder(string folder)
    {
        var opened = storage.OpenMeshFolder(folder);
        storage.Shared.MeshFolder = folder;
        Svc.PluginInterface.SavePluginConfig(storage.Shared);
        pendingMeshFolder = storage.MeshFolderIsActive ? null : opened;
    }

    private void ApplyMeshFolder()
    {
        if (pendingMeshFolder is not { } folder || Travel.IsPathing || Movement.TaskInProgress || Follower.Waypoints.Count != 0 ||
            Territory.PathfindInProgress || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
            return;
        pendingMeshFolder = null;
        storage.MeshCache = folder;
        Ground.ChangeCacheFolder(folder);
        Territory.ChangeCacheFolder(folder);
        QueueSetupPrebuild();
        Svc.Log.Information("Mesh folder changed to {Folder}", folder.FullName);
    }

    internal void Update(IFramework framework)
    {
        NavigationStorage.UpdateCharacterSettings();
        RefreshTeleportList();
        Territory.RouteRunning = Travel.IsPathing || Movement.TaskInProgress || Follower.Waypoints.Count != 0;
        Territory.Update();
        if (!Territory.LayoutDeferred)
        {
            ApplyMeshFolder();
            if (zoneTerritory != Svc.ClientState.TerritoryType) RefreshAreas();
            Ground.Update(Territory);
            Territory.AnnounceGround();
            Ground.UpdateAutomaticFishing();
            Generation.Update();
        }
        Follower.Update(framework);
        Movement.Update();
        Recording.Sample(this, framework.UpdateDelta);
        if (Travel.IsPathing && Travel.LatestReport is { } report && Svc.Objects.LocalPlayer is { } player)
        {
            var cursor = Follower.Cursor;
            var changed = report != lastReport || cursor.Source != lastPath;
            lastReport = report;
            lastPath = cursor.Source;
            report.Sample(Svc.ClientState.TerritoryType, Svc.ClientState.MapId, player.Position, player.Rotation,
                Svc.Condition[ConditionFlag.InFlight] ? "Flight" : Svc.Condition[ConditionFlag.Diving] ? "Dive" :
                Svc.Condition[ConditionFlag.Swimming] ? "Swim" :
                Svc.Condition[ConditionFlag.Mounted] ? "Mounted" : "Foot", cursor.Index,
                changed ? cursor.Source.Take(4096).Select(w => w.Position).ToArray() : null);
        }
        else { lastReport = null; lastPath = null; }
    }

    private (ulong Character, uint Territory) teleportListFor;

    private void RefreshTeleportList()
    {
        if (!Svc.ClientState.IsLoggedIn || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
        {
            teleportListFor = default;
            return;
        }

        var character = Svc.PlayerState.ContentId;
        var territory = Svc.ClientState.TerritoryType;
        if (character == 0 || territory == 0 || teleportListFor == (character, territory)) return;
        if (RefreshTeleportListIfReady(territory)) teleportListFor = (character, territory);
    }

    internal static unsafe bool RefreshTeleportListIfReady(uint territory)
    {
        if (!Svc.ClientState.IsLoggedIn || Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51] ||
            TerritoryNavigation.InCutscene || !AddonHelper.IsScreenAndPlayerReady() || !ClientStructsRuntime.TryResolve())
            return false;

        var game = GameMain.Instance();
        if (game == null || game->CurrentTerritoryTypeId != territory || !ClientStructsRuntime.IsTeleportUnlocked())
            return false;

        var telepo = Telepo.Instance();
        if (telepo == null || telepo->ActiveTeleportRequest) return false;
        try
        {
            telepo->UpdateAetheryteList();
            Svc.Log.Debug("Refreshed teleport list for territory {Territory}: {Count} destinations", territory, telepo->TeleportList.Count);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Teleport list refresh failed for territory {Territory}", territory);
        }
        return true;
    }

    private TravelReport? lastReport;
    private object? lastPath;

    internal event Action? NavigationStopped;

    internal void Stop()
    {
        Guide.Stop();
        Travel.StopActiveRoute();
        Movement.Stop();
        NavigationStopped?.Invoke();
    }

    internal void TravelToFishingStand(uint territory, FishingFile.Stand stand)
    {
        var requestedAt = Travel.StopGeneration;
        _ = Svc.Framework.RunOnTick(async () =>
        {
            if (requestedAt != Travel.StopGeneration) return;
            if (territory != Svc.ClientState.TerritoryType || Svc.Objects.LocalPlayer == null || TerritoryNavigation.InCutscene)
                return;
            if (Travel.IsPathing || Movement.TaskInProgress || Follower.Waypoints.Count != 0)
                Svc.Chat.Print(L.T("[MappingTheRealm] Stop the current route before choosing a fishing stand."));
            else if (Territory.Query == null || Ground.Current == null)
                Svc.Chat.Print(L.T("[MappingTheRealm] The ground mesh is still loading."));
            else
            {
                Svc.Log.Information("Fishing marker selected in territory {Territory}: {Position}, facing {Yaw}", territory, stand.Position, stand.Yaw);
                try
                {
                    await Travel.TravelToFishingAsync(null, territory, stand.Spot, (nav, token) =>
                        ReachFishingStandAsync(nav, territory, [stand], token));
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    await Svc.Framework.RunOnFrameworkThread(() => Svc.Chat.Print($"[MappingTheRealm] {L.Message(ex.Message)}"));
                }
            }
        });
    }

    public void Dispose() => shutdown.Dispose();
}
