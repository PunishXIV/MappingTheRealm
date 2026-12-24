using MappingTheRealm.Navigation.NavVolume;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal sealed class FlightPreview
{
    private readonly VoxelMap.Tile root;
    private readonly (int branches, int leaves)[] totals;
    private readonly string[] labels;
    private CultureInfo? culture;
    private (ulong voxel, bool empty) lastPlayer;
    internal int BoxCount { get; private set; }
    internal Dictionary<VoxelMap.Tile, (int first, int count)> Ranges { get; } = [];
    internal List<(Vector3 min, Vector3 max, int first, int count)> Chunks { get; } = [];

    internal FlightPreview(VoxelMap volume)
    {
        root = volume.RootTile;
        totals = new (int, int)[volume.Levels.Length];
        labels = new string[totals.Length + 1];
        Count(root);
    }

    internal ReadOnlySpan<string> Describe((ulong voxel, bool empty) player)
    {
        var current = CultureInfo.CurrentCulture;
        bool refresh = !ReferenceEquals(current, culture);
        if (refresh)
        {
            for (int i = 0; i < totals.Length; i++)
            {
                var grid = root.Owner.Levels[i];
                var (branches, leaves) = totals[i];
                labels[i + 1] = $"Level {i}: {branches} subdivided, {leaves} leaves, size={grid.CellSize:f3}, nc={grid.NumCellsX}x{grid.NumCellsY}x{grid.NumCellsZ}";
            }
            culture = current.IsReadOnly ? current : null;
        }
        if (refresh || player != lastPlayer)
        {
            labels[0] = $"Player's voxel: {player.voxel:X} (empty={player.empty})";
            lastPlayer = player;
        }
        return labels;
    }

    private void Count(VoxelMap.Tile tile)
    {
        Span<ushort> slots = tile.LevelDesc.NumCellsTotal == 512 ? stackalloc ushort[512] : tile.Contents;
        if (slots.Length == 512) tile.CopyCells(slots);
        var (leaves, boxes) = CountSlots(slots, tile.HasBricks);
        ref var total = ref totals[tile.Level];
        int bricks = tile.BrickMasks.Length;
        total.leaves += leaves + bricks;
        total.branches += tile.Children.Length + bricks;
        BoxCount += boxes;
        foreach (var child in tile.Children)
            Count(child);
    }

    internal static (int leaves, int boxes) CountSlots(ReadOnlySpan<ushort> slots, bool bricks)
    {
        int leaves = 0, boxes = 0;
        if (Vector.IsHardwareAccelerated && slots.Length <= ushort.MaxValue)
        {
            var terminal = new Vector<ushort>(VoxelMap.VoxelIdMask);
            var threshold = new Vector<ushort>(bricks ? VoxelMap.VoxelOccupiedBit : ushort.MaxValue);
            var leafCounts = Vector<ushort>.Zero;
            var boxCounts = Vector<ushort>.Zero;
            while (slots.Length >= Vector<ushort>.Count)
            {
                var codes = new Vector<ushort>(slots);
                leafCounts -= Vector.Equals(codes & terminal, terminal);
                boxCounts -= Vector.GreaterThanOrEqual(codes, threshold);
                slots = slots[Vector<ushort>.Count..];
            }
            leaves = Vector.Sum(leafCounts);
            boxes = Vector.Sum(boxCounts);
        }
        foreach (ushort code in slots)
        {
            if ((code & VoxelMap.VoxelIdMask) == VoxelMap.VoxelIdMask)
                ++leaves;
            if (code == ushort.MaxValue || (bricks && code >= VoxelMap.VoxelOccupiedBit))
                ++boxes;
        }
        return (leaves, boxes);
    }

    internal void Emit(Action<Vector3, Vector3, Vector4> write)
    {
        Ranges.Clear();
        Chunks.Clear();
        int next = 0;
        Visit(root);

        void Visit(VoxelMap.Tile tile)
        {
            int first = next;
            for (int slot = 0; slot < tile.LevelDesc.NumCellsTotal; ++slot)
            {
                ushort code = tile.CellCode(slot);
                if (code < VoxelMap.VoxelOccupiedBit)
                    continue;
                if (code != ushort.MaxValue && !tile.HasBricks)
                {
                    Visit(tile.Subdivision[code & VoxelMap.VoxelIdMask]);
                    continue;
                }

                var cell = tile.LevelDesc.IndexToVoxel((ushort)slot);
                var (min, max) = tile.CalculateSubdivisionBounds(cell);
                write(min, max, new Vector4(code == ushort.MaxValue ? 0.7f : 0.4f));
                if (!tile.HasBricks)
                    Chunks.Add((min, max, next, 1));
                ++next;
            }
            if (next == first)
                return;
            Ranges[tile] = (first, next - first);
            if (tile.HasBricks)
                Chunks.Add((tile.BoundsMin, tile.BoundsMax, first, next - first));
        }
    }
}
