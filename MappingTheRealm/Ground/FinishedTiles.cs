using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Build;

namespace MappingTheRealm.Navigation.Terrain;

internal static class FinishedTiles
{
    private const float SceneryArea = 1000f;

    internal delegate SavedTile? Lookup((int X, int Z) tile, TileEntry inputs);

    internal static bool Covered(ZoneState zone, IReadOnlyList<Vector3> seeds, bool includeNarrowWalks, Lookup known)
    {
        var positions = Positions(zone);
        var temporary = GroundStore.NearTemporary(zone.Entries.Select(t => (t.Key, t.Value)));
        var waves = seeds.Count == 0 ? null : Start(zone, positions, seeds, includeNarrowWalks);
        for (var i = 0; i < positions.Length; i++)
        {
            if (Mesh(zone, positions[i]) == null) continue;
            if (known(positions[i], zone.Entries[positions[i]]) is not { Jumps: true, Mesh: { } mesh } saved || waves != null && saved.Wave == null)
            {
                if (temporary.Contains(positions[i])) continue;
                return false;
            }
            if (saved.Wave is { } wave) waves?.Preload(i, mesh.Transfers, wave.Processed);
        }
        return waves == null || waves.BeginWave().Tiles == 0 || waves.Jobs.All(job => temporary.Contains(positions[job.Tile]));
    }

    internal static Dictionary<(int X, int Z), SavedTile> Build(ZoneState zone, IReadOnlyList<Vector3> seeds, bool includeNarrowWalks,
        Lookup known, int workers, CancellationToken cancel, out int generated)
    {
        var positions = Positions(zone);
        var result = new Dictionary<(int X, int Z), SavedTile>(positions.Length);
        foreach (var tile in positions)
            if (Mesh(zone, tile) == null) result.Add(tile, new(zone.Entries[tile], null, false));
        if (seeds.Count == 0)
        {
            var missing = positions.Where(tile => Mesh(zone, tile) != null && known(tile, zone.Entries[tile]) is not { Jumps: true }).ToArray();
            var built = new NavTile[missing.Length];
            GroundTiles.ForEachTile(missing.Length, workers, n =>
            {
                var mesh = Mesh(zone, missing[n])!;
                var around = GroundTiles.Around(missing[n], tile => Mesh(zone, tile));
                var soup = GroundTiles.Soup(zone.Inputs, missing[n].X, missing[n].Z);
                var (normal, state) = GroundTiles.GenerateTransfers(soup, mesh, around, cancel);
                built[n] = mesh.WithTransfers(state.HasExtendedWork ? GroundTiles.GenerateExtendedTransfers(soup, mesh, around, state, cancel) : normal);
            }, cancel);
            for (var n = 0; n < missing.Length; n++) result.Add(missing[n], new(zone.Entries[missing[n]], built[n], true));
            generated = missing.Length;
            return result;
        }
        var waves = Start(zone, positions, seeds, includeNarrowWalks);
        CloseScenery(waves, zone.Inputs, workers, cancel);
        var saved = new TileReuse.WaveEntry?[positions.Length];
        for (var i = 0; i < positions.Length; i++)
            if (Mesh(zone, positions[i]) is { } mesh) saved[i] = Reusable(known(positions[i], zone.Entries[positions[i]]), mesh);
        var count = 0;
        while (waves.BeginWave().Tiles > 0)
        {
            cancel.ThrowIfCancellationRequested();
            var jobs = waves.Jobs.Select(job => job.Tile).ToArray();
            var links = new TileTransfers[jobs.Length];
            GroundTiles.ForEachTile(jobs.Length, workers, n =>
            {
                var i = jobs[n];
                if (saved[i]?.ForMask(waves.Mask(i)) is { } reused)
                {
                    links[n] = reused;
                    return;
                }
                Interlocked.Increment(ref count);
                var tile = positions[i];
                var soup = GroundTiles.Soup(zone.Inputs, tile.X, tile.Z);
                links[n] = GroundTiles.GenerateWaveTransfers(new BodyQueries(soup, new CollisionBvh(soup), GroundTiles.Body),
                    Mesh(zone, tile)!, GroundTiles.Around(tile, near => Mesh(zone, near)), waves.Mask(i), cancel);
            }, cancel);
            foreach (var n in Enumerable.Range(0, jobs.Length).OrderBy(n => jobs[n]))
                if (links[n].Count > 0) waves.AddResult(jobs[n], links[n]);
        }
        generated = count;
        var (_, final, _, _) = Filter(waves, positions, seeds, workers, cancel);
        for (var i = 0; i < positions.Length; i++)
            if (waves.Generated(i) is { } links)
                result.Add(positions[i], new(zone.Entries[positions[i]], final[i].Tile, true,
                    new(zone.Entries[positions[i]].Mesh, waves.Processed(i), links, waves.Batches(i))));
        return result;
    }

    internal static int CloseScenery(ReachableWaves waves, IReadOnlyList<SoupInput> inputs, int workers, CancellationToken cancel) =>
        !GroundTiles.HasMapArea(inputs) ? 0 : waves.CloseUnlandable(SceneryArea, workers,
            (tile, mesh, wanted) => GroundTiles.Unlandable(GroundTiles.Soup(inputs, tile.X, tile.Z), mesh, wanted), cancel);

    internal static List<((int X, int Z) Tile, NavTile Mesh)> WithoutScenery(ZoneState zone, IReadOnlyList<Vector3> seeds, bool includeNarrowWalks,
        List<((int X, int Z) Tile, NavTile Mesh)> changed, int workers, CancellationToken cancel)
    {
        if (seeds.Count == 0 || !GroundTiles.HasMapArea(zone.Inputs)) return changed;
        var next = new ZoneState(zone.Inputs, new(zone.Meshes), zone.Entries);
        foreach (var (tile, mesh) in changed) next.Meshes[tile] = mesh;
        var waves = Start(next, Positions(next), seeds, includeNarrowWalks);
        return CloseScenery(waves, zone.Inputs, workers, cancel) == 0 ? changed : changed.ConvertAll(t => (t.Tile, waves.WithoutClosed(t.Mesh)));
    }

    internal static TileReuse.WaveEntry? Reusable(SavedTile? known, NavTile mesh) =>
        known is { Wave: { } wave } saved && wave.Processed.Length == mesh.PolyCount && wave.MatchesInputs(saved.Entry) ? wave : null;

    internal static (NavTile?[] Raw, List<(int X, int Z, NavTile? Tile)> Final, PerchFilter.Result Perches, TransferSpanner.Result Spanner) Filter(
        ReachableWaves waves, (int X, int Z)[] positions, IReadOnlyList<Vector3> seeds, int workers, CancellationToken cancel)
    {
        var final = new List<(int X, int Z, NavTile? Tile)>(positions.Length);
        for (var i = 0; i < positions.Length; i++) final.Add((positions[i].X, positions[i].Z, waves.FinalTile(i)));
        var raw = final.Select(tile => tile.Tile).ToArray();
        var perches = PerchFilter.Run(final, seeds, workers);
        cancel.ThrowIfCancellationRequested();
        return (raw, final, perches, TransferSpanner.Run(final, cancel));
    }

    private static (int X, int Z)[] Positions(ZoneState zone) => [.. zone.Entries.Keys.OrderBy(tile => tile.Z).ThenBy(tile => tile.X)];

    private static NavTile? Mesh(ZoneState zone, (int X, int Z) tile) =>
        zone.Meshes.GetValueOrDefault(tile) is not { PolyCount: > 0 } mesh ? null :
        mesh.Transfers.Count == 0 ? mesh : mesh.WithTransfers(TileTransfers.Empty(mesh.PolyCount));

    private static ReachableWaves Start(ZoneState zone, (int X, int Z)[] positions, IReadOnlyList<Vector3> seeds, bool includeNarrowWalks)
    {
        var waves = new ReachableWaves(positions, seeds, GroundTiles.TileSize, GroundTiles.Settings.SeamHeightTolerance,
            GroundTiles.Body, includeNarrowWalks);
        waves.RequestAllMeshes();
        waves.CompleteMeshes([.. positions.Select(tile => Mesh(zone, tile))]);
        if (waves.RequestNearbyMeshes()) throw new InvalidDataException("All meshes were supplied but more were requested");
        return waves;
    }
}
