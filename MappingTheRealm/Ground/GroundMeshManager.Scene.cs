using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Scene;
using MappingTheRealm.Transfers;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    internal bool PreparingGround => preparingScene || pendingKey != null;

    private async Task PrepareScene(SceneDefinition definition, uint optInTerritory, string key, string baseKey,
        TerritoryNavigation navmesh, Session? refresh, int startId,
        uint layoutTerritory, uint layoutCfc, uint layerFilterKey, int furnishings)
    {
        try
        {
            var previous = refresh?.LiveInputs ?? refresh?.State.Inputs;
            var (state, colliderBaseline, settledFilePoses) = await Task.Run(() =>
            {
                var readFile = SceneFiles.CacheLayoutReads(static path => Svc.Data.GetFile(path)?.Data);
                IReadOnlyDictionary<ulong, FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform>? layoutPoses = null;
                try
                {
                    var sourceTerritory = layoutTerritory != 0 ? layoutTerritory : definition.TerritoryID;
                    var sourceRow = EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(sourceTerritory)
                        ?? throw new InvalidOperationException($"TerritoryType {sourceTerritory} is missing.");
                    var lvbPath = $"bg/{sourceRow.Bg}.lvb";
                    var lvb = readFile(lvbPath) ?? throw new FileNotFoundException($"Scene file is missing: {lvbPath}");
                    var (fileFilterKey, filterTerritory) = SceneInputs.FindFilterKey(lvb, layoutTerritory, layoutCfc, layerFilterKey);
                    var fileTerritory = filterTerritory != 0 ? filterTerritory : layoutTerritory;
                    if (fileTerritory == 0) fileTerritory = sourceTerritory;
                    layoutPoses = SceneFiles.PartPoses(fileTerritory, fileFilterKey, definition, readFile);
                }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, "File poses for territory {Territory} could not be read", definition.TerritoryID);
                }
                var extractor = new SceneExtractor(definition, layoutPoses);
                IReadOnlyDictionary<ColliderKey, ColliderSnapshot>? colliderBaseline = null;
                try
                {
                    colliderBaseline = ColliderSurvey.Snapshot(definition, extractor);
                }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, "Ground collider baseline for territory {Territory} could not be captured", definition.TerritoryID);
                }
                HashSet<ulong> movingGroups;
                try
                {
                    movingGroups = SceneFiles.MovingGroupKeys(definition.TerritoryID, readFile);
                }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, "Moving shared groups for territory {Territory} could not be read", definition.TerritoryID);
                    movingGroups = [];
                }
                var inputs = SceneSoup.From(extractor, new Aabb(new Vector3(-1e9f), new Vector3(1e9f)), movingGroups, out var skipped);
                var poseParts = 0;
                var settled = 0;
                var displaced = 0;
                var settledFilePoses = new Dictionary<ulong, FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform>();
                foreach (var input in inputs)
                {
                    var instance = input.Instance;
                    if (instance.Source != InstanceSource.BgPart || instance.LayoutTransform is not { } pose) continue;
                    poseParts++;
                    if (!TileReuse.WithinPose(instance.Transform, pose, 0.5f, 0.05f)) displaced++;
                    else if (!TileReuse.WithinPose(instance.Transform, pose, 1e-3f, 1e-4f))
                    {
                        settled++;
                        if (layoutPoses != null && layoutPoses.TryGetValue(instance.Key, out var filePose))
                            settledFilePoses[instance.Key] = filePose;
                    }
                }
                Svc.Log.Information("Ground scene for territory {Territory}: {Groups} moving groups, {Skipped} instances skipped, {PoseParts} BgParts with file pose, {Settled} settled, {Displaced} displaced, {Progress} Cosmic progress colliders included, {Furnishings} furnishings left out",
                    definition.TerritoryID, movingGroups.Count, skipped, poseParts, settled, displaced,
                    inputs.Count(input => ColliderSurvey.IsProgressGroup(input.Instance.Key)), furnishings);
                List<GroundLink>? links = null;
                try
                {
                    links = TerritoryRules.GroundLinks(definition, LayoutRides.Table, definition.IsDuty);
                }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, "Ground links for territory {Territory} could not be read", definition.TerritoryID);
                }
                var gates = new SceneDefinition();
                foreach (var box in definition.Colliders)
                    if (box.IsDoorBox && !navmesh.IsEncounterWall(box.Key)) gates.Colliders.Add(box with { Active = true });
                return (new GroundScene(definition.TerritoryID, baseKey, GroundTiles.SceneHash(baseKey, TerritoryRules.Version), inputs, layoutPoses, movingGroups,
                    links, TerritoryRules.IsFlyingSupported(definition))
                {
                    IsDuty = definition.IsDuty,
                    GateSides = definition.IsDuty ? definition.GateSides() : [],
                    Gates = gates.Colliders.Count == 0 ? [] : SceneSoup.From(new SceneExtractor(gates),
                        new Aabb(new Vector3(-1e9f), new Vector3(1e9f)), movingGroups, out _)
                }, colliderBaseline, settledFilePoses);
            }).ConfigureAwait(false);
            var unchanged = refresh != null && previous != null && state.CacheKey == refresh.State.CacheKey &&
                state.SupportsFlight == refresh.State.SupportsFlight && state.GateSides.SequenceEqual(refresh.State.GateSides) &&
                (state.Links ?? []).SequenceEqual(refresh.State.Links ?? []) &&
                GroundTiles.SameInputs(refresh.State.Gates, state.Gates) && GroundTiles.SameInputs(previous, state.Inputs);
            if (disposed)
                return;
            await Svc.Framework.Run(() =>
            {
                preparingScene = false;
                if (disposed || pendingStartId != startId)
                    return;
                pendingKey = null;
                if (Svc.ClientState.IsLoggedIn && NavigationPreferences.Current.GroundMeshWanted(Svc.ClientState.TerritoryType) &&
                    Svc.ClientState.TerritoryType == optInTerritory && navmesh.CurrentKey == key && !navmesh.LayoutDeferred && !TerritoryNavigation.InCutscene)
                {
                    if (refresh != null)
                    {
                        if (refresh != session) return;
                        if (unchanged && ReferenceEquals(previous, refresh.LiveInputs ?? refresh.State.Inputs) &&
                            GenerationState == BuildState.Ready)
                        {
                            Svc.Log.Information("Ground refresh T{Territory}: layout unchanged, keeping current mesh and jumps", optInTerritory);
                            return;
                        }
                        End(refresh);
                    }
                    Start(state, key, optInTerritory, colliderBaseline, settledFilePoses, cacheOnly: refresh == null && navmesh.CacheOnly);
                }
            });
        }
        catch (Exception ex)
        {
            if (disposed)
                return;
            await Svc.Framework.Run(() =>
            {
                preparingScene = false;
                if (pendingStartId == startId)
                {
                    pendingKey = null;
                    failedKey = key;
                }
                Svc.Log.Error(ex, "Ground scene preparation failed");
            });
        }
    }

    private static void GuardMovedParts(Session s, TileFingerprint cached, TileFingerprint live, List<(ulong Key, Matrix4x4 Cached)> moved)
    {
        moved.Clear();
        TileReuse.MovedAnimated(cached, live, moved);
        if (moved.Count == 0)
            return;
        var inputs = s.State.Inputs;
        for (var m = 0; m < moved.Count; m++)
        {
            lock (s.Gate)
                if (!s.GuardedKeys.Add(moved[m].Key))
                    continue;
            for (var i = 0; i < inputs.Count; i++)
            {
                var input = inputs[i];
                if (input.Instance.Key != moved[m].Key)
                    continue;
                var box = input.Instance.Bounds.Union(GroundTiles.PosedBounds(input, moved[m].Cached)).Expand(1f);
                lock (s.Gate)
                    s.ReuseGuards.Add((new Vector2(box.Min.X, box.Min.Z), new Vector2(box.Max.X, box.Max.Z)));
            }
        }
    }

    internal void PrioritizeGate(ulong id)
    {
        if (session is { } s) Volatile.Write(ref s.RequestedGate, id);
    }

    private static void PrepareNearbyGates(Session s, Vector3 position)
    {
        var priority = Volatile.Read(ref s.RequestedGate);
        var changed = !ReferenceEquals(s.PreparedVersion, s.CollisionId) || priority != s.PreparedGate;
        if (s.GatePreparation is { IsCompleted: false })
        {
            if (changed) s.GateCancel?.Cancel();
            return;
        }
        if (!changed && Vector3.Distance(position, s.PreparedPosition) < GroundTiles.TileSize / 2) return;
        s.GateCancel?.Dispose();
        s.GateCancel = CancellationTokenSource.CreateLinkedTokenSource(s.Cts.Token);
        var cancel = s.GateCancel.Token;
        s.PreparedGate = priority;
        var version = s.PreparedVersion = s.CollisionId;
        s.PreparedPosition = position;
        s.GatePreparation = Task.Run(() =>
        {
            try
            {
                Dictionary<(int X, int Z), NavTile?> existing;
                IReadOnlyList<SoupInput> inputs;
                lock (s.Gate)
                {
                    if (s.Ended || !ReferenceEquals(version, s.CollisionId)) return;
                    existing = new(s.Meshes);
                    inputs = s.LiveInputs ?? s.State.Inputs;
                }
                foreach (var gate in s.State.Gates.OrderBy(g => g.Instance.Key == priority ? -1 :
                    Vector3.DistanceSquared(position, g.Instance.Bounds.Center)).Take(3))
                {
                    if (cancel.IsCancellationRequested || !ReferenceEquals(version, s.CollisionId)) return;
                    var box = gate.Instance.Bounds.Expand(1);
                    if (gate.Instance.Key != priority && Vector3.Distance(position, box.Center) > 2 * GroundTiles.TileSize) break;
                    var tiles = GroundTiles.TouchedTiles([(new(box.Min.X, box.Min.Z), new(box.Max.X, box.Max.Z))],
                        s.X0, s.Z0, s.X1, s.Z1);
                    if (tiles.Count != 0)
                        GroundTiles.PrepareGate(inputs, gate, tiles, existing, s.WithJumps, s.LiveCache!, cancel,
                            Math.Min(s.Workers, 4));
                }
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            catch (Exception ex) { Svc.Log.Warning(ex, "Gate preparation failed for territory {Territory}", s.Territory); }
        }, cancel);
    }

    internal Task<bool> RebuildChanged(string navmeshKey, IReadOnlyList<(Vector2 Min, Vector2 Max)> areas,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> jumpAreas, IReadOnlyDictionary<ColliderKey, ColliderSnapshot> liveColliders, SceneDefinition definition)
    {
        if (disposed || session is not { } s || s.NavmeshKey != navmeshKey || !AcceptsChanges || areas.Count == 0)
            return Task.FromResult(false);
        List<(int X, int Z)> touched;
        bool early;
        lock (s.Gate)
        {
            if (s.LiveRebuilding || s.Ended)
                return Task.FromResult(false);
            early = !s.CacheFinished;
            if (early && s.Early is { } before) areas = [.. before.Areas, .. areas];
            touched = GroundTiles.TouchedTiles(areas, s.X0, s.Z0, s.X1, s.Z1);
            if (touched.Count == 0)
            {
                s.ColliderBaseline = liveColliders;
                return Task.FromResult(true);
            }
            s.LiveRebuilding = true;
            s.JumpCancel?.Cancel();
        }
        var jumps = GroundTiles.TouchedTiles(jumpAreas, s.X0, s.Z0, s.X1, s.Z1);
        return Task.Run(() => LiveRebuild(s, definition, areas, touched, jumps, liveColliders, early));
    }

    private bool LiveRebuild(Session s, SceneDefinition definition, IReadOnlyList<(Vector2 Min, Vector2 Max)> areas, List<(int X, int Z)> touched,
        List<(int X, int Z)> jumps, IReadOnlyDictionary<ColliderKey, ColliderSnapshot> liveColliders, bool early)
    {
        var watch = Stopwatch.StartNew();
        IReadOnlyList<SoupInput>? inputs = null;
        try
        {
            var cancel = s.Cts.Token;
            s.JumpWork?.Wait(cancel);
            Dictionary<(int X, int Z), NavTile?> existing;
            HashSet<(int X, int Z)> pending;
            lock (s.Gate) (existing, pending) = (new(s.Meshes), [.. s.PendingJumps]);
            if (!early) RememberJumps(s, s.LiveInputs ?? s.State.Inputs, touched.Except(jumps).ToList(), existing, pending, cancel);
            var extractor = new SceneExtractor(definition, s.State.LayoutPoses);
            inputs = SceneSoup.From(extractor, new Aabb(new Vector3(-1e9f), new Vector3(1e9f)), s.State.MovingGroups ?? [], out _);
            var changed = GroundTiles.PrepareWalking(inputs, touched, existing, areas, s.LiveCache, s.Workers, out var reusedMeshes, cancel);
            var updated = 0;
            if (!PublishLive(s, latest =>
                {
                    var tiles = changed.Changed(latest);
                    updated = tiles.Count;
                    return tiles;
                }, !early, cancel, () =>
                {
                    if (early) s.Early = changed;
                    s.LiveInputs = inputs;
                    var priority = Volatile.Read(ref s.RequestedGate);
                    if (priority != 0 && !liveColliders.ContainsKey(new(false, priority)))
                        Interlocked.CompareExchange(ref s.RequestedGate, 0, priority);
                    s.ColliderBaseline = liveColliders;
                    s.LiveRebuilds++;
                    s.LiveRebuiltTiles += touched.Count;
                    if (s.WithJumps) s.PendingJumps.UnionWith(jumps);
                }))
                return false;
            NavigationRecording.Active?.Record("Ground tile update", $"{reusedMeshes}/{touched.Count} meshes reused, {watch.ElapsedMilliseconds} ms");
            Svc.Log.Information("Ground live rebuild for territory {Territory}: {Touched} tiles checked, {Changed} tiles updated, {Reused} meshes reused, {Seconds} s",
                s.Territory, touched.Count, updated, reusedMeshes, Fmt(watch.Elapsed.TotalSeconds, "F2"));
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "Ground live rebuild for territory {Territory} failed", s.Territory);
            return false;
        }
        finally
        {
            lock (s.Gate)
            {
                s.LiveRebuilding = false;
                StartJumps(s);
                Monitor.PulseAll(s.Gate);
            }
        }
    }

    private void StartJumps(Session s)
    {
        if (s.Ended || !s.CacheFinished || s.PendingJumps.Count == 0) return;
        var live = s.LiveInputs ?? s.State.Inputs;
        var stop = s.JumpCancel = CancellationTokenSource.CreateLinkedTokenSource(s.Cts.Token);
        s.JumpWork = Task.Run(() => FinishJumps(s, live, stop));
    }

    private static void RememberJumps(Session s, IReadOnlyList<SoupInput> inputs, List<(int X, int Z)> tiles,
        Dictionary<(int X, int Z), NavTile?> meshes, HashSet<(int X, int Z)> pending, CancellationToken cancel)
    {
        if (!s.WithJumps || s.LiveCache is not { } cache || tiles.Count == 0) return;
        try { GroundTiles.Remember(inputs, tiles, meshes, pending, cache, s.JumpWorkers, cancel); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Svc.Log.Warning(ex, "Jumps for territory {Territory} could not be kept for later", s.Territory);
        }
    }

    private bool FinishZone(Session s)
    {
        if (s.Early is { } change)
        {
            Dictionary<(int X, int Z), NavTile?> finished;
            lock (s.Gate) finished = new(s.Meshes);
            RememberJumps(s, s.State.Inputs, GroundTiles.TouchedTiles(change.Areas, s.X0, s.Z0, s.X1, s.Z1), finished, [], s.Cts.Token);
        }
        lock (s.Gate)
        {
            while (s.LiveRebuilding && !s.Ended) Monitor.Wait(s.Gate);
            if (s.Ended) return false;
            if (s.Early is { } early)
                foreach (var (tile, mesh) in early.Changed(new Dictionary<(int X, int Z), NavTile?>(s.Meshes)))
                {
                    s.StoreMesh(tile, mesh);
                    s.Tiles[mesh.Id] = mesh;
                }
            s.CacheFinished = true;
            StartJumps(s);
            return true;
        }
    }

    private void FinishJumps(Session s, IReadOnlyList<SoupInput> inputs, CancellationTokenSource stop)
    {
        var watch = Stopwatch.StartNew();
        var cancel = stop.Token;
        try
        {
            (int X, int Z)[] tiles;
            Dictionary<(int X, int Z), NavTile?> existing;
            lock (s.Gate)
            {
                tiles = [.. s.PendingJumps];
                existing = new(s.Meshes);
            }
            var changed = GroundTiles.RebuildTouched(inputs, tiles, existing, true, s.LiveCache, s.JumpWorkers, out _, out var reused, cancel);
            if (!PublishLive(s, _ => changed, true, cancel, s.PendingJumps.Clear)) return;
            NavigationRecording.Active?.Record("Ground jump update", $"{tiles.Length} tiles, {reused} transfer sets reused, {watch.ElapsedMilliseconds} ms");
            Svc.Log.Information("Ground live jumps for territory {Territory}: {Tiles} tiles, {Reused} transfer sets reused, {Seconds} s",
                s.Territory, tiles.Length, reused, Fmt(watch.Elapsed.TotalSeconds, "F2"));
            if (current is { } snapshot)
            {
                var totals = TransferTotals.Count(snapshot.World);
                lock (s.Gate) s.Totals = totals;
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            lock (s.Gate) s.PendingJumps.Clear();
            Svc.Log.Error(ex, "Ground live jumps for territory {Territory} failed", s.Territory);
        }
        finally
        {
            lock (s.Gate)
                if (s.JumpCancel == stop) s.JumpCancel = null;
            stop.Dispose();
        }
    }

    private bool PublishLive(Session s, Func<IReadOnlyDictionary<(int X, int Z), NavTile?>, List<((int X, int Z) Tile, NavTile Mesh)>> change,
        bool store, CancellationToken cancel, Action apply)
    {
        cancel.ThrowIfCancellationRequested();
        lock (s.Links)
        {
            Dictionary<(int X, int Z), NavTile?> latest;
            lock (s.Gate) latest = new(s.Meshes);
            var changed = change(latest);
            s.Links.Add(changed);
            var snapshot = LinkedSnapshot(s, s.Publication.Done, s.Cts.Token);
            lock (s.Gate)
            {
                if (s.Ended || !ReferenceEquals(session, s))
                    return false;
                if (store)
                    foreach (var (tile, mesh) in changed)
                    {
                        s.StoreMesh(tile, mesh);
                        s.Tiles[mesh.Id] = mesh;
                    }
                if (snapshot != null)
                    current = snapshot with { TilesDone = s.Publication.Done };
                apply();
                s.CollisionId = new();
            }
        }
        return true;
    }

    internal (Vector2 Min, Vector2 Max)[] ReuseGuards(string navmeshKey)
    {
        if (session is not { } s)
            return [];
        lock (s.Gate)
            return ReferenceEquals(session, s) && s.NavmeshKey == navmeshKey && s.ReuseGuards.Count > 0 ? [.. s.ReuseGuards] : [];
    }

    private static (TileTransfers Normal, GapFillState State) GenerateTransfers(Session s, (int X, int Z) tile, NavTile mesh, List<NavTile> around, CancellationToken cancel)
    {
        var body = Soup(s, tile.X, tile.Z);
        var start = Stopwatch.GetTimestamp();
        var transfers = GroundTiles.GenerateTransfers(body, mesh, around, cancel);
        Interlocked.Add(ref s.BuildTicks, Stopwatch.GetTimestamp() - start);
        return transfers;
    }
}
