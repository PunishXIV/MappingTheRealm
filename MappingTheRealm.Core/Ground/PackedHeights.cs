using System.Numerics;
using System.Runtime.CompilerServices;

namespace MappingTheRealm.Ground;

internal sealed class PackedHeights(int length, uint[] index, ushort[] minima, uint[] words)
{
    internal int Length => length;

    internal static PackedHeights? TryPack(ReadOnlySpan<ushort> heights)
    {
        if (heights.Length < 256 || heights.Length > 32 << 20) return null;
        int blocks = (heights.Length + 31) >> 5;
        var index = new uint[blocks];
        var minima = new ushort[blocks];
        int size = 0;
        for (int block = 0; block < blocks; block++)
        {
            var samples = heights.Slice(block * 32, Math.Min(32, heights.Length - block * 32));
            int min = ushort.MaxValue, max = 0;
            foreach (int code in samples)
            {
                min = Math.Min(min, code);
                max = Math.Max(max, (ushort)(code + 1));
            }
            int width = max == 0 ? 0 : 1 + BitOperations.Log2((uint)(max - min));
            index[block] = (uint)((size << 5) | width);
            minima[block] = (ushort)min;
            size += width;
        }

        if (6 * blocks + 4 * (size + 1) + 128 >= heights.Length * 2) return null;
        var words = new uint[size + 1];
        for (int block = 0; block < blocks; block++)
        {
            int width = (int)(index[block] & 31);
            if (width == 0) continue;
            int dest = (int)(index[block] >> 5);
            int min = minima[block];
            ulong bits = 0;
            int used = 0;
            var samples = heights.Slice(block * 32, Math.Min(32, heights.Length - block * 32));
            foreach (int code in samples)
            {
                uint delta = code == ushort.MaxValue ? 0 : (uint)(code - min + 1);
                bits |= (ulong)delta << used;
                used += width;
                if (used < 32) continue;
                words[dest++] = (uint)bits;
                bits >>= 32;
                used -= 32;
            }
            if (used != 0) words[dest] = (uint)bits;
        }
        return new(heights.Length, index, minima, words);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ushort Get(int cell)
    {
        if ((uint)cell >= (uint)length) throw new ArgumentOutOfRangeException(nameof(cell));
        int block = cell >> 5;
        uint entry = index[block];
        int width = (int)(entry & 31);
        if (width == 0) return ushort.MaxValue;
        int bit = (cell & 31) * width;
        int word = (int)(entry >> 5) + (bit >> 5);
        ulong bits = words[word] | ((ulong)words[word + 1] << 32);
        uint delta = (uint)(bits >> (bit & 31)) & ((1u << width) - 1);
        return delta == 0 ? ushort.MaxValue : (ushort)(minima[block] + delta - 1);
    }

    internal ushort[] Expand()
    {
        var result = GC.AllocateUninitializedArray<ushort>(length);
        for (int i = 0; i < length; i++) result[i] = Get(i);
        return result;
    }
}
