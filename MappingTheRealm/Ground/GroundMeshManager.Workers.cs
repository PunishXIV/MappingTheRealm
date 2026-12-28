using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.IO;
using MappingTheRealm.Transfers;
using System.IO;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Collections.Generic;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    private static bool Take(Session s, bool meshOnly, out (int X, int Z) tile, out TileJob kind)
    {
        lock (s.Gate)
            while (!s.Ended)
            {
                if ((!meshOnly || s.Jobs.HasMeshes) && s.Jobs.TryTake(s.NormalReadySeconds >= 0, out tile, out kind))
                    return true;
                if ((!s.Reachable && s.NormalReady == s.Total && !s.Jobs.HasExtended) ||
                    (s.Reachable && s.Publication.Done == s.Total))
                    break;
                Monitor.Wait(s.Gate, 200);
            }
        (tile, kind) = (default, TileJob.Mesh);
        return false;
    }

    private void Coordinate(object? state)
    {
        var s = (Session)state!;
        if (!s.Reachable) return;
        try
        {
            var cancel = s.Cts.Token;
            var positions = new (int X, int Z)[s.Total];
            var meshes = new NavTile?[s.Total];
            var completeCache = !s.IgnoreCache;
            var changed = new List<(int X, int Z)>();
            var meshHashes = new ulong[s.Total];
            lock (s.Gate)
            {
                while (!s.Ended && s.Meshes.Count != s.Total) Monitor.Wait(s.Gate);
                if (s.Ended) return;
                var i = 0;
                for (var z = s.Z0; z <= s.Z1; z++)
                    for (var x = s.X0; x <= s.X1; x++, i++)
                    {
                        var tile = (x, z);
                        positions[i] = tile;
                        meshes[i] = s.Meshes[tile];
                        meshHashes[i] = s.MeshHashes.GetValueOrDefault(tile, TileReuse.Absent);
                        if (s.Failed.Contains(tile) || !s.CandidateEntries.TryGetValue(tile, out var entry) ||
                            !s.Fingerprints.TryGetValue(tile, out var fingerprint))
                            completeCache = false;
                        else if (!TileReuse.Matches(entry.Fingerprint, fingerprint))
                            changed.Add(tile);
                    }
                completeCache &= s.JumpsComplete && s.OriginalEntryCount == s.Total;
            }
            Dictionary<(int X, int Z), NavTile?>? patched = null;
            var adjacentUpdates = 0;
            if (GroundTiles.CanPatchDuty(s.Total, changed.Count, completeCache, s.State.IsDuty, s.Prebuild))
            {
                try
                {
                    var updates = GroundTiles.RebuildTouched(s.State.Inputs, changed, s.Candidates, true,
                        s.LiveCache, s.Workers, out _, out var reused, cancel, s.Meshes);
                    patched = new(s.Candidates);
                    foreach (var (tile, mesh) in updates)
                    {
                        patched[tile] = mesh.PolyCount == 0 ? null : mesh;
                        if (!changed.Contains(tile)) adjacentUpdates++;
                    }
                    Svc.Log.Information("Ground duty refresh T{Territory}: {Changed} changed tiles, {Updates} updated, {Reused} transfer sets reused",
                        s.Territory, changed.Count, updates.Count, reused);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    patched = null;
                    Svc.Log.Warning(ex, "Local duty refresh failed in T{Territory}, checking reachability", s.Territory);
                }
            }
            if (completeCache && changed.Count == 0 || patched != null)
            {
                lock (s.Gate)
                {
                    for (var i = 0; i < positions.Length; i++)
                    {
                        var tile = positions[i];
                        var cached = (patched ?? s.Candidates)[tile];
                        s.StoreMesh(tile, cached);
                        s.Entries[tile] = s.CandidateEntries[tile];
                        s.Publication.RecordDone(tile);
                        if (cached is not null) { s.Tiles[cached.Id] = cached; s.Fresh.Add((tile, cached)); }
                    }
                    s.LocalPatch = patched != null;
                    s.Rebuilt = changed.Count;
                    s.MeshOnly = adjacentUpdates;
                    s.Built = s.Rebuilt + s.MeshOnly;
                    s.ReusedAll = s.Loaded = s.Total - s.Built;
                    s.SnappedSeeds = -1;
                    s.NormalReady = s.Total;
                    s.ExtendedSeconds = s.Clock.Elapsed.TotalSeconds;
                    Monitor.PulseAll(s.Gate);
                }
                s.Signal.Set();
                return;
            }
            var waves = new ReachableWaves(positions, s.Seeds, GroundTiles.TileSize,
                GroundTiles.Settings.SeamHeightTolerance, GroundTiles.Body, includeNarrowWalks: s.State.SupportsFlight);
            waves.RequestAllMeshes();
            waves.CompleteMeshes(meshes);
            var inputs = new TileEntry[positions.Length];
            var reusable = new TileReuse.WaveEntry?[positions.Length];
            var prior = ReadWaveCache(s);
            Span<(int X, int Z)> adjacent = stackalloc (int X, int Z)[8];
            for (int i = 0; i < positions.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var tile = positions[i];
                if (s.Failed.Contains(tile)) continue;
                GroundTiles.Neighbours(tile.X, tile.Z, adjacent);
                var hashes = new ulong[8];
                for (int n = 0; n < hashes.Length; n++)
                    hashes[n] = s.MeshHashes.GetValueOrDefault(adjacent[n], TileReuse.Absent);
                inputs[i] = new(s.Fingerprints[tile], meshHashes[i], hashes);
                if (meshes[i] is not { } mesh) continue;
                if (prior != null && prior.TryGetValue(tile, out var saved) &&
                    saved.Processed.Length == mesh.PolyCount && saved.MatchesInputs(inputs[i]))
                    reusable[i] = saved;
                else if (s.RestoredWaves.TryGetValue(tile, out var restored) &&
                    restored.Processed.Length == mesh.PolyCount && restored.MatchesInputs(inputs[i]))
                    reusable[i] = restored;
            }
            try
            {
                if (waves.RequestNearbyMeshes()) throw new InvalidDataException("All meshes were supplied but more were requested");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Svc.Log.Warning(ex, "Ground reachable waves unavailable for territory {Territory}; full transfers", s.Territory);
                lock (s.Gate)
                {
                    s.Reachable = false;
                    s.ModeReason = $"seed snap failed: {ex.GetType().Name}";
                    s.SceneHash = s.State.Hash;
                    s.CandidateEntries.Clear();
                    for (var i = 0; i < positions.Length; i++)
                    {
                        var tile = positions[i];
                        if (s.Failed.Contains(tile)) continue;
                        s.Jobs.EnqueueTransfers(tile);
                    }
                    Monitor.PulseAll(s.Gate);
                }
                return;
            }
            if (!s.State.IsDuty && GroundTiles.HasMapArea(s.State.Inputs))
            {
                var closed = waves.CloseUnlandable(SceneryArea, s.Workers, cancel,
                    (tile, mesh, wanted) => GroundTiles.Unlandable(GroundTiles.Soup(s.State.Inputs, tile.X, tile.Z), mesh, wanted));
                Svc.Log.Information("Ground scenery for territory {Territory}: {Closed} large areas closed to jumps", s.Territory, closed);
            }
            lock (s.Gate) { s.Waves = waves; s.WaveMeshes = meshes; s.SnappedSeeds = waves.SnappedSeeds; }
            var waveClock = Stopwatch.StartNew();
            for (var wave = 0; ; wave++)
            {
                cancel.ThrowIfCancellationRequested();
                var watch = Stopwatch.StartNew();
                var (tileCount, polygons) = waves.BeginWave();
                if (tileCount == 0) break;
                lock (s.Gate)
                {
                    s.WaveNumber = wave;
                    s.WavePolygons += polygons;
                    foreach (var (i, _) in waves.Jobs)
                    {
                        if (s.Failed.Contains(positions[i])) continue;
                        if (reusable[i]?.ForMask(waves.Mask(i)) is { } result)
                        {
                            s.RecordWaveResult(i, result);
                            s.WaveReused++;
                        }
                        else s.Jobs.EnqueueWave(i);
                    }
                    s.WavePending = s.Jobs.WaveCount;
                    if (s.WavePending > 0) s.HasTileWork = true;
                    Monitor.PulseAll(s.Gate);
                    while (!s.Ended && s.WavePending != 0) Monitor.Wait(s.Gate);
                    if (s.Ended) return;
                }
                var newPieces = 0;
                for (var i = 0; i < positions.Length; i++)
                {
                    TileTransfers? result;
                    lock (s.Gate)
                    {
                        s.WaveResults.Remove(i, out result);
                    }
                    if (result is null || result.Count == 0) continue;
                    newPieces += waves.AddResult(i, result);
                    var final = waves.FinalTile(i);
                    if (final is null) continue;
                    lock (s.Gate) { s.StoreMesh(positions[i], final); s.Tiles[final.Id] = final; s.Fresh.Add((positions[i], final)); }
                }
                s.Signal.Set();
                Svc.Log.Debug("Ground wave {Wave}: {Tiles} tiles, {Polygons} polygons, {NewPieces} new pieces, {Seconds} s",
                    wave, tileCount, polygons, newPieces, Fmt(watch.Elapsed.TotalSeconds, "F3"));
                s.WaveNumber = wave + 1;
            }
            lock (s.Gate) s.WaveSeconds = waveClock.Elapsed.TotalSeconds;
            var output = new List<(int X, int Z, NavTile? Tile)>(positions.Length);
            for (var i = 0; i < positions.Length; i++) output.Add((positions[i].X, positions[i].Z, waves.FinalTile(i)));
            var beforeFilter = new NavTile?[positions.Length];
            for (var i = 0; i < positions.Length; i++) beforeFilter[i] = output[i].Tile;
            var perches = PerchFilter.Run(output, s.Seeds, s.JumpWorkers);
            cancel.ThrowIfCancellationRequested();
            var spanner = TransferSpanner.Run(output, cancel);
            Svc.Log.Information("Ground spanner for territory {Territory}: dropped {Dropped} of {Before} transfers, {NodeLimitHits} node limits, {Seconds} s",
                s.Territory, spanner.Dropped, spanner.Before, spanner.NodeLimitHits, Fmt(spanner.WallSeconds, "F1"));
            var savedJobs = new Dictionary<(int X, int Z), TileReuse.WaveEntry>(positions.Length);
            for (var i = 0; i < positions.Length; i++)
            {
                cancel.ThrowIfCancellationRequested();
                if (waves.Generated(i) is { } generated && !s.Failed.Contains(positions[i]))
                    savedJobs[positions[i]] = TileReuse.WaveEntry.Capture(inputs[i], waves.Processed(i),
                        generated, waves.Batches(i));
            }
            lock (s.Gate)
            {
                if (s.Ended) return;
                s.Perches = perches;
                s.WaveEntries = savedJobs;
                for (var i = 0; i < positions.Length; i++)
                {
                    var tile = positions[i];
                    var final = output[i].Tile;
                    s.StoreMesh(tile, final);
                    if (final is not null && !ReferenceEquals(beforeFilter[i], final))
                    { s.Tiles[final.Id] = final; s.Fresh.Add((tile, final)); }
                    s.Publication.RecordDone(tile);
                    if (s.Failed.Contains(tile)) continue;
                    if (s.CandidateEntries.TryGetValue(tile, out var cachedEntry) &&
                        TileReuse.Matches(cachedEntry.Fingerprint, s.Fingerprints[tile])) s.MeshOnly++;
                    else s.Rebuilt++;
                    s.Entries[tile] = inputs[i];
                }
                s.Built = s.MeshOnly + s.Rebuilt;
                s.NormalReady = s.Total;
                s.ExtendedSeconds = s.Clock.Elapsed.TotalSeconds;
                Monitor.PulseAll(s.Gate);
            }
            s.Signal.Set();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "Ground wave coordinator failed");
            End(s, failed: true);
        }
    }

    private static void Work(Session s, bool meshOnly)
    {
        var cancel = s.Cts.Token;
        var around = new List<NavTile>(8);
        var fingerprintBuffer = new List<FingerprintItem>();
        TileLayerReader? variants = null;
        bool checkedVariants = s.IgnoreCache;
        TileLayerReader? Variants()
        {
            if (!checkedVariants)
            {
                checkedVariants = true;
                variants = GroundVariants.Open(s.CacheFile, GroundTiles.Header(s.Territory, s.State.Hash));
            }
            return variants;
        }
        var moved = new List<(ulong Key, Matrix4x4 Cached)>();
        var neighbourHashes = new ulong[8];
        var neighbours = new (int X, int Z)[8];
        try
        {
            while (!cancel.IsCancellationRequested && Take(s, meshOnly, out var tile, out var kind))
            {
                NavTile? built = null;
                TileFingerprint fingerprint = default;
                Reuse reuse = Reuse.Rebuild;
                GapFillState? extendedState = null;
                var allocated = GC.GetAllocatedBytesForCurrentThread();
                if (kind == TileJob.Wave)
                {
                    TileTransfers? links = null;
                    try
                    {
                        NavTile mesh;
                        bool[] mask;
                        lock (s.Gate)
                        {
                            mesh = s.WaveMeshes![(tile.Z - s.Z0) * (s.X1 - s.X0 + 1) + tile.X - s.X0]!;
                            mask = s.Waves!.Mask((tile.Z - s.Z0) * (s.X1 - s.X0 + 1) + tile.X - s.X0);
                            around.Clear();
                            GroundTiles.Neighbours(tile.X, tile.Z, neighbours);
                            for (var n = 0; n < 8; n++)
                            {
                                var near = neighbours[n];
                                if (s.InRange(near) && s.WaveMeshes![(near.Z - s.Z0) * (s.X1 - s.X0 + 1) + near.X - s.X0] is { } next)
                                    around.Add(next);
                            }
                        }
                        var soup = Soup(s, tile.X, tile.Z);
                        var body = new BodyQueries(soup, new CollisionBvh(soup), GroundTiles.Body);
                        links = GroundTiles.GenerateWaveTransfers(body, mesh, around, mask, cancel);
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { return; }
                    catch (Exception ex)
                    {
                        Svc.Log.Error(ex, "Wave transfers of tile ({X},{Z}) of territory {Territory} failed", tile.X, tile.Z, s.Territory);
                        lock (s.Gate) s.Failed.Add(tile);
                    }
                    Interlocked.Add(ref s.WorkerBytes, GC.GetAllocatedBytesForCurrentThread() - allocated);
                    lock (s.Gate)
                    {
                        if (links != null) s.RecordWaveResult((tile.Z - s.Z0) * (s.X1 - s.X0 + 1) + tile.X - s.X0, links);
                        s.WavePending--;
                        Monitor.PulseAll(s.Gate);
                    }
                    continue;
                }
                ulong? validatedMeshHash = null;
                if (kind != TileJob.Mesh)
                {
                    NavTile? mesh;
                    NavTile? cachedMesh;
                    TileEntry? candidate;
                    lock (s.Gate)
                    {
                        mesh = s.Meshes[tile];
                        fingerprint = s.Fingerprints[tile];
                        candidate = s.CandidateEntries.TryGetValue(tile, out var entry) ? entry : null;
                        cachedMesh = s.Candidates.GetValueOrDefault(tile);
                        if (kind == TileJob.Extended)
                            (extendedState, reuse) = s.ExtendedStates[tile];
                        if (s.WithJumps)
                        {
                            around.Clear();
                            GroundTiles.Neighbours(tile.X, tile.Z, neighbours);
                            for (var n = 0; n < neighbours.Length; n++)
                            {
                                var neighbour = neighbours[n];
                                neighbourHashes[n] = s.MeshHashes.GetValueOrDefault(neighbour, TileReuse.Absent);
                                if (s.Meshes.TryGetValue(neighbour, out var next) && next != null)
                                    around.Add(next);
                            }
                        }
                        else
                            Array.Fill(neighbourHashes, TileReuse.NoTransfers);
                    }
                    try
                    {
                        if (kind == TileJob.Extended)
                        {
                            if (mesh != null)
                                built = mesh.WithTransfers(GenerateExtendedTransfers(s, tile, mesh, around, extendedState!, cancel));
                        }
                        else
                        {
                            reuse = s.WithJumps ? GroundTiles.Decide(candidate, fingerprint, neighbourHashes)
                                : candidate is { } entry && TileReuse.Matches(entry.Fingerprint, fingerprint) ? Reuse.All : Reuse.Rebuild;
                            if (reuse == Reuse.MeshOnly && s.Housing && s.WithJumps && !s.IgnoreTransfers && mesh != null)
                            {
                                try
                                {
                                    if (Variants() is { } archive && GroundVariants.RestoreHousingJumps(archive, tile,
                                        fingerprint, mesh, neighbourHashes, GroundTiles.TransferHeader(s.Territory, s.SceneHash)) is { } jumps)
                                    {
                                        cachedMesh = mesh.WithTransfers(jumps);
                                        reuse = Reuse.All;
                                    }
                                }
                                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException)
                                {
                                    Svc.Log.Warning(ex, "Ignoring invalid housing jumps for {Tile} in T{Territory}", tile, s.Territory);
                                }
                            }
                            if (reuse == Reuse.All)
                                built = cachedMesh;
                            else if (mesh != null)
                            {
                                if (s.WithJumps)
                                {
                                    s.HasTileWork = true;
                                    var result = GenerateTransfers(s, tile, mesh, around, cancel);
                                    built = mesh.WithTransfers(result.Normal);
                                    if (result.State.HasExtendedWork)
                                        extendedState = result.State;
                                }
                                else
                                    built = mesh.WithTransfers(TileTransfers.Empty(mesh.PolyCount));
                            }
                        }
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        built = mesh;
                        lock (s.Gate)
                            s.Failed.Add(tile);
                        if (kind == TileJob.Extended)
                            Svc.Log.Error(ex, "Extended transfers of tile ({X},{Z}) of territory {Territory} failed; normal transfers kept", tile.X, tile.Z, s.Territory);
                        else
                            Svc.Log.Error(ex, "Transfers of tile ({X},{Z}) of territory {Territory} failed; the tile has none", tile.X, tile.Z, s.Territory);
                    }
                }
                else
                {
                    try
                    {
                        if (!s.CacheOnly) fingerprint = GroundTiles.Fingerprint(s.State.Inputs, tile.X, tile.Z, fingerprintBuffer);
                        TileEntry entry;
                        NavTile? candidate;
                        bool hasCandidate;
                        lock (s.Gate)
                        {
                            if (s.CacheOnly) fingerprint = s.Fingerprints[tile];
                            hasCandidate = s.CandidateEntries.TryGetValue(tile, out entry);
                            candidate = s.Candidates.GetValueOrDefault(tile);
                        }
                        var matched = hasCandidate && TileReuse.Matches(entry.Fingerprint, fingerprint);
                        if (!matched)
                        {
                            try
                            {
                                if (Variants() is { } archive && GroundVariants.TryRestore(archive, tile, fingerprint,
                                    out entry, out candidate, out var job, s.Reachable && !s.IgnoreTransfers
                                        ? GroundTiles.TransferHeader(s.Territory, s.SceneHash) : null))
                                {
                                    lock (s.Gate)
                                    {
                                        s.CandidateEntries[tile] = entry;
                                        s.Candidates[tile] = candidate;
                                        s.JumpsComplete = false;
                                        if (job.HasValue) s.RestoredWaves[tile] = job.Value;
                                        s.RestoredVariants++;
                                    }
                                    matched = true;
                                }
                            }
                            catch (Exception ex) when (ex is not OperationCanceledException)
                            {
                                Svc.Log.Warning(ex, "Ignoring invalid ground variant {Tile} in T{Territory}", tile, s.Territory);
                            }
                        }
                        if (matched)
                        {
                            built = candidate?.WithTransfers(TileTransfers.Empty(candidate.PolyCount));
                            validatedMeshHash = entry.Mesh;
                            GuardMovedParts(s, entry.Fingerprint, fingerprint, moved);
                        }
                        else
                        {
                            s.HasTileWork = true;
                            var body = Soup(s, tile.X, tile.Z);
                            built = GroundTiles.BuildMesh(body, tile.X, tile.Z, cancel, out var buildTicks);
                            Interlocked.Add(ref s.BuildTicks, buildTicks);
                        }
                    }
                    catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        lock (s.Gate)
                            s.Failed.Add(tile);
                        Svc.Log.Error(ex, "Tile ({X},{Z}) of territory {Territory} failed; treated as empty", tile.X, tile.Z, s.Territory);
                    }
                }
                var meshHash = validatedMeshHash ?? (kind == TileJob.Mesh && built != null ? GroundTiles.MeshHash(built) : TileReuse.Absent);
                Interlocked.Add(ref s.WorkerBytes, GC.GetAllocatedBytesForCurrentThread() - allocated);
                lock (s.Gate)
                {
                    s.StoreMesh(tile, built);
                    if (kind == TileJob.Mesh)
                    {
                        if (!s.Failed.Contains(tile))
                        {
                            s.Fingerprints[tile] = fingerprint;
                            s.MeshHashes[tile] = meshHash;
                        }
                        if (built != null)
                        {
                            s.Tiles[built.Id] = built;
                            s.Polygons += built.PolyCount;
                            s.Fresh.Add((tile, built));
                        }
                        if (!s.Reachable)
                            s.Jobs.MeshCompleted(tile, !s.Failed.Contains(tile));
                        Monitor.PulseAll(s.Gate);
                        s.Signal.Set();
                        if (!s.Failed.Contains(tile))
                            continue;
                    }
                    if (kind == TileJob.Mesh || kind == TileJob.Transfers)
                    {
                        s.NormalReady++;
                        if (s.NormalReady == s.Total)
                            Monitor.PulseAll(s.Gate);
                    }
                    if (kind == TileJob.Transfers && extendedState != null && !s.Failed.Contains(tile))
                    {
                        s.ExtendedStates.Add(tile, (extendedState, reuse));
                        s.Jobs.EnqueueExtended(tile);
                        s.ExtendedTiles++;
                        if (built != null)
                        {
                            s.Tiles[built.Id] = built;
                            s.Fresh.Add((tile, built));
                        }
                        s.Signal.Set();
                        continue;
                    }
                    if (kind == TileJob.Extended)
                    {
                        s.ExtendedStates.Remove(tile);
                        if (s.ExtendedStates.Count == 0)
                            s.ExtendedSeconds = s.Clock.Elapsed.TotalSeconds;
                    }
                    s.Publication.RecordDone(tile);
                    if (kind != TileJob.Mesh && !s.Failed.Contains(tile))
                    {
                        if (reuse == Reuse.All)
                        {
                            s.ReusedAll++;
                            s.Loaded++;
                        }
                        else
                        {
                            s.Built++;
                            if (reuse == Reuse.MeshOnly) s.MeshOnly++;
                            else s.Rebuilt++;
                        }
                        s.Entries[tile] = !s.WithJumps && reuse == Reuse.All ? s.CandidateEntries[tile]
                            : GroundTiles.Entry(fingerprint, s.MeshHashes[tile], neighbourHashes);
                        if (built != null)
                        {
                            s.Tiles[built.Id] = built;
                            s.Fresh.Add((tile, built));
                        }
                    }
                }
                s.Signal.Set();
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, "Mesh worker failed");
        }
        finally { variants?.Dispose(); }
    }

    private static TileTransfers GenerateExtendedTransfers(Session s, (int X, int Z) tile, NavTile mesh, List<NavTile> around,
        GapFillState state, CancellationToken cancel)
    {
        var body = Soup(s, tile.X, tile.Z);
        var start = Stopwatch.GetTimestamp();
        var transfers = GroundTiles.GenerateExtendedTransfers(body, mesh, around, state, cancel);
        Interlocked.Add(ref s.BuildTicks, Stopwatch.GetTimestamp() - start);
        return transfers;
    }

    private static CollisionSoup Soup(Session s, int x, int z)
    {
        var start = Stopwatch.GetTimestamp();
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        var body = GroundTiles.Soup(s.State.Inputs, x, z);
        Interlocked.Add(ref s.SoupTicks, Stopwatch.GetTimestamp() - start);
        Interlocked.Add(ref s.SoupBytes, GC.GetAllocatedBytesForCurrentThread() - allocated);
        return body;
    }
}
