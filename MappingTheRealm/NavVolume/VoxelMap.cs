using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MappingTheRealm.Navigation.NavVolume;

public class VoxelMap
{
    public enum CellState { Empty, Solid, Mixed }

    public sealed class Level
    {
        private readonly Vector128<int> _dimensions;
        private readonly int _xOffset, _zOffset;
        private readonly int _xMask, _yMask;
        public int NumCellsX { get; }
        public int NumCellsY { get; }
        public int NumCellsZ { get; }
        public int NumCellsTotal { get; }
        public Vector3 CellSize { get; }
        public Vector3 InvCellSize { get; }

        public Level(Vector3 extent, int ncells) : this(extent, ncells, ncells, ncells) { }

        public Level(Vector3 extent, int nx, int ny, int nz)
        {
            _dimensions = Vector128.Create(nx, ny, nz, 1);
            _xMask = nx - 1;
            _yMask = ny - 1;
            if (((nx & _xMask) | (ny & _yMask) | (nz & (nz - 1))) != 0)
                throw new ArgumentException($"Non-power-of-2 cell size not supported: got {nx}*{ny}*{nz}");

            (NumCellsX, NumCellsY, NumCellsZ) = (nx, ny, nz);
            NumCellsTotal = nx * ny * nz;
            _xOffset = BitOperations.Log2((uint)ny);
            _zOffset = _xOffset + BitOperations.Log2((uint)nx);
            CellSize = extent / new Vector3(nx, ny, nz);
            InvCellSize = Vector3.One / CellSize;
        }

        public ushort VoxelToIndex(int x, int y, int z)
            => (ushort)((z << _zOffset) + (x << _xOffset) + y);

        public ushort VoxelToIndex((int x, int y, int z) v) => VoxelToIndex(v.x, v.y, v.z);

        public (int x, int y, int z) IndexToVoxel(ushort index)
            => ((index >> _xOffset) & _xMask, index & _yMask, index >> _zOffset);

        public bool InBounds((int x, int y, int z) v)
            => (uint)v.x < (uint)NumCellsX && (uint)v.y < (uint)NumCellsY && (uint)v.z < (uint)NumCellsZ;

        public (int x, int y, int z) Clamp((int x, int y, int z) v)
            => (Math.Min(Math.Max(0, v.x), _xMask), Math.Min(Math.Max(0, v.y), _yMask),
                Math.Min(Math.Max(0, v.z), NumCellsZ - 1));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Vector128<int> Cell(Vector3 offset, out bool outside)
        {
            var scaled = (offset * InvCellSize).AsVector128();
            var cell = Vector128.ConvertToInt32Native(scaled);
            outside = false;
            if (Vector128.LessThanAll(cell.AsUInt32(), _dimensions.AsUInt32()))
                return cell;

            cell = Vector128.ConvertToInt32(scaled);
            var clipped = Vector128.Clamp(cell, Vector128<int>.Zero, _dimensions - Vector128<int>.One);
            outside = clipped != cell;
            return clipped;
        }

        internal ushort Slot(Vector128<int> cell)
            => VoxelToIndex(cell.GetElement(0), cell.GetElement(1), cell.GetElement(2));

        internal Vector3 Corner(Vector3 origin, Vector128<int> cell)
            => origin + Vector128.ConvertToSingle(cell).AsVector3() * CellSize;

        internal (Vector3 min, Vector3 max) Bounds(Vector3 origin, (int x, int y, int z) cell)
        {
            var corner = origin + new Vector3(cell.x, cell.y, cell.z) * CellSize;
            return (corner, corner + CellSize);
        }
    }

    public class Tile
    {
        public VoxelMap Owner { get; init; }
        public Vector3 BoundsMin { get; init; }
        public Vector3 BoundsMax { get; init; }
        public int Level { get; init; }
        private ushort[]? contents;
        private ulong[]? masksBySlot;

        public ushort[] Contents
        {
            get => contents ?? LazyInitializer.EnsureInitialized(ref contents, ExpandCells);
            init => contents = value;
        }

        private ushort[] ExpandCells()
        {
            var cells = new ushort[LevelDesc.NumCellsTotal];
            CopyCells(cells);
            return cells;
        }

        internal void CopyCells(Span<ushort> cells)
        {
            if (contents is { } dense) dense.CopyTo(cells);
            else for (int i = 0; i < cells.Length; i++) cells[i] = CellCode(i);
        }

        internal void SetCells(ReadOnlySpan<ushort> cells, bool ordered)
        {
            if (!ordered || cells.Length != 512)
            {
                contents = cells.ToArray();
                return;
            }

            var table = new ulong[18];
            var prefixes = MemoryMarshal.Cast<ulong, ushort>(table.AsSpan(16));
            int next = 0;
            for (int i = 0; i < 8; i++)
            {
                prefixes[i] = (ushort)next;
                ulong occupied = 0, solid = 0;
                for (int j = 0; j < 64; j += 16)
                {
                    var v = Vector256.Create(cells.Slice(i * 64 + j, 16));
                    occupied |= (ulong)v.ExtractMostSignificantBits() << j;
                    solid |= (ulong)Vector256.Equals(v, Vector256<ushort>.AllBitsSet).ExtractMostSignificantBits() << j;
                }
                table[2 * i] = occupied;
                table[2 * i + 1] = solid;
                next += BitOperations.PopCount(occupied ^ solid);
            }
            masksBySlot = table;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal ushort CellCode(int slot)
        {
            return contents is { } dense ? dense[slot] : PackedCode(slot);
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private ushort PackedCode(int slot)
        {
            var table = masksBySlot!;
            int group = slot >> 6;
            ulong bit = 1UL << slot;
            ulong occupied = table[group * 2];
            if ((occupied & bit) == 0) return 0;
            ulong solid = table[group * 2 + 1];
            if ((solid & bit) != 0) return ushort.MaxValue;
            int first = MemoryMarshal.Cast<ulong, ushort>(table.AsSpan(16))[group];
            return (ushort)(VoxelOccupiedBit | (first + BitOperations.PopCount((occupied ^ solid) & (bit - 1))));
        }

        internal long CellBytes => (contents?.LongLength ?? 0) * 2 + (masksBySlot?.LongLength ?? 0) * 8;

        private List<Tile>? children;
        private IReadOnlyList<ulong> masks = Array.Empty<ulong>();

        internal Func<int, Tile>? Fetch;
        internal Tile Child(int index) => Fetch == null ? (children ?? Subdivision)[index] : Fetch(index);

        public List<Tile> Subdivision
        {
            get => children ?? LazyInitializer.EnsureInitialized(ref children);
            init => children = value;
        }

        public List<ulong> Bricks
        {
            get
            {
                var current = Volatile.Read(ref masks);
                if (current is List<ulong> editable) return editable;
                var copy = new List<ulong>(current);
                return Interlocked.CompareExchange(ref masks, copy, current) as List<ulong> ?? copy;
            }
            init => masks = value;
        }

        internal Span<ulong> AllocateBrickMasks(int count)
        {
            var packed = GC.AllocateUninitializedArray<ulong>(count);
            masks = packed;
            return packed;
        }

        internal ReadOnlySpan<Tile> Children => CollectionsMarshal.AsSpan(children);
        internal ReadOnlySpan<ulong> BrickMasks => masks is ulong[] packed ? packed : CollectionsMarshal.AsSpan((List<ulong>)masks);

        internal ulong Brick(int index)
        {
            if (masks is ulong[] packed && (uint)index < (uint)packed.Length)
                return packed[index];
            return Bricks[index];
        }

        public Level LevelDesc => Owner.Levels[Level];
        public bool HasBricks => Level + 1 == Owner.BrickLevel;

        public Tile(VoxelMap owner, Vector3 boundsMin, Vector3 boundsMax, int level) : this(owner, boundsMin, boundsMax, level, false) { }

        internal Tile(VoxelMap owner, Vector3 boundsMin, Vector3 boundsMax, int level, bool reading)
        {
            (Owner, Level) = (owner, level);
            (BoundsMin, BoundsMax) = (boundsMin, boundsMax);
            if (!reading || !HasBricks || LevelDesc.NumCellsTotal != 512) contents = new ushort[LevelDesc.NumCellsTotal];
            if (!HasBricks) children = [];
        }

        public (int x, int y, int z) WorldToVoxel(Vector3 v) => Truncate((v - BoundsMin) * LevelDesc.InvCellSize);

        public (Vector3 min, Vector3 max) CalculateSubdivisionBounds((int x, int y, int z) v)
            => LevelDesc.Bounds(BoundsMin, v);

        public (Vector3 min, Vector3 max) CalculateBrickVoxelBounds((int x, int y, int z) cell, ushort brickIndex)
        {
            var brick = Owner.Levels[Level + 1];
            return brick.Bounds(CalculateSubdivisionBounds(cell).min, brick.IndexToVoxel(brickIndex));
        }

        public (ulong index, bool empty) FindLeafVoxel(Vector3 p, bool checkBounds = true) => FindLeafVoxel(p, checkBounds, out _, out _);

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public (ulong index, bool empty) FindLeafVoxel(Vector3 p, bool checkBounds, out Vector3 min, out Vector3 max)
        {
            var tile = this;
            var grid = LevelDesc;
            var cell = grid.Cell(p - BoundsMin, out bool outside);
            if (checkBounds && outside)
            {
                min = max = default;
                return (InvalidVoxel, false);
            }

            ulong address = InvalidVoxel;
            int depth = 0;
            while (true)
            {
                ushort slot = grid.Slot(cell);
                address = EncodeSubIndex(address, slot, depth++);
                ushort code = tile.CellCode(slot);
                if (!IsBranch(code))
                {
                    min = grid.Corner(tile.BoundsMin, cell);
                    max = min + grid.CellSize;
                    return (address, code != ushort.MaxValue);
                }

                int child = code & VoxelIdMask;
                if (tile.HasBricks)
                {
                    var origin = grid.Corner(tile.BoundsMin, cell);
                    var brick = Owner.Levels[Owner.BrickLevel];
                    var local = brick.Cell(p - origin, out _);
                    ushort bit = brick.Slot(local);
                    min = brick.Corner(origin, local);
                    max = min + brick.CellSize;
                    return (EncodeSubIndex(address, bit, depth), (tile.Brick(child) & (1UL << bit)) == 0);
                }

                tile = tile.Child(child);
                grid = tile.LevelDesc;
                cell = grid.Cell(p - tile.BoundsMin, out _);
            }
        }

        public IEnumerable<(ulong index, bool empty)> EnumerateLeafVoxels(Vector3 bmin, Vector3 bmax)
        {
            foreach (ushort slot in new CellWindow(LevelDesc, BoundsMin, bmin, bmax))
            {
                ushort code = CellCode(slot);
                if (!IsBranch(code))
                {
                    yield return (EncodeIndex(slot), code != ushort.MaxValue);
                    continue;
                }

                int child = code & VoxelIdMask;
                if (!HasBricks)
                {
                    foreach (var leaf in Child(child).EnumerateLeafVoxels(bmin, bmax))
                        yield return (EncodeIndex(slot, leaf.index), leaf.empty);
                    continue;
                }

                ulong mask = Brick(child);
                var origin = CalculateSubdivisionBounds(LevelDesc.IndexToVoxel(slot)).min;
                foreach (ushort bit in new CellWindow(Owner.Levels[Owner.BrickLevel], origin, bmin, bmax))
                    yield return (EncodeIndex(slot, EncodeIndex(bit)), (mask & (1UL << bit)) == 0);
            }
        }
    }

    internal static bool IsBranch(ushort code) => code is >= VoxelOccupiedBit and < ushort.MaxValue;

    internal struct CellWindow
    {
        private readonly Level _grid;
        private readonly (int x, int y, int z) _first, _last;
        private int _x, _y, _z;

        public CellWindow(Level grid, Vector3 origin, Vector3 min, Vector3 max)
        {
            _grid = grid;
            var lo = Truncate((min - origin) * grid.InvCellSize);
            var hi = Truncate((max - origin) * grid.InvCellSize);
            _first = (Math.Max(0, lo.x), Math.Max(0, lo.y), Math.Max(0, lo.z));
            _last = (Math.Min(grid.NumCellsX - 1, hi.x), Math.Min(grid.NumCellsY - 1, hi.y), Math.Min(grid.NumCellsZ - 1, hi.z));
            (_x, _y, _z) = (_first.x, _first.y - 1, _first.z);
            if (_first.x > _last.x || _first.y > _last.y)
                _z = grid.NumCellsZ;
        }

        public readonly CellWindow GetEnumerator() => this;
        public readonly ushort Current => _grid.VoxelToIndex(_x, _y, _z);

        public bool MoveNext()
        {
            if (++_y > _last.y)
            {
                _y = _first.y;
                if (++_x > _last.x)
                {
                    _x = _first.x;
                    ++_z;
                }
            }
            return _z <= _last.z;
        }
    }

    public Level[] Levels { get; init; }
    public Tile RootTile { get; init; }
    public int BrickLevel => Levels.Length - 1;

    public const ushort VoxelOccupiedBit = 0x8000;
    public const ushort VoxelIdMask = 0x7fff;

    public const ushort IndexLevelMask = 0xffff;
    public const int IndexLevelShift = 16;

    public const ulong InvalidVoxel = ulong.MaxValue;

    private readonly (int x, int y, int z)[] _leafVoxelsPerCell;

    internal readonly record struct Face(int X, int Y, int Z, ulong Source, ulong Target, int Shift)
    {
        internal ulong Transfer(ulong bits)
        {
            ulong contact = bits & Source;
            return Shift < 0 ? contact >> -Shift : contact << Shift;
        }
    }

    private sealed class BrickLayout
    {
        internal readonly ulong Full;
        internal readonly Face[] Faces;
        private readonly int strideX, strideZ;

        internal BrickLayout(Level grid)
        {
            int count = grid.NumCellsTotal;
            if (count > 64)
                throw new ArgumentException($"Brick level has too many voxels: {count}");
            Full = count == 64 ? ulong.MaxValue : (1UL << count) - 1;
            strideX = grid.NumCellsY;
            strideZ = grid.NumCellsX * strideX;

            ulong lowX = 0, lowY = 0, lowZ = 0;
            for (ushort bit = 0; bit < count; bit++)
            {
                var cell = grid.IndexToVoxel(bit);
                if (cell.x == 0) lowX |= 1UL << bit;
                if (cell.y == 0) lowY |= 1UL << bit;
                if (cell.z == 0) lowZ |= 1UL << bit;
            }

            Faces = new Face[6];
            Pair(0, 0, 1, 0, lowY, grid.NumCellsY - 1);
            Pair(2, 1, 0, 0, lowX, (grid.NumCellsX - 1) * strideX);
            Pair(4, 0, 0, 1, lowZ, (grid.NumCellsZ - 1) * strideZ);
        }

        private void Pair(int index, int x, int y, int z, ulong low, int distance)
        {
            ulong high = low << distance;
            Faces[index] = new(-x, -y, -z, low, high, distance);
            Faces[index + 1] = new(x, y, z, high, low, -distance);
        }

        internal ulong Flood(ulong empty, ulong seed)
        {
            ulong bits = empty & seed;
            if (Full == ulong.MaxValue)
            {
                while (bits != 0)
                {
                    ulong next = empty & (bits
                        | (bits & 0x7777777777777777UL) << 1 | (bits & 0xEEEEEEEEEEEEEEEEUL) >> 1
                        | (bits & 0x0FFF0FFF0FFF0FFFUL) << 4 | (bits & 0xFFF0FFF0FFF0FFF0UL) >> 4
                        | bits << 16 | bits >> 16);
                    if (next == bits) break;
                    bits = next;
                }
                return bits;
            }

            while (bits != 0)
            {
                ulong next = empty & (bits
                    | (bits & ~Faces[1].Source) << 1 | (bits & ~Faces[0].Source) >> 1
                    | (bits & ~Faces[3].Source) << strideX | (bits & ~Faces[2].Source) >> strideX
                    | (bits & ~Faces[5].Source) << strideZ | (bits & ~Faces[4].Source) >> strideZ);
                if (next == bits) break;
                bits = next;
            }
            return bits;
        }
    }

    private readonly BrickLayout bricks;
    internal ReadOnlySpan<Face> Faces => bricks.Faces;

    public static ulong EncodeIndex(ushort tileIndex, ulong subIndex = InvalidVoxel)
        => (subIndex << IndexLevelShift) | tileIndex;

    public static ulong EncodeSubIndex(ulong voxel, ushort tileIndex, int level)
    {
        int offset = level * IndexLevelShift;
        ulong field = (ulong)IndexLevelMask << offset;
        return (voxel & ~field) | ((ulong)tileIndex << offset);
    }

    public static ushort DecodeIndex(ref ulong index)
    {
        ushort first = (ushort)index;
        index >>= IndexLevelShift;
        return first;
    }

    public static ulong TruncateIndex(ulong voxel, int level)
        => level >= 3 ? voxel : voxel | (InvalidVoxel << ((level + 1) * IndexLevelShift));

    internal Voxelizer CreateColumn(FlightSlabCache? scratch = null)
    {
        var (width, slab, depth) = _leafVoxelsPerCell[0];
        return new Voxelizer(width, slab * Levels[0].NumCellsY, depth, slab) { Scratch = scratch };
    }

    public VoxelMap(Vector3 boundsMin, Vector3 boundsMax, int[] tilesPerLevel)
    {
        if (tilesPerLevel.Length is < 3 or > 4)
            throw new ArgumentException($"Unsupported level count: {tilesPerLevel.Length}");

        Levels = new Level[tilesPerLevel.Length];
        Vector3 extent = boundsMax - boundsMin;
        int depth = 0;
        foreach (int width in tilesPerLevel)
        {
            var grid = new Level(extent, width);
            Levels[depth++] = grid;
            extent = grid.CellSize;
        }
        bricks = new(Levels[BrickLevel]);

        _leafVoxelsPerCell = new (int, int, int)[Levels.Length];
        _leafVoxelsPerCell[BrickLevel] = (1, 1, 1);
        for (int i = BrickLevel - 1; i >= 0; --i)
        {
            var (x, y, z) = _leafVoxelsPerCell[i + 1];
            _leafVoxelsPerCell[i] = (x * Levels[i + 1].NumCellsX, y * Levels[i + 1].NumCellsY, z * Levels[i + 1].NumCellsZ);
        }

        RootTile = new(this, boundsMin, boundsMax, 0);
    }

    internal VoxelMap(VoxelMap source)
    {
        (Levels, bricks, _leafVoxelsPerCell) = (source.Levels, source.bricks, source._leafVoxelsPerCell);
        var root = source.RootTile;
        RootTile = new(root.Owner, root.BoundsMin, root.BoundsMax, 0)
        {
            Contents = [.. root.Contents],
            Subdivision = [.. root.Subdivision]
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private Tile Locate(ref ulong address, out ushort slot, out ushort code)
    {
        var tile = RootTile;
        for (;;)
        {
            slot = DecodeIndex(ref address);
            code = slot == IndexLevelMask ? (ushort)0 : tile.CellCode(slot);
            if (tile.HasBricks || !IsBranch(code))
                return tile;
            tile = tile.Child(code & VoxelIdMask);
        }
    }

    public CellState GetState(ulong voxel) => GetState(voxel, out _, out _);

    internal CellState GetState(ulong voxel, out Tile tile, out ushort code)
    {
        tile = Locate(ref voxel, out var slot, out code);
        if (slot == IndexLevelMask)
            return CellState.Mixed;
        if (!IsBranch(code))
            return code == ushort.MaxValue ? CellState.Solid : CellState.Empty;

        ushort bit = (ushort)voxel;
        if (bit == IndexLevelMask)
            return CellState.Mixed;
        ulong mask = tile.Brick(code & VoxelIdMask);
        return (mask & (1UL << bit)) == 0 ? CellState.Empty : CellState.Solid;
    }

    public bool IsEmpty(ulong voxel) => GetState(voxel) == CellState.Empty;

    public ulong BrickFace(int dx, int dy, int dz)
    {
        int side = dx != 0 ? (dx > 0 ? 3 : 2) : dy != 0 ? (dy > 0 ? 1 : 0) : (dz > 0 ? 5 : 4);
        return Faces[side].Source;
    }

    public bool TryGetBrick(ulong voxel, out ulong solid)
    {
        var tile = Locate(ref voxel, out _, out var code);
        bool found = IsBranch(code);
        solid = found ? tile.Brick(code & VoxelIdMask) : 0;
        return found;
    }

    public ulong EmptyBrickVoxels(ulong solid) => ~solid & bricks.Full;

    public ulong FloodBrick(ulong empty, ulong seed) => bricks.Flood(empty, seed);

    public ulong BrickComponent(ulong voxel)
    {
        var brickIndex = (ushort)(voxel >> (IndexLevelShift * BrickLevel));
        if (brickIndex == IndexLevelMask || !TryGetBrick(voxel, out var solid))
            return 0;
        return FloodBrick(EmptyBrickVoxels(solid), 1ul << brickIndex);
    }

    public (ulong voxel, bool empty) FindLeafVoxel(Vector3 p) => RootTile.FindLeafVoxel(p);

    internal Vector3 BrickOrigin(ulong leaf)
    {
        var tile = Locate(ref leaf, out var slot, out _);
        return tile.CalculateSubdivisionBounds(tile.LevelDesc.IndexToVoxel(slot)).min;
    }

    public (Vector3 min, Vector3 max) VoxelBounds(ulong voxel, float eps)
    {
        var tile = Locate(ref voxel, out var slot, out _);
        var inset = new Vector3(eps);
        if (slot == IndexLevelMask)
            return (tile.BoundsMin + inset, tile.BoundsMax - inset);

        var cell = tile.LevelDesc.IndexToVoxel(slot);
        var (min, max) = tile.HasBricks && (ushort)voxel != IndexLevelMask
            ? tile.CalculateBrickVoxelBounds(cell, (ushort)voxel)
            : tile.CalculateSubdivisionBounds(cell);
        return (min + inset, max - inset);
    }

    public void Build(Voxelizer vox, int tx, int tz) => Attach(PrepareColumn(vox, tx, tz));

    internal readonly record struct ColumnCell(ushort Slot, ushort Code, Tile? Child);

    internal List<ColumnCell> PrepareColumn(Voxelizer vox, int x, int z)
    {
        List<ColumnCell> column = [];
        for (int y = 0; y < Levels[0].NumCellsY; y++)
        {
            if (vox.IsSlabEmpty(y))
                continue;
            var slot = Levels[0].VoxelToIndex(x, y, z);
            var code = Subdivide(vox, RootTile, slot, 0, y * _leafVoxelsPerCell[0].y, 0, out var child);
            column.Add(new(slot, code, child));
        }
        return column;
    }

    internal List<ColumnCell> ReadColumn(int x, int z)
    {
        List<ColumnCell> column = [];
        for (int y = 0; y < Levels[0].NumCellsY; ++y)
        {
            var slot = Levels[0].VoxelToIndex(x, y, z);
            var code = RootTile.Contents[slot];
            if (code != 0)
                column.Add(new(slot, code, IsBranch(code) ? RootTile.Child(code & VoxelIdMask) : null));
        }
        return column;
    }

    internal void Attach(List<ColumnCell> column)
    {
        foreach (var (slot, code, child) in column)
            RootTile.Contents[slot] = child == null ? code : Append(RootTile.Subdivision, child);
    }

    private static ushort Append<T>(List<T> entries, T item)
    {
        int index = entries.Count;
        entries.Add(item);
        return (ushort)(VoxelOccupiedBit | index);
    }

    private static int PackBrickTile(Voxelizer source, Tile tile, int x, int y, int z)
    {
        Span<ulong> masks = stackalloc ulong[512];
        int offset = 0;
        for (int dz = 0; dz < 32; dz += 4)
        for (int dx = 0; dx < 32; dx += 4)
        {
            source.ReadBrickStack(x + dx, y, z + dz, masks.Slice(offset, 8));
            offset += 8;
        }

        int mixed = 0, occupied = 0;
        for (int i = 0; i < masks.Length; i++)
        {
            ulong mask = masks[i];
            if (mask == 0)
                continue;
            occupied++;
            if (mask == ulong.MaxValue)
                tile.Contents[i] = ushort.MaxValue;
            else
            {
                tile.Contents[i] = (ushort)(VoxelOccupiedBit | mixed);
                masks[mixed++] = mask;
            }
        }
        if (mixed != 0) masks[..mixed].CopyTo(tile.AllocateBrickMasks(mixed));
        return occupied;
    }

    private ushort Subdivide(Voxelizer source, Tile parent, ushort slot, int x, int y, int z, out Tile? child)
    {
        child = null;
        int depth = parent.Level + 1;
        var grid = Levels[depth];
        var step = _leafVoxelsPerCell[depth];
        bool packsBricks = depth + 1 == BrickLevel;
        if (packsBricks && depth > 1 && source.IsRegionEmpty(x, y, z,
            grid.NumCellsX * step.x, grid.NumCellsY * step.y, grid.NumCellsZ * step.z))
            return 0;

        var bounds = parent.CalculateSubdivisionBounds(parent.LevelDesc.IndexToVoxel(slot));
        var tile = new Tile(parent.Owner, bounds.min, bounds.max, depth);
        bool batch = packsBricks && step == (4, 4, 4) && source.SlabHeight >= 32 && (y & 31) == 0
            && grid.NumCellsX == 8 && grid.NumCellsY == 8 && grid.NumCellsZ == 8;
        int occupied = batch ? PackBrickTile(source, tile, x, y, z) : FillCells(source, tile, x, y, z);
        if (occupied == 0)
            return 0;
        if (occupied == grid.NumCellsTotal && tile.BrickMasks.IsEmpty && tile.Children.IsEmpty)
            return ushort.MaxValue;
        child = tile;
        return VoxelOccupiedBit;
    }

    private static int PackSlab(Voxelizer source, Tile tile, int y)
    {
        int occupied = 0;
        int index = 0;
        for (int z = 0; z < 256; z += 32)
        for (int x = 0; x < 256; x += 32, index += 8)
        {
            var (present, solid) = source.ClassifyStack(x, y >> 8, z);
            occupied += BitOperations.PopCount(present);
            for (; present != 0; present &= present - 1)
            {
                int lane = BitOperations.TrailingZeroCount(present);
                int slot = index + lane;
                if ((solid & (1u << lane)) != 0)
                {
                    tile.Contents[slot] = ushort.MaxValue;
                    continue;
                }

                var cell = tile.LevelDesc.IndexToVoxel((ushort)slot);
                var bounds = tile.CalculateSubdivisionBounds(cell);
                var child = new Tile(tile.Owner, bounds.min, bounds.max, tile.Level + 1);
                PackBrickTile(source, child, x, y + lane * 32, z);
                tile.Contents[slot] = Append(tile.Subdivision, child);
            }
        }
        return occupied;
    }

    private int FillCells(Voxelizer source, Tile tile, int x, int y, int z)
    {
        var grid = tile.LevelDesc;
        var step = _leafVoxelsPerCell[tile.Level];
        if (tile.Level == 1 && BrickLevel == 3 && source.SlabHeight == 256 && grid.NumCellsTotal == 512
            && step == (32, 32, 32) && _leafVoxelsPerCell[2] == (4, 4, 4))
            return PackSlab(source, tile, y);

        bool packsBricks = tile.HasBricks;
        int occupied = 0;
        int index = 0;
        for (int dz = 0; dz < grid.NumCellsZ; dz++)
        for (int dx = 0; dx < grid.NumCellsX; dx++)
        for (int dy = 0; dy < grid.NumCellsY; dy++, index++)
        {
            int u = x + dx * step.x, v = y + dy * step.y, w = z + dz * step.z;
            ushort code;
            if (packsBricks)
            {
                ulong mask = source.GetBrick(u, v, w, step.x, step.y, step.z);
                code = mask == 0 ? (ushort)0 : mask == bricks.Full ? ushort.MaxValue : Append(tile.Bricks, mask);
            }
            else
            {
                code = Subdivide(source, tile, (ushort)index, u, v, w, out var nested);
                if (nested != null)
                    code = Append(tile.Subdivision, nested);
            }
            tile.Contents[index] = code;
            if (code != 0)
                occupied++;
        }
        return occupied;
    }

    private static (int x, int y, int z) Truncate(Vector3 v) => ((int)v.X, (int)v.Y, (int)v.Z);
}
