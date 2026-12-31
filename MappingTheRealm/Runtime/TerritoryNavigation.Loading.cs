using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

public sealed partial class TerritoryNavigation
{
    internal string CacheDirectory => _cacheDir.FullName;
    internal string? FlightFile => _colliderCache?.FullName;
    internal string? FlightHash { get; private set; }
    internal double LoadSeconds { get; private set; }

    private sealed record PreparedMap(TerritoryMap Map, FlightQuery Query, MappingTheRealm.Scene.DiveRanges Dive,
        FileInfo Cache, Dictionary<ColliderKey, ColliderSnapshot> Baseline,
        Dictionary<ColliderKey, ColliderSnapshot> Applied, string Hash, long Bytes, bool Repack);

    private void Retire()
    {
        if (_active is not { } previous)
            return;
        _active = null;
        previous.Cancel();
        _work.Post(_ =>
        {
            previous.Dispose();
            try
            {
                OnMapChanged?.Invoke(null, null);
            }
            finally
            {
                spareSearch = null;
                Query = null;
                Map = null;
                mapLifetime = default;
                Dive = null;
            }
            return Task.CompletedTask;
        });
    }

    private TerritoryLoad? sampling;
    private Dictionary<ulong, ColliderSurvey.AnimatedPart> animations = new();
    internal bool SamplingLayout => Volatile.Read(ref sampling) != null;

    private Dictionary<ulong, LayoutCollider> fileDoors = [];
    private HashSet<ulong> fileDoorLeaves = [];
    private Dictionary<ulong, RaisedDoorLeaf> fileRaisedDoorLeaves = [];
    private Dictionary<uint, Vector3> encounterArenas = [];

    internal void StabilizeLayout(SceneDefinition scene)
    {
        ColliderSurvey.Stabilize(scene, animations);
        ApplyLayoutStates(scene);
    }

    internal bool IsEncounterWall(ulong key) => encounterArenas.ContainsKey((uint)(key >> 32));

    internal void StabilizeGround(SceneDefinition scene)
    {
        StabilizeLayout(scene);
        scene.OpenEncounterArenas(encounterArenas);
    }

    private unsafe void ApplyLayoutStates(SceneDefinition scene)
    {
        scene.ApplyDoorStates(fileDoors, fileDoorLeaves, fileRaisedDoorLeaves);
        if (encounterArenas.Count == 0) return;
        var director = PublicContentOccultCrescent.GetInstance();
        if (director != null)
            scene.ApplyEncounterStates(encounterArenas, director->DynamicEventContainer.Events);
    }

    private static (Dictionary<ulong, LayoutCollider> Boxes, HashSet<ulong> Leaves, Dictionary<ulong, RaisedDoorLeaf> Raised, Dictionary<uint, Vector3> Arenas,
        Dictionary<ulong, ColliderSurvey.AnimatedPart> Moving) ReadLayoutStates(SceneDefinition scene, Dictionary<ColliderKey, ColliderSnapshot>? saved)
    {
        try
        {
            var layout = SceneFiles.Fill(scene.TerritoryID, scene.CFCID, scene.FilterKey,
                scene.FestivalPhases(), scene.ZoneSGs, SceneFiles.CacheLayoutReads(static path => Svc.Data.GetFile(path)?.Data));
            var doors = new Dictionary<ulong, LayoutCollider>();
            foreach (var box in layout.Colliders)
                if (box.ClosedDoor || box.AutoDoor) doors[box.Key] = box;
            return (doors, layout.AutoDoorLeaves, layout.RaisedDoorLeaves, layout.EncounterArenas, ColliderSurvey.EndlessParts(layout, saved));
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Could not read layout states for territory {Territory}", scene.TerritoryID);
            return ([], [], [], [], []);
        }
    }

    private async Task LoadAsync(TerritoryLoad load, bool useCache, CancellationToken token)
    {
        load.Start();
        try
        {
            await WaitForLayoutAsync(token);
            long start = Stopwatch.GetTimestamp();
            var (key, diskKey, scene, captureBytes) = await Svc.Framework.Run(CaptureScene, token);
            var saved = await Task.Run(() =>
            {
                var cache = new FileInfo(Path.Combine(_cacheDir.FullName, diskKey + ".navmesh"));
                if (!useCache || !cache.Exists) return null;
                try { return ReadColliderBaseline(cache); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Log($"No prior animation poses: {ex.Message}");
                    return null;
                }
            }, token);
            var (doors, leaves, raised, arenas, moving) = await Task.Run(() => ReadLayoutStates(scene, saved), token);
            ColliderSurvey.Stabilize(scene, moving);
            if (scene.BgParts.Count > 0 && (saved == null || ColliderSurvey.PartsMoved(scene, saved)))
            {
                var first = scene;
                await Task.Delay(100, token);
                var middle = await Svc.Framework.Run(CaptureScene, token);
                await Task.Delay(100, token);
                var last = await Svc.Framework.Run(CaptureScene, token);
                if (key == middle.Key && key == last.Key)
                {
                    var poses = await Task.Run(() => ColliderSurvey.AnimatedParts(first, middle.Scene, last.Scene, saved), token);
                    foreach (var (part, motion) in poses) moving.TryAdd(part, motion);
                }
                captureBytes += middle.Bytes + last.Bytes;
                (key, diskKey, scene) = (last.Key, last.DiskKey, last.Scene);
            }
            await Svc.Framework.Run(() =>
            {
                if (_active != load) return;
                if (scene.Colliders.Exists(box => box.IsDoorBox))
                {
                    fileDoors = doors;
                    fileDoorLeaves = leaves;
                    HasDutyGates = InDuty;
                }
                fileRaisedDoorLeaves = raised;
                encounterArenas = arenas;
                foreach (var leaf in raised.Keys) moving.Remove(leaf);
                animations = moving;
                StabilizeLayout(scene);
                if (animations.Count > 0) Log($"Stabilized {animations.Count} moving parts");
            }, token);
            var housing = TravelTerritories.IsHousing(scene.TerritoryID);
            if (!housing) Interlocked.CompareExchange(ref sampling, null, load);
            HousingLayout? plots = null;
            SceneDefinition? furniture = null;
            Terrain.FurnitureCollision? collision = null;
            await load.PrepareAsync(() =>
            {
                if (housing)
                {
                    plots = HousingLayout.Read(scene);
                    furniture = scene.TakeOutdoorFurniture(plots);
                    collision = BuildFurniture(furniture, plots);
                }
                return PrepareMap(scene, plots == null ? key : diskKey, useCache, load);
            }, result =>
            {
                if (result == null || !ReferenceEquals(_active, load))
                    return;

                if (furniture != null)
                {
                    Plots = plots;
                    _furnitureStates = ColliderSurvey.Capture(furniture);
                    Ground?.SetFurniture(collision);
                }
                _colliderBaseline = result.Baseline;
                _appliedColliders = result.Applied;
                _colliderCache = result.Cache;
                _colliderTerritory = scene.TerritoryID;
                mapLifetime = load.Token;
                FlightHash = result.Hash;
                LoadSeconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
                Map = result.Map;
                Query = result.Query;
                Dive = result.Dive;
                LogInfo($"Mesh loaded: '{key}' (scene {captureBytes / 1048576.0:F1} MB, load {result.Bytes / 1048576.0:F1} MB, {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms), volume {result.Hash}");
                _checks.Request("zone loaded", DateTime.Now, true);
                OnMapChanged?.Invoke(Map, Query);
                if (result.Repack)
                    _ = Task.Run(() =>
                    {
                        try { FlightCache.Repack(result.Cache.FullName, result.Map.CustomizationVersion, load.Token); }
                        catch (OperationCanceledException) when (load.Token.IsCancellationRequested) { }
                        catch (Exception ex) { Svc.Log.Warning(ex, "Keeping the existing flight cache for {Key}", key); }
                    }, load.Token);
            });
        }
        finally
        {
            Interlocked.CompareExchange(ref sampling, null, load);
            load.Finish();
        }
    }

    private async Task WaitForLayoutAsync(CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        while (InCutscene || LayoutDeferred)
        {
            if (Stopwatch.GetElapsedTime(start).TotalSeconds >= 5)
            {
                Log("waiting for cutscene");
                start = Stopwatch.GetTimestamp();
            }
            await Svc.Framework.DelayTicks(1, token);
        }

        if (!HousingWardPending(Svc.ClientState.TerritoryType))
            return;
        start = Stopwatch.GetTimestamp();
        while (HousingWardPending(Svc.ClientState.TerritoryType) && Stopwatch.GetElapsedTime(start).TotalSeconds < 20)
            await Svc.Framework.DelayTicks(1, token);
        Log($"Waited {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F0} ms for housing ward data{(HousingWardPending(Svc.ClientState.TerritoryType) ? ", giving up" : "")}");
    }

    private static (string Key, string DiskKey, SceneDefinition Scene, long Bytes) CaptureScene()
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        var scene = new SceneDefinition();
        scene.FillFromActiveLayout();
        var layout = TerritoryIdentity.CacheKey(scene);
        var key = layout + HousingWardSuffix(scene.TerritoryID);
        var diskKey = TravelTerritories.IsHousing(scene.TerritoryID) ? layout + "_district" : key;
        return (key, diskKey, scene, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    internal static void PrebuildFlight(DirectoryInfo directory, string key, SceneDefinition scene, FlightMapBuilder builder, CancellationToken token, Action onColumn, Action<MeshWork> onBuild)
    {
        var cache = new FileInfo(Path.Combine(directory.FullName, key + ".navmesh"));
        using var guard = new MeshFileLock(cache.FullName, token);
        HashSet<(int X, int Z)>? changed = null;
        if (cache.Exists)
        {
            try
            {
                using var reader = new BinaryReader(cache.OpenRead());
                FlightCache.Header(reader, builder.Map.CustomizationVersion);
                var saved = ReadColliderBaseline(cache);
                if (HasRaisedDoorSnapshots(scene, saved)) return;
                reader.BaseStream.Position = 0;
                var cached = FlightCache.Read(reader, builder.Map.CustomizationVersion, out _, token: token);
                if (cached.Volume is { } volume)
                {
                    var axis = builder.ColumnAxis;
                    changed = ChangedTiles(saved, ColliderSurvey.Snapshot(scene, builder.Scene), builder.BoundsMin,
                        axis.Width, axis.Count, axis.Border);
                    builder.Map = builder.Map with { Volume = volume };
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
            {
                Log($"Rebuilding outdated flight cache: {ex.Message}");
            }
        }
        onBuild(MeshActivity.Flight(changed?.Count, builder.ColumnCount));
        builder.BuildTiles(onColumn, NavigationPreferences.Current.Ground.WorkerCount, token, changed);
        token.ThrowIfCancellationRequested();
        PublishFlight(cache, scene, builder);
        ValidateColliderFile(cache.FullName);
    }

    internal static bool HasRaisedDoorSnapshots(string path, SceneDefinition scene) =>
        HasRaisedDoorSnapshots(scene, ReadColliderBaseline(new FileInfo(path)));

    private static bool HasRaisedDoorSnapshots(SceneDefinition scene, Dictionary<ColliderKey, ColliderSnapshot> saved) =>
        scene.RaisedDoorLeaves.Values.All(leaf => saved.TryGetValue(new(true, leaf.Part.Key), out var prior) &&
            ColliderState.SameStatic(prior.State, ColliderSurvey.Background(scene, leaf.Part)));

    private static Dictionary<ColliderKey, ColliderSnapshot> PublishFlight(FileInfo cache, SceneDefinition scene, FlightMapBuilder builder)
    {
        var temp = cache.FullName + ".tmp";
        using (var writer = new BinaryWriter(File.Create(temp)))
            builder.Map.Serialize(writer);
        Terrain.GroundTiles.Publish(temp, cache.FullName);
        return SaveColliderBaseline(cache, scene, builder.Scene);
    }

    private static void ApplyLayout(TerritoryMap map, SceneDefinition scene)
    {
        TerritoryRules.AddLinks(map, scene, LayoutRides.Table, scene.IsDuty);
        RegisterExitRanges(map, scene);
        LayoutRides.RegisterRanges(map, scene, LayoutRides.Table);
    }

    private static (TerritoryMap Map, FlightQuery Query, MappingTheRealm.Scene.DiveRanges Dive, Dictionary<ColliderKey, ColliderSnapshot> Baseline)
        RefreshFlight(SceneDefinition scene, NavVolume.VoxelMap volume, Dictionary<ColliderKey, ColliderSnapshot> baseline, CancellationToken token)
    {
        var builder = new FlightMapBuilder(new SceneExtractor(scene), flyable: true);
        var current = ColliderSurvey.Snapshot(scene, builder.Scene);
        var axis = builder.ColumnAxis;
        var changed = ChangedTiles(baseline, current, builder.BoundsMin, axis.Width, axis.Count, axis.Border);
        builder.Map = builder.Map with { Volume = new(volume) };
        Log($"Updating {changed.Count} of {builder.ColumnCount} flight columns in memory");
        builder.BuildTiles(null, NavigationPreferences.Current.Ground.WorkerCount, token, changed);
        token.ThrowIfCancellationRequested();
        ApplyLayout(builder.Map, scene);
        return (builder.Map, new(builder.Map), scene.DiveRanges(), current);
    }

    private static (TerritoryMap, Dictionary<ColliderKey, ColliderSnapshot>, string?)? ApplyLiveColumns(TerritoryMap cached,
        Dictionary<ColliderKey, ColliderSnapshot> saved, SceneDefinition scene, string file, TerritoryLoad load)
    {
        if (cached.Volume is not { } volume)
        {
            ApplyLayout(cached, scene);
            return (cached, saved, null);
        }

        ColliderSurvey.HoldSmallMoves(scene, saved);
        var live = ColliderSurvey.Capture(scene);
        var differing = live.Where(part => !saved.TryGetValue(part.Key, out var old) || !ColliderState.SameStatic(part.Value, old.State))
            .Select(part => part.Key).ToHashSet();
        var current = saved.Where(part => live.ContainsKey(part.Key)).ToDictionary();
        if (differing.Count == 0 && current.Count == saved.Count)
        {
            ApplyLayout(cached, scene);
            return (cached, saved, null);
        }

        var hash = cached.VolumeHash();
        var parts = scene.OnlyParts(differing);
        var builder = new FlightMapBuilder(parts);
        foreach (var (key, part) in ColliderSurvey.Snapshot(parts, builder.Scene))
            if (differing.Contains(key)) current[key] = part;
        var axis = builder.ColumnAxis;
        var changes = NavVolume.FlightVariants.Changes(saved, current, builder.BoundsMin, axis.Width, axis.Count, axis.Border);
        var header = NavVolume.FlightVariants.Header(scene.TerritoryID, TerritoryRules.Version, saved);
        var stored = NavVolume.FlightVariants.Find(file, header, volume, changes, current);
        var missing = changes.Keys.Where(column => !stored.ContainsKey(column)).ToHashSet();
        Log($"{changes.Count} of {builder.ColumnCount} flight columns differ from the saved map, {stored.Count} loaded, {missing.Count} to build");
        if (missing.Count > 0)
        {
            if (!load.CanBuild()) return null;
            ColliderSurvey.HoldSmallMoves(scene, current);
            builder = new FlightMapBuilder(scene);
            if (!load.Finished)
                load.Start(builder.ColumnCount, MeshActivity.Flight(missing.Count, builder.ColumnCount));
        }

        builder.Map = builder.Map with { Volume = volume };
        var before = missing.ToDictionary(column => column, column => volume.ReadColumn(column.X, column.Z));
        builder.BuildTiles(missing.Count == 0 || load.Finished ? null : load.TileFinished,
            NavigationPreferences.Current.Ground.WorkerCount, load.Token, missing, stored);
        load.Token.ThrowIfCancellationRequested();
        if (missing.Count > 0)
            try { NavVolume.FlightVariants.Save(file, header, volume, changes, current, before); }
            catch (Exception ex)
            {
                Svc.Log.Warning(ex, "Could not save the changed flight columns of {File}", file);
            }
        ApplyLayout(builder.Map, scene);
        return (builder.Map, current, hash);
    }

    private PreparedMap? PrepareMap(SceneDefinition scene, string key, bool useCache, TerritoryLoad load)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        scene.RemoveRuntimeFurnishings(scene.IsCosmicExploration);
        var cache = new FileInfo(Path.Combine(_cacheDir.FullName, key + ".navmesh"));

        bool repack = false;
        (TerritoryMap, Dictionary<ColliderKey, ColliderSnapshot>, string?)? ReadOrBuild()
        {
            using var guard = new MeshFileLock(cache.FullName, load.Token);
            cache.Refresh();
            TerritoryMap? cached = null;
            Dictionary<ColliderKey, ColliderSnapshot> saved = [];
            if (useCache && cache.Exists)
            {
                try
                {
                    using (var reader = new BinaryReader(cache.OpenRead()))
                    {
                        cached = FlightCache.Read(reader, TerritoryRules.Version, out var version, token: load.Token);
                        repack = version == 1;
                    }
                    saved = cached.Volume == null ? LoadColliderBaseline(cache, scene) : ReadColliderBaseline(cache);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    cached = null;
                    Log($"Failed to load cache: {ex}");
                }
            }

            load.Token.ThrowIfCancellationRequested();
            if (cached != null) return ApplyLiveColumns(cached, saved, scene, cache.FullName, load);
            if (!load.CanBuild()) return null;
            var builder = new FlightMapBuilder(scene);
            if (!load.Finished)
                load.Start(builder.ColumnCount, MeshWork.Building);
            builder.BuildTiles(load.Finished ? null : load.TileFinished, NavigationPreferences.Current.Ground.WorkerCount, load.Token);
            load.Token.ThrowIfCancellationRequested();
            repack = false;
            var baseline = PublishFlight(cache, scene, builder);
            ApplyLayout(builder.Map, scene);
            return (builder.Map, baseline, null);
        }

        if (ReadOrBuild() is not { } result) return null;
        var (map, baseline, hash) = result;
        load.Token.ThrowIfCancellationRequested();
        hash ??= map.VolumeHash();
        load.Token.ThrowIfCancellationRequested();
        return new(map, new FlightQuery(map), scene.DiveRanges(), cache, baseline, new(baseline), hash,
            GC.GetAllocatedBytesForCurrentThread() - before, repack && map.Volume != null);
    }
}
