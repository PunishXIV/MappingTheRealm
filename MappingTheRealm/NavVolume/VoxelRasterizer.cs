using MappingTheRealm.Geometry;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using MappingTheRealm.Navigation.NavVolume;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation;

public class VoxelRasterizer
{
    private readonly FlightScanConverter _scan;
    private IReadOnlyList<AABB> _exitRanges = [];

    public VoxelRasterizer(VoxelGrid grid, Voxelizer voxelizer, int volumeRadius, int volumeHeight)
        => _scan = new(grid, voxelizer, volumeRadius, volumeHeight);

    internal void Rasterize(ReadOnlySpan<FlightSurface> surfaces, IReadOnlyList<AABB> exits)
    {
        _exitRanges = exits;
        foreach (ref readonly var surface in surfaces)
            RasterizeMesh(surface.Model, surface.Placement);
    }

    private void RasterizeMesh(CollisionModel mesh, SceneExtractor.MeshInstance instance)
    {
        Span<Vector3> world = stackalloc Vector3[256];
        Span<byte> outside = stackalloc byte[256];
        Span<Vector3> work = stackalloc Vector3[3 * 7];
        var filter = TriangleFlags.FlyThrough & ~instance.ClearFlags;
        foreach (var part in mesh.Parts)
        {
            for (int i = 0; i < part.Vertices.Length; i++)
            {
                var point = instance.WorldTransform.TransformCoordinate(part.Vertices[i]);
                world[i] = point;
                outside[i] = ClipMask(point);
            }

            foreach (var triangle in part.Primitives)
            {
                if ((triangle.Flags & filter) != 0)
                    continue;
                int a = triangle.V1, b = triangle.V2, c = triangle.V3;
                if ((outside[a] & outside[b] & outside[c]) != 0)
                    continue;
                if (triangle.Material == 0x2000 && IsExitWall(world[a], world[b], world[c]))
                    continue;
                _scan.RasterizeTriangle(world[a], world[b], world[c], work);
            }
        }
    }

    private byte ClipMask(Vector3 p)
    {
        var lo = _scan.Grid.BMin;
        var hi = _scan.Grid.BMax;
        return (byte)((p.X <= lo.X ? 1 : 0) | (p.X >= hi.X ? 2 : 0)
            | (p.Y <= lo.Y ? 4 : 0) | (p.Y >= hi.Y ? 8 : 0)
            | (p.Z <= lo.Z ? 16 : 0) | (p.Z >= hi.Z ? 32 : 0));
    }

    private bool IsExitWall(Vector3 a, Vector3 b, Vector3 c)
    {
        foreach (var box in _exitRanges)
            if (Inside(box, a) || Inside(box, b) || Inside(box, c))
                return true;
        return false;
    }

    private static bool Inside(AABB box, Vector3 point) =>
        point.X >= box.Min.X && point.X <= box.Max.X &&
        point.Y >= box.Min.Y && point.Y <= box.Max.Y &&
        point.Z >= box.Min.Z && point.Z <= box.Max.Z;
}
