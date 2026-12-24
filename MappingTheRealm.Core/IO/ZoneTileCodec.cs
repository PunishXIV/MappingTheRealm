using MappingTheRealm.Ground;
using System.Runtime.InteropServices;

namespace MappingTheRealm.IO;

internal static class ZoneTileCodec
{
    internal static void EncodeWords<T>(ReadOnlySpan<T> values, Span<byte> bytes) where T : unmanaged
    {
        var words = MemoryMarshal.Cast<T, int>(values);
        int n = words.Length, previous = 0;
        for (int i = 0; i < n; i++)
        {
            int current = words[i];
            int delta = unchecked(current - previous);
            int code = (delta << 1) ^ (delta >> 31);
            bytes[i] = (byte)code;
            bytes[i + n] = (byte)(code >> 8);
            bytes[i + 2 * n] = (byte)(code >> 16);
            bytes[i + 3 * n] = (byte)(code >> 24);
            previous = current;
        }
    }

    internal static void DecodeWords(ReadOnlySpan<byte> bytes, Span<int> words)
    {
        int n = words.Length, previous = 0;
        for (int i = 0; i < n; i++)
        {
            uint code = (uint)(bytes[i] | bytes[i + n] << 8 | bytes[i + 2 * n] << 16 | bytes[i + 3 * n] << 24);
            words[i] = previous = unchecked(previous + ((int)(code >> 1) ^ -(int)(code & 1)));
        }
    }

    internal static bool Contiguous(ReadOnlySpan<DetailRaster> rasters, int count)
    {
        int next = 0;
        foreach (ref readonly var r in rasters)
        {
            if (r.Offset == -1) continue;
            if (r.Offset != next || r.Nx <= 0 || r.Nz <= 0 || (long)r.Nx * r.Nz > count - next)
                return false;
            next += r.Nx * r.Nz;
        }
        return next == count;
    }

    internal static void EncodeHeights(DetailRaster[] rasters, ushort[] heights, Span<byte> bytes)
    {
        foreach (ref readonly var r in rasters.AsSpan())
        {
            if (r.Offset == -1) continue;
            int i = r.Offset;
            for (int z = 0; z < r.Nz; z++)
            {
                int previous = 0;
                for (int x = 0; x < r.Nx; x++, i++)
                {
                    int column = heights[i] - (z == 0 ? 0 : heights[i - r.Nx]);
                    int delta = unchecked((short)(column - previous));
                    int code = (delta << 1) ^ (delta >> 31);
                    bytes[i] = (byte)code;
                    bytes[i + heights.Length] = (byte)(code >> 8);
                    previous = column;
                }
            }
        }
    }

    internal static ushort[] DecodeHeights(DetailRaster[] rasters, ReadOnlySpan<byte> bytes, ushort[]? scratch = null)
    {
        int count = bytes.Length / 2;
        if (!Contiguous(rasters, count)) throw new InvalidDataException("Invalid predicted height ranges");
        var heights = scratch ?? GC.AllocateUninitializedArray<ushort>(count);
        foreach (ref readonly var r in rasters.AsSpan())
        {
            if (r.Offset == -1) continue;
            int i = r.Offset;
            for (int z = 0; z < r.Nz; z++)
            {
                int column = 0;
                for (int x = 0; x < r.Nx; x++, i++)
                {
                    int code = bytes[i] | bytes[i + count] << 8;
                    column = unchecked(column + ((code >> 1) ^ -(code & 1)));
                    heights[i] = unchecked((ushort)(column + (z == 0 ? 0 : heights[i - r.Nx])));
                }
            }
        }
        return heights;
    }
}
