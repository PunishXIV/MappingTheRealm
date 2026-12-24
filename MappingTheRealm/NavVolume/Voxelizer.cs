using System;
using System.Buffers;
using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed class FlightSlabCache
{
    private readonly ulong[][] spare = new ulong[2][];
    private int count;

    internal ulong[] Acquire(int length)
    {
        if (count == 0 || spare[count - 1].Length != length)
            return new ulong[length];

        var slab = spare[--count];
        Array.Clear(slab);
        return slab;
    }

    internal void Release(ulong[] slab)
    {
        if (count < spare.Length)
            spare[count++] = slab;
    }
}

public class Voxelizer
{
    public int NumX { get; }
    public int NumY { get; }
    public int NumZ { get; }
    public int SlabHeight { get; }
    private readonly int _slabWords;
    private readonly int _heightShift;
    private readonly ulong[]?[] _slabs;
    private Voxelizer? _raw;
    internal FlightSlabCache? Scratch { private get; init; }

    internal void ReleaseSlabs()
    {
        if (Scratch == null) return;
        for (int i = 0; i < _slabs.Length; i++)
        {
            if (_slabs[i] is not { } slab) continue;
            _slabs[i] = null;
            Scratch.Release(slab);
        }
    }

    private int _storageWidth;
    private int _storageBaseOffset;
    private int _storageLength;

    public Voxelizer(int nx, int ny, int nz, int slabHeight) : this(nx, ny, nz, slabHeight, false) { }

    private Voxelizer(int nx, int ny, int nz, int slabHeight, bool halo)
    {
        if ((!halo && (!BitOperations.IsPow2(nx) || !BitOperations.IsPow2(nz))) || !BitOperations.IsPow2(ny) || !BitOperations.IsPow2(slabHeight) || slabHeight > ny)
            throw new ArgumentException($"Non-power-of-two size not supported: {nx}x{ny}x{nz}, slab height {slabHeight}");
        NumX = nx;
        NumY = ny;
        NumZ = nz;
        SlabHeight = slabHeight;
        _slabWords = (slabHeight + 63) >> 6;
        _heightShift = BitOperations.Log2((uint)slabHeight);
        _slabs = new ulong[]?[ny / slabHeight];
        _storageWidth = nx;
        _storageLength = nx * nz * _slabWords;
    }

    private int Column(int x, int z) => (z * _storageWidth + x + _storageBaseOffset) * _slabWords;

    private static ulong LowBits(int count) => count == 64 ? ulong.MaxValue : (1UL << count) - 1;

    public bool IsSlabEmpty(int slab) => _slabs[slab] == null;

    internal void EnableDeferredDilation() => _raw = new Voxelizer(NumX + 2, NumY, NumZ + 2, SlabHeight, true) { Scratch = Scratch };

    internal void AddRawSpan(int x, int z, int y0, int y1)
    {
        if (x >= -1 && x <= NumX && z >= -1 && z <= NumZ)
            _raw!.AddSpan(x + 1, z + 1, y0, y1);
    }

    internal void FinishDeferredDilation()
    {
        if (_raw is not { } source)
            return;

        int width = NumX * _slabWords;
        int stride = source.NumX * _slabWords;
        var rows = ArrayPool<ulong>.Shared.Rent(width * 3);
        try
        {
            for (int i = 0; i < _slabs.Length; i++)
            {
                if (source._slabs[i] is not { } slab)
                    continue;
                Dilate(slab, rows, width, stride);
                _slabs[i] = slab;
            }
        }
        finally
        {
            ArrayPool<ulong>.Shared.Return(rows);
        }

        _storageWidth = source.NumX;
        _storageBaseOffset = source.NumX + 1;
        _storageLength = source._storageLength;
        _raw = null;
    }

    private void Dilate(Span<ulong> slab, Span<ulong> rows, int width, int stride)
    {
        var previous = rows[..width];
        var current = rows.Slice(width, width);
        var next = rows.Slice(2 * width, width);
        for (int row = 0; row < NumZ + 2; row++)
        {
            var input = slab.Slice(row * stride, stride);
            Union(input, input[_slabWords..], input[(2 * _slabWords)..], next);
            if (row >= 2)
                Union(previous, current, next, slab.Slice((row - 1) * stride + _slabWords, width));
            var recycle = previous;
            previous = current;
            current = next;
            next = recycle;
        }
    }

    private static void Union(ReadOnlySpan<ulong> a, ReadOnlySpan<ulong> b, ReadOnlySpan<ulong> c, Span<ulong> output)
    {
        int i = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var va = MemoryMarshal.Cast<ulong, Vector<ulong>>(a);
            var vb = MemoryMarshal.Cast<ulong, Vector<ulong>>(b);
            var vc = MemoryMarshal.Cast<ulong, Vector<ulong>>(c);
            var dest = MemoryMarshal.Cast<ulong, Vector<ulong>>(output);
            for (int j = 0; j < dest.Length; j++)
                dest[j] = va[j] | vb[j] | vc[j];
            i = dest.Length * Vector<ulong>.Count;
        }
        for (; i < output.Length; i++)
            output[i] = a[i] | b[i] | c[i];
    }

    private (int Word, int Length, ulong Mask) Slice(int y, int remaining)
    {
        int local = y & (SlabHeight - 1);
        int start = local & 63;
        int length = Math.Min(remaining, Math.Min(SlabHeight - local, 64 - start));
        return (local >> 6, length, LowBits(length) << start);
    }

    internal (uint Occupied, uint Solid) ClassifyStack(int x, int slabIndex, int z)
    {
        System.Diagnostics.Debug.Assert(SlabHeight == 256);
        if (_slabs[slabIndex] is not { } slab)
            return default;

        var any = Vector256<uint>.Zero;
        var all = Vector256<uint>.AllBitsSet;
        int offset = Column(x, z);
        for (int row = 0; row < 32; ++row, offset += _storageWidth * 4)
        {
            var columns = MemoryMarshal.Cast<ulong, Vector256<uint>>(slab.AsSpan(offset, 32 * 4));
            foreach (ref readonly var column in columns)
            {
                any |= column;
                all &= column;
            }
        }
        var empty = Vector256.Equals(any, Vector256<uint>.Zero);
        var solid = Vector256.Equals(all, Vector256<uint>.AllBitsSet);
        return ((~empty).ExtractMostSignificantBits(), solid.ExtractMostSignificantBits());
    }

    public bool IsRegionEmpty(int x0, int y0, int z0, int nx, int ny, int nz)
    {
        int first = Column(x0, z0);
        int rowStride = _storageWidth * _slabWords;
        while (ny > 0)
        {
            var slab = _slabs[y0 >> _heightShift];
            var (word, length, mask) = Slice(y0, ny);
            if (slab != null)
            {
                int row = first + word;
                for (int z = 0; z < nz; z++, row += rowStride)
                    for (int i = row; i < row + nx * _slabWords; i += _slabWords)
                        if ((slab[i] & mask) != 0)
                            return false;
            }
            ny -= length;
            y0 += length;
        }
        return true;
    }

    public void AddSpan(int x, int z, int y0, int y1)
    {
        int first = Column(x, z);
        int y = Math.Max(y0, 0);
        int end = Math.Min(y1, NumY - 1);
        int lastBit = Math.Min(63, SlabHeight - 1);
        while (y <= end)
        {
            int index = y >> _heightShift;
            var slab = _slabs[index] ??= AllocateSlab();
            int word = (y & (SlabHeight - 1)) >> 6;
            int last = Math.Min(y | lastBit, end);
            ulong from = ulong.MaxValue << (y & lastBit);
            ulong through = ulong.MaxValue >> (63 - (last & lastBit));
            slab[first + word] |= from & through;
            y = last + 1;
        }
    }

    private ulong[] AllocateSlab() => Scratch?.Acquire(_storageLength) ?? new ulong[_storageLength];

    internal void ReadBrickStack(int x, int y, int z, Span<ulong> bricks)
    {
        if (_slabs[y >> _heightShift] is not { } slab)
        {
            bricks[..8].Clear();
            return;
        }

        int stride = _storageWidth * _slabWords;
        int shift = y & (SlabHeight - 1) & 63;
        int row = Column(x, z) + ((y & (SlabHeight - 1)) >> 6);
        ulong Pair(int i) => (uint)(slab[i] >> shift) | ((slab[i + 2 * stride] >> shift) << 32);

        ulong a = Pair(row), b = Pair(row + _slabWords);
        ulong c = Pair(row + 2 * _slabWords), d = Pair(row + 3 * _slabWords);
        row += stride;
        ulong e = Pair(row), f = Pair(row + _slabWords);
        ulong g = Pair(row + 2 * _slabWords), h = Pair(row + 3 * _slabWords);

        Exchange(ref a, ref b, 4, 0x0F0F0F0F0F0F0F0FUL);
        Exchange(ref c, ref d, 4, 0x0F0F0F0F0F0F0F0FUL);
        Exchange(ref e, ref f, 4, 0x0F0F0F0F0F0F0F0FUL);
        Exchange(ref g, ref h, 4, 0x0F0F0F0F0F0F0F0FUL);
        Exchange(ref a, ref c, 8, 0x00FF00FF00FF00FFUL);
        Exchange(ref b, ref d, 8, 0x00FF00FF00FF00FFUL);
        Exchange(ref e, ref g, 8, 0x00FF00FF00FF00FFUL);
        Exchange(ref f, ref h, 8, 0x00FF00FF00FF00FFUL);
        Exchange(ref a, ref e, 16, 0x0000FFFF0000FFFFUL);
        Exchange(ref b, ref f, 16, 0x0000FFFF0000FFFFUL);
        Exchange(ref c, ref g, 16, 0x0000FFFF0000FFFFUL);
        Exchange(ref d, ref h, 16, 0x0000FFFF0000FFFFUL);

        bricks[0] = a;
        bricks[1] = b;
        bricks[2] = c;
        bricks[3] = d;
        bricks[4] = e;
        bricks[5] = f;
        bricks[6] = g;
        bricks[7] = h;

        static void Exchange(ref ulong left, ref ulong right, int bits, ulong mask)
        {
            ulong swap = ((left >> bits) ^ right) & mask;
            left ^= swap << bits;
            right ^= swap;
        }
    }

    public ulong GetBrick(int x0, int y0, int z0, int nx, int ny, int nz)
    {
        if (_slabs[y0 >> _heightShift] is not { } slab)
            return 0;

        int local = y0 & (SlabHeight - 1);
        int row = Column(x0, z0) + (local >> 6);
        int stride = _storageWidth * _slabWords;
        ulong mask = LowBits(ny);
        ulong packed = 0;
        int shift = 0;
        for (int z = 0; z < nz; z++, row += stride)
            for (int i = row; i < row + nx * _slabWords; i += _slabWords, shift += ny)
                packed |= ((slab[i] >> (local & 63)) & mask) << shift;
        return packed;
    }
}
