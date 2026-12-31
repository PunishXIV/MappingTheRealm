using System.Linq;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.IO;
using System.IO;
using System.Numerics;
using System.Collections.Generic;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    private static void LoadAndStart(Session s)
    {
        try
        {
            ReadMode(s);
            Load(s);
            if (s.CacheOnly && !GroundTiles.CanLoadWithoutBuilding(s.State.Inputs, s.CandidateEntries, s.X0, s.Z0,
                s.X1, s.Z1, s.WithJumps, s.JumpsComplete, s.Fingerprints, s.Cts.Token, s.Store))
            {
                s.CacheMiss = true;
                return;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (s.CacheOnly)
        {
            s.CacheMiss = true;
            Svc.Log.Warning(ex, "Ground cache validation failed in T{Territory}", s.Territory);
            return;
        }
        finally
        {
            lock (s.Gate)
            {
                s.Loading = false;
                s.LoadedSeconds = s.Clock.Elapsed.TotalSeconds;
            }
        }
        if (s.Cts.IsCancellationRequested)
            return;
        for (var i = 1; i < s.Threads.Count; i++)
            if (s.Threads[i] == s.Coordinator) s.Threads[i].Start(s);
            else s.Threads[i].Start();
    }

    private static void ReadMode(Session s)
    {
        if (!s.WithJumps) return;
        try
        {
            var found = ReadSeeds(s.SeedFile, s.Territory);
            if (found.Count == 0)
            {
                s.ModeReason = "no arrival seeds";
                Svc.Log.Information("Ground reachable mode unavailable for territory {Territory}: no arrival seeds; full transfers", s.Territory);
                return;
            }
            s.Seeds = [.. found.Select(seed => seed.Position), .. s.State.GateSides];
            s.SceneHash = GroundTiles.SeedHash(s.State.Hash, s.Seeds, s.State.SupportsFlight);
            s.Reachable = true;
            s.ModeReason = "arrival seeds";
        }
        catch (Exception ex)
        {
            s.ModeReason = $"seed cache unavailable: {ex.GetType().Name}";
            Svc.Log.Warning(ex, "Ground reachable mode unavailable for territory {Territory}; full transfers", s.Territory);
        }
    }

    private static void Load(Session s)
    {
        if (s.IgnoreCache)
            return;
        var cancel = s.Cts.Token;
        try
        {
            using var guard = new MeshFileLock(s.CacheFile, cancel);
            if (ReadBase(s, s.IgnoreTransfers, out var entries, out var loaded, out var jumpsComplete, out var oldFormat, cancel) is not { } store)
                return;
            lock (s.Gate)
            {
                if (s.Ended)
                    return;
                foreach (var (tile, mesh) in loaded)
                {
                    s.Candidates.Add(tile, mesh);
                    s.CandidateEntries.Add(tile, entries[tile]);
                }
                s.OriginalEntryCount = entries.Count;
                s.JumpsComplete = jumpsComplete;
                s.RepackGround = oldFormat;
                s.Store = store;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Mesh cache {File} could not be loaded; building normally", Path.GetFileName(s.CacheFile));
        }
    }

    private static GroundStore? ReadBase(Session s, bool ignoreJumps, out Dictionary<(int X, int Z), TileEntry> entries,
        out Dictionary<(int X, int Z), NavTile?> loaded, out bool jumpsComplete, out bool oldFormat, System.Threading.CancellationToken cancel)
    {
        (entries, loaded, jumpsComplete, oldFormat) = ([], [], false, false);
        if (!File.Exists(s.CacheFile) || !File.Exists(s.TilesFile))
            return null;
        using var reader = ZoneFile.Open(File.OpenRead(s.CacheFile));
        if (reader.Header != GroundTiles.Header(s.Territory, s.State.Hash))
            return null;
        using var jumps = s.WithJumps && !ignoreJumps
            ? OpenJumps(s.JumpsFile, GroundTiles.TransferHeader(s.Territory, s.SceneHash)) : null;
        using (var stream = File.OpenRead(s.TilesFile))
            entries = TileReuse.ReadEntries(stream);
        loaded = GroundTiles.ReadCached(s.CacheFile, reader, entries, s.InRange, s.WithJumps, jumps,
            s.Workers, cancel, out jumpsComplete, out var mismatched);
        oldFormat = reader.Format is 1 or 2 && loaded.Count == reader.Tiles.Count;
        if (mismatched > 0)
            Svc.Log.Warning("Mesh cache {File}: rebuilding {Tiles} tiles that do not match their entries",
                Path.GetFileName(s.CacheFile), mismatched);
        var complete = entries.Count > 0 && (jumpsComplete || !s.WithJumps) && entries.Count ==
            (entries.Keys.Max(t => t.X) - entries.Keys.Min(t => t.X) + 1) * (entries.Keys.Max(t => t.Z) - entries.Keys.Min(t => t.Z) + 1);
        return NewStore(s, entries, loaded, complete);
    }

    private static GroundStore NewStore(Session s, Dictionary<(int X, int Z), TileEntry> entries,
        Dictionary<(int X, int Z), NavTile?> tiles, bool complete) =>
        new(s.CacheFile, GroundTiles.Header(s.Territory, s.State.Hash), GroundTiles.TransferHeader(s.Territory, s.SceneHash),
            entries, tiles, complete, error => Svc.Log.Warning(error, "Saved ground tiles for territory {Territory} could not be read", s.Territory));

    private static TileLayerReader? OpenJumps(string file, ZoneFileHeader header)
    {
        if (!File.Exists(file))
            return null;
        try
        {
            var jumps = TileLayerFile.Open(File.OpenRead(file));
            if (jumps.Kind == TileLayerKind.Jumps && jumps.Header == header)
                return jumps;
            jumps.Dispose();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            Svc.Log.Warning(ex, "Jump cache {File} could not be read; the zone's jumps are regenerated", Path.GetFileName(file));
        }
        return null;
    }

    private void SaveWalkingTiles(Session s)
    {
        if (s.IgnoreCache || s.CacheOnly) return;
        var store = s.Store is { } saved && (saved.Complete || s.OriginalEntryCount >= s.Total) ? saved : null;
        try
        {
            Dictionary<(int X, int Z), TileEntry> entries;
            Dictionary<(int X, int Z), NavTile?> meshes;
            lock (s.Gate)
            {
                entries = new(s.CandidateEntries);
                meshes = new(s.Candidates);
                var pending = new ulong[8];
                Array.Fill(pending, TileReuse.NoTransfers);
                foreach (var (tile, fingerprint) in s.Fingerprints)
                {
                    entries[tile] = new(fingerprint, s.MeshHashes[tile], pending);
                    meshes[tile] = s.Meshes[tile];
                }
            }
            if (store != null)
            {
                var added = store.Save(entries.ToDictionary(t => t.Key, t => new SavedTile(t.Value, meshes[t.Key], false)), null,
                    s.SavedStates, System.Threading.CancellationToken.None);
                if (added == 0) return;
                s.WalkingSaved = true;
                Svc.Log.Information("Saved {Count} new walking tiles for territory {Territory} before jumps finished; the base mesh stays unchanged",
                    added, s.Territory);
                return;
            }
            using var guard = new MeshFileLock(s.CacheFile, System.Threading.CancellationToken.None);
            if (!GroundTiles.WriteWalkingTiles(s.Folder, s.State.CacheKey,
                GroundTiles.Header(s.Territory, s.State.Hash), s.OriginalEntryCount, meshes, entries)) return;
            s.WalkingSaved = true;
            Svc.Log.Information("Saved {Count}/{Total} walking tiles for territory {Territory} before jumps finished",
                entries.Count, s.Total, s.Territory);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Could not save walking tiles for territory {Territory}", s.Territory);
        }
    }

    private static void RepackCache(Session s, System.Threading.CancellationToken cancel)
    {
        try
        {
            using var guard = new MeshFileLock(s.CacheFile, cancel);
            foreach (var path in new[] { s.TilesFile, s.WavesFile })
            {
                cancel.ThrowIfCancellationRequested();
                try { TileReuse.RepackSidecar(path, cancel); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    Svc.Log.Warning(ex, "Keeping the existing cache for {File}", Path.GetFileName(path));
                }
            }
            if (!s.RepackGround) return;
            var temp = s.CacheFile + $".{Guid.NewGuid():N}.repack.tmp";
            long before, after;
            try
            {
                using (var input = File.OpenRead(s.CacheFile))
                using (var reader = ZoneFile.Open(input))
                {
                    if (reader.Format is not (1 or 2) || reader.Header != GroundTiles.Header(s.Territory, s.State.Hash)) return;
                    before = input.Length;
                    using var output = File.Create(temp);
                    ZoneFile.Repack(reader, output, cancel);
                    after = output.Length;
                }
                cancel.ThrowIfCancellationRequested();
                GroundTiles.Publish(temp, s.CacheFile);
                Svc.Log.Information("Repacked ground for territory {Territory}: {Before} -> {After} bytes", s.Territory, before, after);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Keeping the existing mesh for {File}", Path.GetFileName(s.CacheFile));
        }
    }

    private void WriteCache(Session s)
    {
        try
        {
            List<(int X, int Z, NavTile? Tile)> tiles = [];
            Dictionary<(int X, int Z), TileEntry> entries;
            Dictionary<(int X, int Z), TileReuse.WaveEntry>? waves;
            lock (s.Gate)
            {
                entries = new(s.Entries);
                waves = s.WaveEntries;
                for (var z = s.Z0; z <= s.Z1; z++)
                    for (var x = s.X0; x <= s.X1; x++)
                        if (!s.Failed.Contains((x, z)))
                            tiles.Add((x, z, s.Tiles.GetValueOrDefault(TileBuilder.TileId(x, z))));
            }
            var header = GroundTiles.TransferHeader(s.Territory, s.SceneHash);
            using var guard = new MeshFileLock(s.CacheFile, s.Cts.Token);
            var groundHeader = GroundTiles.Header(s.Territory, s.State.Hash);
            var fresh = s.IgnoreCache || s.IgnoreTransfers;
            var store = s.Store is { Complete: true } && File.Exists(s.CacheFile) ? s.Store : null;
            try
            {
                store ??= ReadBase(s, false, out _, out _, out _, out _, s.Cts.Token);
            }
            catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or FormatException or ArgumentException)
            {
                Svc.Log.Warning(ex, "Invalid prior cache for {File}; saving the new snapshot", s.CacheFile);
            }
            if (!fresh && store is { Complete: true } && BeforeGameUpdate(s.CacheFile) != true)
            {
                s.Store = store;
                var withJumps = s.WithJumps && store.Transfers == header;
                var finished = tiles.Where(t => entries.ContainsKey((t.X, t.Z))).ToDictionary(t => (t.X, t.Z), t =>
                    new SavedTile(entries[(t.X, t.Z)], t.Tile, withJumps,
                        waves != null && waves.TryGetValue((t.X, t.Z), out var wave) ? wave : null));
                var saved = store.Save(finished, store.ReadWaves(), s.SavedStates, s.Cts.Token);
                lock (s.Gate) s.WaveEntries = null;
                Svc.Log.Information("Saved {Count} ground tiles of this state for territory {Territory}; the base mesh stays unchanged", saved, s.Territory);
                return;
            }
            if (waves == null && s.Reachable && store?.Transfers == header)
            {
                using var layer = store.OpenLayer();
                var prior = store.ReadWaves();
                waves = [];
                foreach (var (tile, entry) in entries)
                    if (store.Find(layer, tile, entry, prior)?.Wave is { } wave) waves.Add(tile, wave);
            }
            store?.Archive(entries, s.SavedStates, s.Cts.Token);
            GroundTiles.Write(s.Folder, s.State.CacheKey, groundHeader,
                s.WithJumps ? header : null, tiles, entries);
            if (waves is not null)
            {
                var tmp = s.WavesFile + ".tmp";
                using (var stream = File.Create(tmp))
                    TileReuse.WritePacked(stream, raw => TileReuse.WriteWaves(raw, header, waves));
                GroundTiles.Publish(tmp, s.WavesFile);
                lock (s.Gate) s.WaveEntries = null;
            }
            s.Store = NewStore(s, entries, tiles.ToDictionary(t => (t.X, t.Z), t => t.Tile), s.Failed.Count == 0);
        }
        catch (Exception ex)
        {
            s.CacheFailed = true;
            Svc.Log.Warning(ex, "Mesh cache {File} could not be written", Path.GetFileName(s.CacheFile));
        }
    }
}
