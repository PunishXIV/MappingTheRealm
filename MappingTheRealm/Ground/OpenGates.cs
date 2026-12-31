using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using MappingTheRealm.Ground;
using MappingTheRealm.Scene;

namespace MappingTheRealm.Navigation.Terrain;

internal static class OpenGates
{
    internal static List<((int X, int Z) Tile, NavTile Mesh)> Patch(IReadOnlyList<SoupInput> inputs,
        IReadOnlyDictionary<ColliderKey, ColliderSnapshot> colliders, IReadOnlyDictionary<(int X, int Z), NavTile?> meshes,
        int x0, int z0, int x1, int z1, GroundTiles.LiveCache cache, int workers, CancellationToken cancel,
        Func<IReadOnlyList<SoupInput>, (int X, int Z), SavedTile?>? stored = null)
    {
        var gates = new HashSet<ulong>();
        var areas = new List<(Vector2 Min, Vector2 Max)>();
        foreach (var (key, collider) in colliders)
            if (!key.BgPart && MaterialRules.Conditional(collider.State.MaterialId))
            {
                gates.Add(key.Id);
                areas.Add(collider.Area);
            }
        var touched = GroundTiles.TouchedTiles(areas, x0, z0, x1, z1);
        if (touched.Count == 0) return [];
        var open = inputs.Where(input => input.Instance.Source != InstanceSource.Collider || !gates.Contains(input.Instance.Key)).ToList();
        return GroundTiles.PrepareWalking(open, touched, meshes, areas, cache, workers, out _, cancel,
            stored == null ? null : tile => stored(open, tile)).Changed(meshes);
    }
}
