using MappingTheRealm.IO;
using System.IO;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Threading;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    private static FishingFile.Stand[] PrepareFishing(Session s, MeshSnapshot? snapshot, FishingBuildActivity? activity,
        out bool wroteCache, CancellationToken cancel)
    {
        wroteCache = false;
        cancel.ThrowIfCancellationRequested();
        if (s.CacheFailed || s.Failed.Count != 0 || !File.Exists(s.CacheFile))
            throw new InvalidOperationException("Fishing requires a completed ground cache for the current zone.");
        if (EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(s.Territory) is not { } territory)
            return [];
        var scene = new FishingScene(s.SceneMeshes!, s.Store?.StateOf(s.SceneMeshes!) ?? []);
        var missionFishing = territory.TerritoryIntendedUse.RowId == 60;
        if (activity != null)
        {
            var spots = FishingAreas.ReadTerritorySpots(territory);
            if (spots.Length == 0 && !FishingAreas.HasMissionWater(s.State.Inputs)) return [];
            var watch = Stopwatch.StartNew();
            if (FishingAreas.Update(s.CacheFile, s.Territory, s.State.Hash, spots, s.State.Inputs, cancel, activity: activity, scene: scene) is { } count)
            {
                wroteCache = true;
                Svc.Log.Information("Fishing cache for territory {Territory}: {Polygons} polygon references, {Seconds} s",
                    s.Territory, count, Fmt(watch.Elapsed.TotalSeconds, "F2"));
            }
            activity.Stage("Preparing fishing stands");
        }
        var timer = Stopwatch.StartNew();
        try
        {
            var stands = FishingPreview.LoadOrBuild(s.CacheFile, s.Territory, s.State.Inputs, snapshot, cancel, out var built,
                missionFishing, allowBuild: activity != null, activity: activity, scene: scene);
            if (built)
            {
                wroteCache = true;
                Svc.Log.Information("Fishing stands for territory {Territory}: {Stands} cast-checked positions, {Seconds} s",
                    s.Territory, stands.Length, Fmt(timer.Elapsed.TotalSeconds, "F2"));
            }
            return stands;
        }
        catch (Exception ex) when (activity == null && (ex is IOException or InvalidDataException))
        {
            return [];
        }
    }

    private static FishingFile.Stand[] RunFishingBuild(Session s, MeshSnapshot? snapshot, FishingBuildActivity activity, CancellationToken cancel)
    {
        try
        {
            var stands = PrepareFishing(s, snapshot, activity, out var wroteCache, cancel);
            activity.Finish(stands.Length == 0 ? "No fishing stands found" :
                $"Fishing {(wroteCache ? "build complete" : "cache reused")} · {stands.Length:N0} stands");
            var progress = activity.Progress;
            Svc.Log.Information("{Status} for territory {Territory} in {Seconds} s", progress.Stage, s.Territory, Fmt(progress.Seconds, "F2"));
            return stands;
        }
        catch (OperationCanceledException)
        {
            activity.Finish("Fishing build stopped");
            throw;
        }
        catch (Exception)
        {
            activity.Finish("Fishing build failed. See log.");
            throw;
        }
    }

    private static Task<FishingFile.Stand[]> StartFishing(Session s, MeshSnapshot? snapshot, bool build, bool refresh = false)
    {
        lock (s.Gate)
        {
            if (s.Ended) return Task.FromCanceled<FishingFile.Stand[]>(new CancellationToken(true));
            if (s.FishingPreviewTask is { } previous && (!build || s.FishingBuildRequested && !previous.IsFaulted &&
                !previous.IsCanceled && (!refresh || !previous.IsCompleted)))
                return previous;
            s.FishingBuildRequested |= build;
            var token = s.Cts.Token;
            var activity = build ? new FishingBuildActivity(s.Territory) : null;
            s.FishingActivity = activity;
            var task = Task.Run(() => activity is { } work ? RunFishingBuild(s, snapshot, work, token) :
                PrepareFishing(s, snapshot, null, out _, token), token);
            s.FishingPreviewTask = task;
            _ = task.ContinueWith(failed => Svc.Log.Warning(failed.Exception, "Fishing cache for territory {Territory} could not be prepared", s.Territory),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return task;
        }
    }

    internal FishingBuildActivity.Snapshot? FishingProgress => session?.FishingActivity?.Progress;
    internal FishingBuildActivity.Snapshot? BackgroundFishingProgress => prebuild?.FishingActivity?.Progress ?? lastBackgroundFishing;

    internal Task<FishingFile.Stand[]>? RequestFishing(uint territory, bool refresh = false)
    {
        var active = session;
        if (active is not { CacheFinished: true } || active.Territory != territory || GenerationState != BuildState.Ready)
            return null;
        return active.Total > 0 ? StartFishing(active, current, build: true, refresh: refresh) : Task.FromResult(Array.Empty<FishingFile.Stand>());
    }

    internal void UpdateAutomaticFishing()
    {
        if (NavigationPreferences.Current.Ground.AutoBuildFishing && session is { Total: > 0 } active && !active.FishingBuildRequested)
            _ = RequestFishing(active.Territory);
    }

    internal Task<FishingFile.Stand[]>? GetFishingPreview(uint? territory = null)
    {
        var active = session;
        return active != null && (territory == null || active.Territory == territory) ? active.FishingPreviewTask : null;
    }
}
