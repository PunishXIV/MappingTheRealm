using MappingTheRealm.Ground;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    private sealed record HousingPatch(MeshSnapshot Base, FurnitureCollision Live, List<(int, int)> Tiles,
        bool Jumps, MeshSnapshot Snapshot);

    internal MeshSnapshot? RouteSnapshot(string key, Vector3 from, Vector3 to, bool jumps, CancellationToken cancel,
        bool openGates = false)
    {
        if (session is not { Housing: true } s || Furniture is not { Exteriors.Count: > 0 } live)
            return openGates && session is { Housing: false } ? BuildOpenGates(key, cancel) : WalkSnapshot(key);

        var touched = GroundTiles.TouchedTiles(live.EndpointPlots(from, to), s.X0, s.Z0, s.X1, s.Z1);
        jumps &= s.WithJumps;
        MeshSnapshot basis;
        Dictionary<(int X, int Z), NavTile?> meshes;
        lock (s.Gate)
        {
            if (WalkSnapshot(key) == null || session != s || current == null || live != Furniture) return null;
            basis = current;
            if (touched.Count == 0) return WalkSnapshot(key);
            if (s.Patch is { } patch && ReferenceEquals(patch.Base, basis) && live == patch.Live &&
                (!jumps || patch.Jumps) && patch.Tiles.SequenceEqual(touched))
                return patch.Snapshot;
            meshes = new(s.Meshes);
            s.PlotCache ??= new();
        }

        List<SoupInput> inputs = [.. s.LiveInputs ?? s.State.Inputs, .. live.Exteriors];
        foreach (var (tile, mesh) in GroundTiles.RebuildTouched(inputs, touched, meshes, jumps,
            s.PlotCache, s.Workers, out _, out _, cancel))
            meshes[tile] = mesh;
        cancel.ThrowIfCancellationRequested();
        var builder = new WorldBuilder(GroundTiles.Settings.SeamHeightTolerance);
        builder.Add(meshes.Where(p => p.Value != null).Select(p => (p.Key, p.Value!)).ToList());
        if (builder.World == null || builder.Locator == null) return null;
        var (world, areas) = new GroundLinker().Apply(builder.World, builder.Locator, s.State.Links);
        var snapshot = basis with { World = world, Locator = builder.Locator, LinkAreas = areas };
        lock (s.Gate)
        {
            if (session != s || s.Ended || !ReferenceEquals(current, basis) || Furniture != live) return null;
            s.Patch = new(basis, live, touched, jumps, snapshot);
            return snapshot;
        }
    }
}
