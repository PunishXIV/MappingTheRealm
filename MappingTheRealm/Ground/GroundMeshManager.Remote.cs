using MappingTheRealm.Ground.Search;
using MappingTheRealm.IO;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    internal uint? WalkingWindow => remoteGround.LoadedTerritory;

    private readonly RemoteGround remoteGround = new();

    internal RemoteGround RemoteWindow => remoteGround;

    internal (string Path, ZoneFileHeader Header, float SeamTolerance)? RemoteCache(uint territory, CancellationToken token)
    {
        var path = RemoteCachePath(territory, flight: false, token);
        if (path == null) return default;
        var baseKey = Path.GetFileNameWithoutExtension(path);
        var header = GroundTiles.Header(territory, GroundTiles.SceneHash(baseKey, TerritoryRules.Version));
        return (path, header, GroundTiles.Settings.SeamHeightTolerance);
    }

    private readonly NavVolume.FlightTileCache remoteFlightTiles = new();
    private readonly ConcurrentDictionary<uint, (SceneDefinition Scene, List<SoupInput> Inputs)> remoteDoorLayouts = new();
    private readonly ConcurrentDictionary<string, (DateTime Map, DateTime Sidecar, bool Valid)> remoteDoorChecks = new();

    internal NavVolume.RemoteFlight? OpenRemoteFlight(uint territory, CancellationToken token)
    {
        var path = RemoteCachePath(territory, flight: true, token);
        return path == null ? null : new(new FileInfo(path), TerritoryRules.Version, remoteFlightTiles, token);
    }

    internal async Task PrefetchZoneAsync(uint territory, CancellationToken token)
    {
        try
        {
            foreach (bool flight in new[] { true, false })
            {
                var path = RemoteCachePath(territory, flight, token);
                if (path == null) continue;
                using var input = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
                await input.CopyToAsync(Stream.Null, 128 * 1024, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Svc.Log.Debug(ex, "Zone prefetch skipped for T{Territory}", territory); }
    }

    private string? RemoteCachePath(uint territory, bool flight, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(territory) is not { } row) return null;
        var bg = row.Bg.ToString();
        if (string.IsNullOrEmpty(bg)) return null;
        var lvb = Svc.Data.GetFile($"bg/{bg}.lvb")?.Data;
        if (lvb == null) return null;
        var (key, filterTerritory) = SceneInputs.FindFilterKey(lvb, territory, 0, 0, requireUnique: true);
        if (filterTerritory != territory) return null;
        var groups = new List<ExdZoneSharedGroup>();
        foreach (var group in row.ZoneSharedGroup.Value) groups.Add(group);
        var zoneGroups = SceneInputs.ZoneSharedGroupsAllDone(groups);
        string path;
        if (flight)
        {
            var layout = SceneInputs.CacheKey(bg, key, [], zoneGroups);
            path = Path.Combine(cacheFolder.FullName, layout + ".navmesh");
        }
        else
        {
            var baseKey = SceneInputs.BaseKey(SceneInputs.CacheKey(bg, key, [], []));
            path = GroundTiles.CacheFiles(cacheFolder.FullName, baseKey).Ground;
        }
        if (!File.Exists(path)) return null;
        if (BeforeGameUpdate(path) != false) return null;
        try
        {
            var doors = remoteDoorLayouts.GetOrAdd(territory, _ =>
            {
                var read = SceneFiles.CacheLayoutReads(static file => Svc.Data.GetFile(file)?.Data);
                var layout = SceneFiles.Fill(territory, row.ContentFinderCondition.RowId, key, [], zoneGroups, read);
                var scene = new SceneDefinition { TerritoryID = territory };
                scene.ApplyDoorStates([], [], layout.RaisedDoorLeaves);
                return (scene, scene.RaisedDoorLeaves.Count == 0 ? [] : SceneSoup.From(new SceneExtractor(scene, read),
                    new(new(float.MinValue), new(float.MaxValue))));
            });
            if (doors.Scene.RaisedDoorLeaves.Count == 0) return path;
            var mapTime = File.GetLastWriteTimeUtc(path);
            var sidecar = flight ? Path.ChangeExtension(path, ".colliders") : path + "tiles";
            var sidecarTime = File.GetLastWriteTimeUtc(sidecar);
            if (remoteDoorChecks.TryGetValue(path, out var checkedDoors) && checkedDoors.Map == mapTime && checkedDoors.Sidecar == sidecarTime)
                return checkedDoors.Valid ? path : null;
            var valid = flight ? TerritoryNavigation.HasRaisedDoorSnapshots(path, doors.Scene) : GroundHasRaisedDoors(sidecar, doors.Inputs);
            remoteDoorChecks[path] = (mapTime, sidecarTime, valid);
            return valid ? path : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool? BeforeGameUpdate(string path)
    {
        var version = Path.Combine(Svc.Data.GameData.DataPath.FullName, "..", "ffxivgame.ver");
        return File.Exists(version) ? File.GetLastWriteTimeUtc(path) < File.GetLastWriteTimeUtc(version) : null;
    }

    private static bool GroundHasRaisedDoors(string sidecar, List<SoupInput> inputs)
    {
        using var stream = GroundTiles.OpenShared(sidecar);
        var buffer = new List<FingerprintItem>();
        foreach (var (tile, entry) in TileReuse.ReadEntries(stream))
            foreach (var leaf in GroundTiles.Fingerprint(inputs, tile.X, tile.Z, buffer).Items)
                if (!entry.Fingerprint.Items.Any(item => item.Key == leaf.Key && item.Source == leaf.Source &&
                    TileReuse.WithinPose(item.Transform, leaf.Transform, 0.01f, 0.001f)))
                    return false;
        return true;
    }
}
