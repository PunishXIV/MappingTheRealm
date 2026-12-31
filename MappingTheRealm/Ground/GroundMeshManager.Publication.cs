using MappingTheRealm.Ground;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Collections.Generic;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    private static MeshSnapshot? LinkedSnapshot(Session s, int done, CancellationToken lifetime)
    {
        if (s.Links is not { World: { } world, Locator: { } locator })
            return null;
        var (linked, areas) = s.Linker.Apply(world, locator, s.State.Links);
        if ((areas?.Count ?? 0) != s.LinkCount)
        {
            s.LinkCount = areas?.Count ?? 0;
            Svc.Log.Information("Ground links for territory {Territory}: {Applied} of {Total} on the mesh", s.Territory, s.LinkCount,
                s.State.Links?.Count ?? 0);
        }
        return new MeshSnapshot(s.State.Hash, s.Territory, linked, locator, done, s.Total, areas)
        {
            Lifetime = lifetime
        };
    }

    private void Publish(Session s)
    {
        var cancel = s.Cts.Token;
        var lastPublish = long.MinValue;
        var links = s.Links;
        var checkpointed = false;
        try
        {
            while (true)
            {
                s.Signal.Wait(cancel);
                bool urgent;
                lock (s.Gate)
                    urgent = s.Publication.Done == s.Total || (s.NormalReady == s.Total && s.NormalReadySeconds < 0);
                if (!urgent && lastPublish != long.MinValue)
                {
                    var remaining = PublishIntervalMs - (int)Stopwatch.GetElapsedTime(lastPublish).TotalMilliseconds;
                    if (remaining > 0 && cancel.WaitHandle.WaitOne(remaining))
                        return;
                }

                List<((int X, int Z) Tile, NavTile Mesh)> fresh;
                TilePublication.Counts batch;
                bool normalReady;
                lock (s.Gate)
                {
                    if (s.Ended)
                        return;
                    s.Signal.Reset();
                    batch = s.Publication.Capture();
                    normalReady = s.NormalReady == s.Total;
                    fresh = s.Fresh;
                    s.Fresh = [];
                }
                var watch = Stopwatch.StartNew();
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                MeshSnapshot? snapshot = null;
                if (!s.Prebuild)
                    lock (links)
                    {
                        links.Add(s.Early is { } early ? fresh.ConvertAll(f => (f.Tile, early.Apply(f.Tile, f.Mesh))) : fresh);
                        snapshot = LinkedSnapshot(s, batch.Done, cancel);
                        lock (s.Gate)
                            if (!s.Ended && snapshot != null)
                                current = snapshot;
                    }

                bool complete;
                lock (s.Gate)
                {
                    if (s.Ended)
                        return;
                    if (fresh.Count > 0)
                    {
                        s.LastPublishMs = watch.Elapsed.TotalMilliseconds;
                        s.PublishBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
                    }
                    complete = batch.Done == s.Total && (!s.Reachable || s.ExtendedSeconds >= 0);
                    s.Publication.Publish(batch);
                    if (s.WalkReadySeconds < 0 && batch.Meshes == s.Total)
                        s.WalkReadySeconds = s.Clock.Elapsed.TotalSeconds;
                    if (s.NormalReadySeconds < 0 && normalReady)
                    {
                        s.NormalReadySeconds = s.Clock.Elapsed.TotalSeconds;
                        if (s.ExtendedTiles == 0)
                            s.ExtendedSeconds = s.NormalReadySeconds;
                        Monitor.PulseAll(s.Gate);
                    }
                    if (complete)
                    {
                        s.FinishedSeconds = s.Clock.Elapsed.TotalSeconds;
                        s.GcAtEnd = Session.Gc();
                        s.PublishedAll = true;
                    }

                }
                lastPublish = Stopwatch.GetTimestamp();
                if (!complete && !checkpointed && batch.Meshes == s.Total)
                {
                    SaveWalkingTiles(s);
                    checkpointed = true;
                }
                if (complete)
                {
                    System.Diagnostics.Debug.Assert(s.NormalReady == s.Total && s.ExtendedStates.Count == 0 &&
                        s.NormalReadySeconds >= 0 && s.ExtendedSeconds >= 0 &&
                        s.ReusedAll + s.MeshOnly + s.Rebuilt + s.Failed.Count == s.Total && s.Entries.Count + s.Failed.Count == s.Total);
                    if (!s.Prebuild && current is { } published && ReferenceEquals(session, s))
                    {
                        var totals = TransferTotals.Count(published.World);
                        lock (s.Gate)
                            if (s.LiveRebuilds == 0) s.Totals = totals;
                    }
                    var seconds = s.FinishedSeconds;
                    var p = ProgressOf(s);
                    using var process = Process.GetCurrentProcess();
                    var perch = s.Perches;
                    Svc.Log.Information("Mesh for territory {Territory}: {Tiles} tiles ({Cached} cached, {Built} built), reused {ReusedAll} tiles, {MeshOnly} with new transfers, {Rebuilt} rebuilt, {Seconds} s, {Rate} tiles/s with {Workers} workers ({JumpWorkers} for jumps) at {Priority} priority, {Polygons} polygons; " +
                        "walking ready after {WalkReadySeconds} s; jumps ready after {NormalReadySeconds} s; extended gap fill on {ExtendedTiles} tiles until {ExtendedSeconds} s; " +
                        "worker time {SoupSeconds} s collecting soups, {BuildSeconds} s building; " +
                        "allocated {WorkerMb} MB in workers ({SoupMb} MB collecting soups), {PublishMb} MB in the publisher; {Gcs} GCs paused {GcPauseMs} ms; " +
                        "mode {Mode} ({Reason}), seeds {Seeds}, snapped {Snapped}, waves {Waves}, wave polygons {WavePolygons}, wave seconds {WaveSeconds}, cached wave jobs {WaveReused}; " +
                        "perches candidates {Candidates}, restored seed {RestoredSeed}, pairwise {RestoredPairwise}, shortcut {RestoredShortcut}, junk {Junk}, " +
                        "removed drop {RemovedDrop}, jump {RemovedJump}, walk jump {RemovedWalkJump}, standing jump {RemovedStandingJump}, sprint jump {RemovedSprintJump}, " +
                        "searches {Searches}, node limits {NodeLimitHits}, wall seconds {PerchWallSeconds}, cpu seconds {PerchCpuSeconds}; private bytes {PrivateBytes}",
                        s.Territory, s.Total, s.Loaded, s.Built, s.ReusedAll, s.MeshOnly, s.Rebuilt, Fmt(seconds, "F1"), Fmt(seconds > 0 ? s.Total / seconds : 0, "F1"), s.Workers, s.JumpWorkers, s.BuildPriority, s.Polygons,
                        Fmt(s.WalkReadySeconds, "F1"), Fmt(s.NormalReadySeconds, "F1"), s.ExtendedTiles, Fmt(s.ExtendedSeconds, "F1"),
                        Fmt(s.SoupTicks / (double)Stopwatch.Frequency, "F1"), Fmt(s.BuildTicks / (double)Stopwatch.Frequency, "F1"), Fmt(p.WorkerMb, "F0"),
                        Fmt(Interlocked.Read(ref s.SoupBytes) / 1048576.0, "F0"), Fmt(p.PublishMb, "F0"), p.Gcs, Fmt(p.GcPauseMs, "F0"),
                        s.Reachable ? "reachable" : "full", s.ModeReason, s.Seeds.Length, s.SnappedSeeds, s.WaveNumber, s.WavePolygons,
                        Fmt(s.WaveSeconds, "F1"), s.WaveReused, perch?.Candidates ?? 0, perch?.RestoredSeed ?? 0, perch?.RestoredPairwise ?? 0,
                        perch?.RestoredShortcut ?? 0, perch?.Junk ?? 0, perch?.RemovedDrop ?? 0, perch?.RemovedJump ?? 0,
                        perch?.RemovedWalkJump ?? 0, perch?.RemovedStandingJump ?? 0, perch?.RemovedSprintJump ?? 0,
                        perch?.Searches ?? 0, perch?.NodeLimitHits ?? 0, Fmt(perch?.WallSeconds ?? 0, "F3"),
                        Fmt(perch?.CpuSeconds ?? 0, "F3"), process.PrivateMemorySize64);
                    if (s.LayerTiles.Count > 0 || s.LayerJumps > 0)
                        Svc.Log.Information("Ground layer for territory {Territory}: {Tiles} tiles and {Jumps} finished jump sets reused, {Built} built",
                            s.Territory, s.LayerTiles.Count, s.LayerJumps, s.Built);
                    var write = s.Built > 0 || s.Store is not { Complete: true } || s.IgnoreTransfers ||
                        s.FinishLater && !s.CacheOnly && BeforeGameUpdate(s.CacheFile) == true;
                    if (write && !s.LocalPatch) WriteCache(s);
                    lock (s.Gate) s.SceneMeshes = new(s.Meshes);
                    var buildFishing = NavigationPreferences.Current.Ground.AutoBuildFishing;
                    if (s.Prebuild && buildFishing)
                    {
                        var activity = new FishingBuildActivity(s.Territory);
                        s.FishingActivity = activity;
                        try { RunFishingBuild(s, snapshot, activity, cancel); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        { Svc.Log.Warning(ex, "Fishing cache for territory {Territory} could not be prepared", s.Territory); }
                    }
                    ZoneState? later = null;
                    if (s.FinishLater && !s.Prebuild && !s.CacheOnly)
                        lock (s.Gate) later = new(s.State.Inputs, new(s.Meshes), new(s.Entries));
                    if (!FinishZone(s)) return;
                    if (later != null) Finish(s, new(later));
                    if (!s.Prebuild && s.Early == null && !s.CacheFailed && s.Failed.Count == 0 && (buildFishing || File.Exists(s.CacheFile + "fishingstands")))
                        _ = StartFishing(s, snapshot, buildFishing);
                    if (!write && s.Failed.Count == 0)
                        RepackCache(s, cancel);
                    if (s.Built > 0 && !s.LocalPatch)
                    {
                        CollectBuildGarbage("build");
                    }
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "Mesh publish failed");
            End(s, failed: true);
        }
        finally
        {
            if (!checkpointed && !s.CacheFinished && cancel.IsCancellationRequested)
                SaveWalkingTiles(s);
        }
    }
}
