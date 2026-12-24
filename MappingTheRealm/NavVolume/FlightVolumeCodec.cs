using System;
using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace MappingTheRealm.Navigation.NavVolume;

internal static class FlightVolumeCodec
{
    internal const int BufferSize = 65536;

    public static string Fingerprint(VoxelMap? volume)
    {
        if (volume is null)
            return "none";

        using var sha = SHA256.Create();
        using var digest = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
        using (var output = new BinaryWriter(new BufferedStream(digest, BufferSize)))
            WriteVolume(output, volume);
        return Convert.ToHexString(sha.Hash.AsSpan(0, 8));
    }

    internal sealed class Reader(Stream source, byte[]? scratch = null, bool predicted = false)
    {
        private readonly byte[] buffer = scratch ?? GC.AllocateUninitializedArray<byte>(BufferSize);
        private int position, end;

        private ReadOnlySpan<byte> Take(int size)
        {
            if (end - position < size)
                Refill(size);
            int start = position;
            position += size;
            return buffer.AsSpan(start, size);
        }

        private void Refill(int size)
        {
            int left = end - position;
            buffer.AsSpan(position, left).CopyTo(buffer);
            position = 0;
            end = left;
            end += source.ReadAtLeast(buffer.AsSpan(left), size - left);
        }

        private void ReadBytes(Span<byte> destination)
        {
            int buffered = Math.Min(end - position, destination.Length);
            buffer.AsSpan(position, buffered).CopyTo(destination);
            position += buffered;
            if (buffered < destination.Length)
                source.ReadExactly(destination[buffered..]);
        }

        internal int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(Take(4));
        internal Vector3 Point() => MemoryMarshal.Read<Vector3>(Take(12));

        internal VoxelMap? ReadVolume()
        {
            var map = ReadGrid();
            if (map != null) ReadTile(map.RootTile);
            return map;
        }

        private VoxelMap? ReadGrid()
        {
            int depth = ReadInt32();
            if (depth == 0)
                return null;
            if (depth is < 3 or > 4)
                throw new ArgumentException($"Unsupported level count: {depth}");

            var widths = new int[depth];
            ReadBytes(MemoryMarshal.AsBytes(widths.AsSpan()));
            ValidateWidths(widths);
            return new VoxelMap(Point(), Point(), widths);
        }

        private bool ReadCells(Span<ushort> cells)
        {
            bool ordered = predicted;
            int slot = 0, next = 0;
            while (slot < cells.Length)
            {
                if (end - position < 4)
                    Refill(4);
                var words = MemoryMarshal.Cast<byte, ushort>(buffer.AsSpan(position, end - position));
                int used = 0;
                do
                {
                    ushort code = words[used++];
                    if (predicted && VoxelMap.IsBranch(code))
                    {
                        ordered &= code == VoxelMap.VoxelOccupiedBit && next < VoxelMap.VoxelIdMask;
                        int id = (code & VoxelMap.VoxelIdMask) + next;
                        if (id >= VoxelMap.VoxelIdMask) id -= VoxelMap.VoxelIdMask;
                        code = (ushort)(VoxelMap.VoxelOccupiedBit | id);
                        next = id + 1;
                    }
                    else if (code is not (0 or ushort.MaxValue)) ordered = false;
                    cells[slot++] = code;
                    if (code is not (0 or ushort.MaxValue))
                        continue;

                    int repeat = words[used++];
                    if (repeat > cells.Length - slot)
                    {
                        position += used * sizeof(ushort);
                        throw new InvalidDataException("Flight cell run exceeds tile bounds");
                    }
                    if (code != 0 && repeat != 0)
                        cells.Slice(slot, repeat).Fill(code);
                    slot += repeat;
                }
                while (used + 1 < words.Length && slot < cells.Length);
                position += used * sizeof(ushort);
            }
            return ordered;
        }

        private int ReadCellTable(VoxelMap.Tile tile)
        {
            if (predicted && tile.HasBricks && tile.LevelDesc.NumCellsTotal == 512)
            {
                Span<ushort> cells = stackalloc ushort[512];
                cells.Clear();
                bool ordered = ReadCells(cells);
                tile.SetCells(cells, ordered);
            }
            else ReadCells(tile.Contents);
            int count = ReadInt32();
            if ((uint)count > tile.LevelDesc.NumCellsTotal)
                throw new InvalidDataException("Invalid flight tile entry count");
            return count;
        }

        internal void ReadTile(VoxelMap.Tile tile)
        {
            int count = ReadCellTable(tile);
            if (count == 0)
                return;
            if (tile.HasBricks)
            {
                ReadBytes(MemoryMarshal.AsBytes(tile.AllocateBrickMasks(count)));
                return;
            }

            var children = tile.Subdivision;
            children.EnsureCapacity(count);
            while (count-- > 0)
            {
                var child = new VoxelMap.Tile(tile.Owner, Point(), Point(), tile.Level + 1, reading: predicted);
                ReadTile(child);
                children.Add(child);
            }
        }
    }

    internal static void ValidateWidths(int[] widths)
    {
        foreach (var width in widths)
            if (width is < 1 or > 32 || !BitOperations.IsPow2(width))
                throw new InvalidDataException("Invalid flight grid width");
    }

    internal static void WriteVolume(BinaryWriter output, VoxelMap? map)
    {
        output.Write(map?.Levels.Length ?? 0);
        if (map is null)
            return;

        int largest = 0;
        foreach (var grid in map.Levels)
        {
            output.Write(grid.NumCellsX);
            largest = Math.Max(largest, grid.NumCellsTotal);
        }

        var scratch = ArrayPool<ushort>.Shared.Rent(2 * largest);
        try
        {
            WriteTile(output, map.RootTile, scratch);
        }
        finally
        {
            ArrayPool<ushort>.Shared.Return(scratch);
        }
    }

    internal static void WriteTile(BinaryWriter output, VoxelMap.Tile tile, Span<ushort> scratch, bool predicted = false)
    {
        Point(output, tile.BoundsMin);
        Point(output, tile.BoundsMax);
        Span<ushort> cells = tile.LevelDesc.NumCellsTotal == 512 ? stackalloc ushort[512] : tile.Contents;
        if (cells.Length == 512) tile.CopyCells(cells);
        int used = 0, next = 0;
        while (!cells.IsEmpty)
        {
            ushort code = cells[0];
            if (predicted && VoxelMap.IsBranch(code))
            {
                int id = code & VoxelMap.VoxelIdMask;
                int delta = id - next;
                if (delta < 0) delta += VoxelMap.VoxelIdMask;
                code = (ushort)(VoxelMap.VoxelOccupiedBit | delta);
                next = id + 1;
            }
            scratch[used++] = code;
            cells = cells[1..];
            if (code is not (0 or ushort.MaxValue))
                continue;

            int repeat = cells.IndexOfAnyExcept(code);
            repeat = repeat < 0 ? cells.Length : repeat;
            scratch[used++] = checked((ushort)repeat);
            cells = cells[repeat..];
        }
        output.Write(MemoryMarshal.AsBytes(scratch[..used]));

        if (tile.HasBricks)
        {
            var masks = tile.BrickMasks;
            output.Write(masks.Length);
            output.Write(MemoryMarshal.AsBytes(masks));
            return;
        }

        output.Write(tile.Children.Length);
        foreach (var child in tile.Children)
            WriteTile(output, child, scratch, predicted);
    }

    internal static void Point(BinaryWriter output, Vector3 point)
    {
        output.Write(point.X);
        output.Write(point.Y);
        output.Write(point.Z);
    }
}
