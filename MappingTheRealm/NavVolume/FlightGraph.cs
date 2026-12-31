using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using Face = MappingTheRealm.Navigation.NavVolume.VoxelMap.Face;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed partial class FlightGraph(VoxelMap map)
{
    private readonly List<ulong> _adjacent = [];
    private ulong _cachedParent = VoxelMap.InvalidVoxel;
    private ulong _cachedBits;

    public bool GroupBricks { get; set; } = true;

    private static ushort Slot(ulong cell, int depth) => (ushort)(cell >> (depth * VoxelMap.IndexLevelShift));

    private ulong Component(ulong leaf)
    {
        if (!GroupBricks)
            return 0;
        var bit = Slot(leaf, map.BrickLevel);
        if (bit == VoxelMap.IndexLevelMask)
            return 0;
        var parent = VoxelMap.TruncateIndex(leaf, map.BrickLevel - 1);
        if (_cachedParent == parent && (_cachedBits & (1UL << bit)) != 0)
            return _cachedBits;

        ulong bits = map.BrickComponent(leaf);
        if (bits != 0)
            (_cachedParent, _cachedBits) = (parent, bits);
        return bits;
    }

    private ulong First(ulong cell, ulong bits)
        => VoxelMap.EncodeSubIndex(cell, (ushort)BitOperations.TrailingZeroCount(bits), map.BrickLevel);

    public ulong Representative(ulong leaf)
    {
        var bits = Component(leaf);
        return bits == 0 ? leaf : First(leaf, bits);
    }

    internal (Vector3 Min, Vector3 Max) Bounds(ulong cell)
    {
        if (!GroupBricks || Slot(cell, map.BrickLevel) == VoxelMap.IndexLevelMask)
            return map.VoxelBounds(cell, 0);
        var corner = map.BrickOrigin(cell);
        var grid = map.Levels[map.BrickLevel];
        return (corner, corner + grid.CellSize * new Vector3(grid.NumCellsX, grid.NumCellsY, grid.NumCellsZ));
    }

    public (Vector3 Position, ulong Leaf) Approach(ulong cell, Vector3 origin)
    {
        ulong bits = Component(cell);
        if (bits == 0)
            return (VoxelSearch.FindClosestVoxelPoint(map, cell, origin), cell);

        var corner = map.BrickOrigin(cell);
        var grid = map.Levels[map.BrickLevel];
        var inset = new Vector3(VoxelSearch.ApproachInset);
        Span<Vector3> axis = stackalloc Vector3[4];
        for (int i = 0; i < grid.NumCellsX; ++i)
        {
            var (min, max) = grid.Bounds(corner, (i, i, i));
            axis[i] = Vector3.Clamp(origin, min + inset, max - inset);
        }

        float best = float.MaxValue;
        (Vector3, ulong) result = default;
        while (bits != 0)
        {
            ushort bit = (ushort)BitOperations.TrailingZeroCount(bits);
            bits &= bits - 1;
            var (x, y, z) = grid.IndexToVoxel(bit);
            var point = new Vector3(axis[x].X, axis[y].Y, axis[z].Z);
            float cost = (point - origin).LengthSquared();
            if (cost < best)
            {
                best = cost;
                result = (point, VoxelMap.EncodeSubIndex(cell, bit, map.BrickLevel));
            }
        }
        return result;
    }

    public ReadOnlySpan<ulong> Expand(ulong cell)
    {
        _adjacent.Clear();
        int depth = map.BrickLevel;
        while (depth >= 0 && Slot(cell, depth) == VoxelMap.IndexLevelMask)
            depth--;
        ulong bits = Component(cell);
        if (bits == 0)
        {
            foreach (ref readonly var face in map.Faces)
                Cross(cell, depth, face, ulong.MaxValue);
        }
        else
        {
            var parent = VoxelMap.TruncateIndex(cell, depth - 1);
            foreach (ref readonly var face in map.Faces)
            {
                ulong target = face.Transfer(bits);
                if (target != 0)
                    Cross(parent, depth - 1, face, target);
            }
        }

        var ids = CollectionsMarshal.AsSpan(_adjacent);
        if (!GroupBricks)
            return ids;

        ids.Sort();
        int used = 0;
        foreach (ulong id in ids)
            if (id != cell && (used == 0 || ids[used - 1] != id))
                ids[used++] = id;
        return ids[..used];
    }

    private void Cross(ulong source, int depth, in Face face, ulong contacts)
    {
        for (int level = depth; level >= 0; level--)
        {
            var grid = map.Levels[level];
            var (x, y, z) = grid.IndexToVoxel(Slot(source, level));
            var sibling = (x + face.X, y + face.Y, z + face.Z);
            if (!grid.InBounds(sibling))
                continue;
            var prefix = VoxelMap.TruncateIndex(source, level);
            Collect(VoxelMap.EncodeSubIndex(prefix, grid.VoxelToIndex(sibling), level), level, source, face, contacts);
            break;
        }
    }

    private void Collect(ulong cell, int depth, ulong source, in Face face, ulong contacts)
    {
        var state = map.GetState(cell, out var tile, out ushort code);
        if (state != VoxelMap.CellState.Mixed)
        {
            if (state == VoxelMap.CellState.Empty)
                _adjacent.Add(depth == map.BrickLevel ? Representative(cell) : cell);
            return;
        }

        int next = depth + 1;
        var grid = map.Levels[next];
        ushort aligned = Slot(source, next);
        if (aligned == VoxelMap.IndexLevelMask && GroupBricks && next == map.BrickLevel && VoxelMap.IsBranch(code))
        {
            ulong empty = map.EmptyBrickVoxels(tile.Brick(code & VoxelMap.VoxelIdMask));
            ulong pending = empty & contacts & face.Target;
            while (pending != 0)
            {
                ulong connected = map.FloodBrick(empty, pending & (~pending + 1));
                _adjacent.Add(First(cell, connected));
                pending &= ~connected;
            }
            return;
        }

        var position = grid.IndexToVoxel(aligned);
        var xs = Range(face.X, grid.NumCellsX, position.x, aligned);
        var ys = Range(face.Y, grid.NumCellsY, position.y, aligned);
        var zs = Range(face.Z, grid.NumCellsZ, position.z, aligned);
        for (int z = zs.Low; z <= zs.High; z++)
        for (int x = xs.Low; x <= xs.High; x++)
        for (int y = ys.Low; y <= ys.High; y++)
            Collect(VoxelMap.EncodeSubIndex(cell, grid.VoxelToIndex(x, y, z), next), next, source, face, contacts);
    }

    private static (int Low, int High) Range(int direction, int size, int coordinate, ushort slot) => direction switch
    {
        1 => (0, 0),
        -1 => (size - 1, size - 1),
        _ when slot == VoxelMap.IndexLevelMask => (0, size - 1),
        _ => (coordinate, coordinate)
    };
}
