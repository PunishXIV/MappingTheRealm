using MappingTheRealm.Navigation.NavVolume;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation;

public readonly record struct VoxelGrid(int Width, int Height, Vector3 BMin, Vector3 BMax, float CellSize, float CellHeight, int BorderSize);

internal readonly struct FlightScanConverter
{
    internal readonly VoxelGrid Grid;
    private readonly Voxelizer _voxelizer;
    private readonly float _invCellXZ, _invCellY;
    private readonly int _maxY, _volumeRadius, _volumeHeight;
    private readonly (int X, int Y, int Z) _shift;
    private readonly bool _deferredVolume;

    internal FlightScanConverter(VoxelGrid grid, Voxelizer voxelizer, int volumeRadius, int volumeHeight)
    {
        Grid = grid;
        _voxelizer = voxelizer;
        _volumeRadius = volumeRadius;
        _volumeHeight = volumeHeight;
        _invCellXZ = 1f / grid.CellSize;
        _invCellY = 1f / grid.CellHeight;
        _maxY = (int)((grid.BMax.Y - grid.BMin.Y) * _invCellY);

        int padding = 2 * grid.BorderSize;
        int x = (grid.Width - padding) / voxelizer.NumX;
        int y = _maxY / voxelizer.NumY;
        int z = (grid.Height - padding) / voxelizer.NumZ;
        if (!(BitOperations.IsPow2(x) && BitOperations.IsPow2(y) && BitOperations.IsPow2(z)))
#pragma warning disable CA2201
            throw new Exception($"Cell size mismatch: {x}x{y}x{z}");
#pragma warning restore CA2201
        _shift = (BitOperations.Log2((uint)x), BitOperations.Log2((uint)y), BitOperations.Log2((uint)z));
        _deferredVolume = x == volumeRadius && z == volumeRadius;
        if (_deferredVolume)
            voxelizer.EnableDeferredDilation();
    }

    internal void RasterizeTriangle(Vector3 a, Vector3 b, Vector3 c, Span<Vector3> work)
    {
        var rows = work[..7];
        var columns = work.Slice(7, 7);
        var scratch = work.Slice(14, 7);
        rows[0] = a;
        rows[1] = b;
        rows[2] = c;
        int remaining = 3;
        var (z0, z1) = Footprint(rows[..3], 2, Grid.BMin.Z);
        z0 = Math.Clamp(z0, -1, Grid.Height - 1);
        z1 = Math.Clamp(z1, 0, Grid.Height - 1);
        for (int z = z0; z <= z1 && remaining >= 3; z++)
        {
            float edgeZ = Grid.BMin.Z + (z + 1) * Grid.CellSize;
            int width = CutRow(rows, columns, scratch, ref remaining, edgeZ);
            var unused = rows;
            rows = scratch;
            scratch = unused;
            if (width < 3 || z < 0)
                continue;

            var (x0, x1) = Footprint(columns[..width], 0, Grid.BMin.X);
            x0 = Math.Max(x0, -1);
            x1 = Math.Min(x1, Grid.Width - 1);
            for (int x = x0; x <= x1 && width >= 3; x++)
            {
                float edgeX = Grid.BMin.X + (x + 1) * Grid.CellSize;
                CutColumn(columns, scratch, ref width, edgeX, x, z);
                unused = columns;
                columns = scratch;
                scratch = unused;
            }
        }
    }

    private (int First, int Last) Footprint(ReadOnlySpan<Vector3> polygon, int axis, float origin)
    {
        var (low, high) = Extents(polygon, axis);
        return ((int)((low - origin) * _invCellXZ), (int)((high - origin) * _invCellXZ));
    }

    private void CutColumn(ReadOnlySpan<Vector3> polygon, Span<Vector3> beyond, ref int remaining, float edge, int x, int z)
    {
        int near = 0, far = 0;
        float low = float.PositiveInfinity, high = float.NegativeInfinity;
        var previous = polygon[remaining - 1];
        float before = edge - previous.X;
        for (int i = 0; i < remaining; i++)
        {
            var point = polygon[i];
            float after = edge - point.X;
            bool crosses = (before >= 0) != (after >= 0);
            if (crosses)
            {
                var split = previous + (point - previous) * (before / (before - after));
                beyond[far++] = split;
                low = Math.Min(low, split.Y);
                high = Math.Max(high, split.Y);
                near++;
            }
            if (after > 0 || (after == 0 && !crosses))
            {
                low = Math.Min(low, point.Y);
                high = Math.Max(high, point.Y);
                near++;
            }
            if (after < 0 || (after == 0 && !crosses))
                beyond[far++] = point;
            before = after;
            previous = point;
        }
        remaining = far;
        if (near < 3 || x < 0)
            return;
        int start = (int)MathF.Floor((low - Grid.BMin.Y) * _invCellY);
        int end = (int)MathF.Ceiling((high - Grid.BMin.Y) * _invCellY);
        if (end < 0 || start >= _maxY)
            return;
        start = Math.Max(start, 0);
        AddSpan(x, z, start, Math.Clamp(end, start, _maxY - 1));
    }

    private void AddSpan(int x, int z, int y0, int y1)
    {
        if (_deferredVolume)
        {
            _voxelizer.AddRawSpan((x - Grid.BorderSize) >> _shift.X, (z - Grid.BorderSize) >> _shift.Z, (y0 - _volumeHeight) >> _shift.Y, y1 >> _shift.Y);
            return;
        }
        var vx0 = Math.Max((x - Grid.BorderSize - _volumeRadius) >> _shift.X, 0);
        var vx1 = Math.Min((x - Grid.BorderSize + _volumeRadius) >> _shift.X, _voxelizer.NumX - 1);
        var vz0 = Math.Max((z - Grid.BorderSize - _volumeRadius) >> _shift.Z, 0);
        var vz1 = Math.Min((z - Grid.BorderSize + _volumeRadius) >> _shift.Z, _voxelizer.NumZ - 1);
        for (int vz = vz0; vz <= vz1; ++vz)
            for (int vx = vx0; vx <= vx1; ++vx)
                _voxelizer.AddSpan(vx, vz, (y0 - _volumeHeight) >> _shift.Y, y1 >> _shift.Y);
    }

    private static (float Low, float High) Extents(ReadOnlySpan<Vector3> polygon, int axis)
    {
        float low = polygon[0][axis], high = low;
        foreach (var point in polygon[1..])
        {
            low = Math.Min(low, point[axis]);
            high = Math.Max(high, point[axis]);
        }
        return (low, high);
    }

    private static int CutRow(ReadOnlySpan<Vector3> polygon, Span<Vector3> inside, Span<Vector3> beyond,
        ref int remaining, float boundary)
    {
        int near = 0, far = 0;
        var previous = polygon[remaining - 1];
        float before = boundary - previous.Z;
        foreach (var point in polygon[..remaining])
        {
            float after = boundary - point.Z;
            bool crosses = (before >= 0) != (after >= 0);
            if (crosses)
            {
                var split = previous + (point - previous) * (before / (before - after));
                inside[near++] = split;
                beyond[far++] = split;
            }

            if (after > 0)
                inside[near++] = point;
            else if (after < 0)
                beyond[far++] = point;
            else if (!crosses)
            {
                inside[near++] = point;
                beyond[far++] = point;
            }
            previous = point;
            before = after;
        }
        remaining = far;
        return near;
    }
}
