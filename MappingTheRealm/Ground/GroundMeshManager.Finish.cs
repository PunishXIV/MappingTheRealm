using MappingTheRealm.Ground;
using System.Diagnostics;
using System.Linq;
using MappingTheRealm.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    private sealed record FinishJob(ZoneState Zone, HashSet<(int X, int Z)>? Meshes = null);

    private const int MaxFinishJobs = 8;

    private static GroundStore? JumpStore(Session s) =>
        s.Store is { Complete: true } store && store.Transfers == GroundTiles.TransferHeader(s.Territory, s.SceneHash) ? store : null;

    private static (ZoneState Zone, object Version) LiveState(Session s)
    {
        ZoneState zone;
        (int X, int Z)[] stale;
        object version;
        lock (s.Gate)
        {
            zone = new(s.LiveInputs ?? s.State.Inputs, new(s.Meshes), new(s.Entries));
            stale = [.. s.StaleTiles];
            version = s.CollisionId;
        }
        if (stale.Length == 0) return (zone, version);
        GroundTiles.UpdateEntries(zone, stale, s.WithJumps);
        lock (s.Gate)
            if (ReferenceEquals(zone.Inputs, s.LiveInputs))
            {
                s.Entries = new(zone.Entries);
                s.StaleTiles.Clear();
            }
        return (zone, version);
    }

    private void Finish(Session s, FinishJob job)
    {
        if (JumpStore(s) == null) return;
        lock (s.Gate)
        {
            if (s.Ended) return;
            if (job.Meshes == null) s.FinishJobs.Insert(0, job);
            else if (s.FinishJobs.Count < MaxFinishJobs) s.FinishJobs.Add(job);
            if (s.Finishing) return;
            s.Finishing = true;
        }
        _ = Task.Run(() => RunFinishJobs(s));
    }

    private static bool Covered(Session s, ZoneState zone, GroundStore store, TileLayerReader? layer)
    {
        var waves = store.ReadWaves();
        return FinishedTiles.Covered(zone, s.Seeds, s.State.SupportsFlight, (tile, inputs) => store.Find(layer, tile, inputs, waves));
    }

    private void RunFinishJobs(Session s)
    {
        var priority = Thread.CurrentThread.Priority;
        Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
        try
        {
            while (true)
            {
                FinishJob job;
                lock (s.Gate)
                {
                    if (s.Ended || s.FinishJobs.Count == 0)
                    {
                        s.Finishing = false;
                        return;
                    }
                    job = s.FinishJobs[0];
                    s.FinishJobs.RemoveAt(0);
                }
                try { FinishState(s, job, s.Cts.Token); }
                catch (Exception ex) when (ex is OperationCanceledException || s.Ended) { }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, "Ground tiles for territory {Territory} could not be finished", s.Territory);
                    lock (s.Gate)
                        if (job.Meshes == null && ReferenceEquals(job.Zone.Inputs, s.LiveInputs ?? s.State.Inputs)) s.PendingJumps.Clear();
                }
            }
        }
        finally { Thread.CurrentThread.Priority = priority; }
    }

    private void FinishState(Session s, FinishJob job, CancellationToken cancel)
    {
        var watch = Stopwatch.StartNew();
        var store = s.Store!;
        if (job.Meshes is { } built)
        {
            var saved = store.Save(built.ToDictionary(tile => tile, tile => new SavedTile(job.Zone.Entries[tile],
                job.Zone.Meshes.GetValueOrDefault(tile) is { PolyCount: > 0 } mesh ? mesh : null, false)), null, s.SavedStates, cancel);
            Svc.Log.Information("Saved {Count} of {Built} new ground tiles for territory {Territory}", saved, built.Count, s.Territory);
            return;
        }
        Dictionary<(int X, int Z), SavedTile>? results = null;
        using (var layer = store.OpenLayer())
        {
            var waves = store.ReadWaves();
            SavedTile? Known((int X, int Z) tile, TileEntry inputs) => store.Find(layer, tile, inputs, waves);
            if (!FinishedTiles.Covered(job.Zone, s.Seeds, s.State.SupportsFlight, Known))
            {
                results = FinishedTiles.Build(job.Zone, s.Seeds, s.State.SupportsFlight, Known,
                    s.JumpWorkers, cancel, out var generated);
                var saved = 0;
                try { saved = store.Save(results, waves, s.SavedStates, cancel); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Svc.Log.Warning(ex, "Ground state for territory {Territory} could not be saved", s.Territory);
                }
                Svc.Log.Information("Finished ground state for territory {Territory}: jumps of {Generated} tiles generated, {Saved} tiles saved, {Seconds} s",
                    s.Territory, generated, saved, Fmt(watch.Elapsed.TotalSeconds, "F1"));
            }
        }
        using var latest = store.OpenLayer();
        var best = new List<((int X, int Z) Tile, NavTile Mesh)>();
        foreach (var (tile, inputs) in job.Zone.Entries)
            if (job.Zone.Meshes.GetValueOrDefault(tile) is { PolyCount: > 0 } &&
                (store.Find(latest, tile, inputs) is { Jumps: true } known ? known.Mesh : results?.GetValueOrDefault(tile).Mesh) is { } mesh)
                best.Add((tile, mesh));
        if (PublishLive(s, current => best.FindAll(t => current.GetValueOrDefault(t.Tile) is not { } old || !old.Transfers.SameAs(t.Mesh.Transfers)),
            true, cancel, s.PendingJumps.Clear, job.Zone)) CountJumps(s);
    }

    private void CountJumps(Session s)
    {
        if (current is not { } snapshot) return;
        var totals = TransferTotals.Count(snapshot.World);
        lock (s.Gate) s.Totals = totals;
    }
}
