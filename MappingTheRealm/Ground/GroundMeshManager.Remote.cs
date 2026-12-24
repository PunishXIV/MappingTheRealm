using MappingTheRealm.Ground.Search;
using MappingTheRealm.IO;
using System.IO;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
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
        string path;
        if (flight)
        {
            var groups = new List<ExdZoneSharedGroup>();
            foreach (var group in row.ZoneSharedGroup.Value) groups.Add(group);
            var layout = SceneInputs.CacheKey(bg, key, [], SceneInputs.ZoneSharedGroupsAllDone(groups));
            path = Path.Combine(cacheFolder.FullName, layout + ".navmesh");
        }
        else
        {
            var baseKey = SceneInputs.BaseKey(SceneInputs.CacheKey(bg, key, [], []));
            path = GroundTiles.CacheFiles(cacheFolder.FullName, baseKey).Ground;
        }
        if (!File.Exists(path)) return null;
        var version = Path.Combine(Svc.Data.GameData.DataPath.FullName, "..", "ffxivgame.ver");
        return File.Exists(version) && File.GetLastWriteTimeUtc(path) >= File.GetLastWriteTimeUtc(version) ? path : null;
    }
}
