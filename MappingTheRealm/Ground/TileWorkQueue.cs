using System;
using System.Collections.Generic;
using System.Numerics;
using Tile = (int X, int Z);

namespace MappingTheRealm.Navigation.Terrain;

internal enum TileJob { Mesh, Transfers, Extended, Wave }

internal sealed class TileWorkQueue
{
    private readonly int x0, z0, width, height;
    private readonly float tileSize;
    private readonly (Tile Tile, float Distance)[] meshes;
    private int start, end;
    private readonly Queue<int> waves = new();
    private readonly Queue<Tile> transfers = new();
    private readonly Queue<Tile> extended = new();

    internal bool HasMeshes => start < end;
    internal int WaveCount => waves.Count;
    internal bool HasExtended => extended.Count != 0;

    internal TileWorkQueue(int x0, int z0, int x1, int z1, float tileSize, Vector3 player)
    {
        this.x0 = x0;
        this.z0 = z0;
        this.tileSize = tileSize;
        width = Math.Max(0, x1 - x0 + 1);
        height = Math.Max(0, z1 - z0 + 1);
        meshes = new (Tile, float)[width * height];
        for (int z = z0; z <= z1; z++)
            for (int x = x0; x <= x1; x++)
                meshes[end++].Tile = (x, z);
        Reorder(player);
    }

    private int Index(Tile tile) => (tile.Z - z0) * width + tile.X - x0;

    internal void Reorder(Vector3 player)
    {
        var position = new Vector2(player.X, player.Z);
        int count = 0;
        for (int i = start; i < end; i++)
        {
            var tile = meshes[i].Tile;
            var center = new Vector2((tile.X + 0.5f) * tileSize, (tile.Z + 0.5f) * tileSize);
            meshes[count++] = (tile, Vector2.DistanceSquared(center, position));
        }
        start = 0;
        end = count;
        meshes.AsSpan(0, end).Sort(static (a, b) => a.Distance.CompareTo(b.Distance));
    }

    private struct Neighborhood
    {
        public byte Arrivals;
        public bool Eligible;
    }

    private Neighborhood[]? neighborhoods;

    internal void MeshCompleted(Tile tile, bool success)
    {
        var cells = neighborhoods ??= new Neighborhood[width * height];
        cells[Index(tile)].Eligible = success;
        int x = tile.X - x0, z = tile.Z - z0;
        int lastX = Math.Min(x + 1, width - 1), lastZ = Math.Min(z + 1, height - 1);
        for (int row = Math.Max(z - 1, 0); row <= lastZ; row++)
        {
            int rows = SpanAt(row, height);
            for (int column = Math.Max(x - 1, 0); column <= lastX; column++)
            {
                ref var cell = ref cells[row * width + column];
                cell.Arrivals++;
                if (cell.Eligible && cell.Arrivals == rows * SpanAt(column, width))
                    transfers.Enqueue((x0 + column, z0 + row));
            }
        }

        static int SpanAt(int index, int size) => 1 + (index > 0 ? 1 : 0) + (index + 1 < size ? 1 : 0);
    }

    internal void EnqueueWave(int index) => waves.Enqueue(index);
    internal void EnqueueTransfers(Tile tile) => transfers.Enqueue(tile);
    internal void EnqueueExtended(Tile tile) => extended.Enqueue(tile);

    internal bool TryTake(bool normalComplete, out Tile tile, out TileJob kind)
    {
        kind = TileJob.Mesh;
        if (start < end)
        {
            tile = meshes[start++].Tile;
            return true;
        }
        if (waves.TryDequeue(out int index))
        {
            tile = (x0 + index % width, z0 + index / width);
            kind = TileJob.Wave;
            return true;
        }
        if (transfers.TryDequeue(out tile))
        {
            kind = TileJob.Transfers;
            return true;
        }
        if (normalComplete && extended.TryDequeue(out tile))
        {
            kind = TileJob.Extended;
            return true;
        }
        return false;
    }
}
