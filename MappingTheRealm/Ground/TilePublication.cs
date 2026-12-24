using System.Collections.Generic;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed class TilePublication(int x0, int z0, int x1, int z1)
{
    internal readonly record struct Counts(int Meshes, int Done);
    private struct Order
    {
        public int Mesh;
        public int Done;
    }

    private readonly Order[] order = x1 < x0 || z1 < z0 ? [] : new Order[(x1 - x0 + 1) * (z1 - z0 + 1)];
    private int meshes;
    internal int Done { get; private set; }
    internal Counts Published { get; private set; }

    private ref Order At((int X, int Z) tile) => ref order[(tile.Z - z0) * (x1 - x0 + 1) + tile.X - x0];

    internal void RecordMesh((int X, int Z) tile)
    {
        ref var entry = ref At(tile);
        if (entry.Mesh == 0) entry.Mesh = ++meshes;
    }

    internal void RecordDone((int X, int Z) tile)
    {
        ref var entry = ref At(tile);
        if (entry.Done == 0) entry.Done = ++Done;
    }

    internal Counts Capture() => new(meshes, Done);
    internal void Publish(Counts counts) => Published = counts;

    internal bool Covers(IReadOnlyCollection<(int X, int Z)> tiles, bool meshOnly)
    {
        if (tiles is (int X, int Z)[] array)
        {
            foreach (var tile in array)
                if (!Ready(tile, meshOnly)) return false;
        }
        else
        {
            foreach (var tile in tiles)
                if (!Ready(tile, meshOnly)) return false;
        }
        return true;
    }

    private bool Ready((int X, int Z) tile, bool meshOnly)
    {
        if (tile.X < x0 || tile.X > x1 || tile.Z < z0 || tile.Z > z1)
            return true;
        ref var entry = ref At(tile);
        return meshOnly ? entry.Mesh != 0 && entry.Mesh <= Published.Meshes
            : entry.Done != 0 && entry.Done <= Published.Done;
    }
}
