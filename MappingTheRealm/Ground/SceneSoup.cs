using System.Collections.Generic;
using System.Numerics;
using MappingTheRealm.Geometry;
using MappingTheRealm.Scene;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;

namespace MappingTheRealm.Navigation.Terrain;

public static class SceneSoup
{
    public static List<SoupInput> From(SceneExtractor scene, Aabb region) => From(scene, region, null, out _);

    public static List<SoupInput> From(SceneExtractor scene, Aabb region,
        IReadOnlySet<ulong>? movingGroups, out int skipped)
    {
        skipped = 0;
        var inputs = new List<SoupInput>();
        foreach (var (key, mesh) in scene.Meshes)
        {
            if (mesh.Instances.Count == 0) continue;
            var kind = mesh.Kind;
            MeshData? data = null;
            TriangleFlags[]? triangleSet = null;
            foreach (var instance in mesh.Instances)
            {
                var bounds = new Aabb(instance.WorldBounds.Min, instance.WorldBounds.Max);
                if (!bounds.Intersects(region)) continue;
                if (movingGroups != null && instance.Origin is (SceneExtractor.InstanceOrigin.BgPart or SceneExtractor.InstanceOrigin.Collider) &&
                    GroundTiles.InGroup(instance.Id, movingGroups) && !scene.RaisedDoorLeaves.ContainsKey(instance.Id))
                {
                    skipped++;
                    continue;
                }

                if (data == null && kind is (InstanceKind.FileMesh or InstanceKind.Terrain))
                    data = Flatten(mesh, out triangleSet);

                var material = instance.Material;
                var source = instance.Origin switch
                {
                    SceneExtractor.InstanceOrigin.Terrain => InstanceSource.Terrain,
                    SceneExtractor.InstanceOrigin.BgPart => InstanceSource.BgPart,
                    _ => InstanceSource.Collider
                };
                var item = new SceneInstance(instance.Id, kind,
                    kind is InstanceKind.FileMesh or InstanceKind.Terrain ? key : "",
                    Transform(instance.WorldTransform), bounds, material, instance.MaterialMask, source)
                { LayoutTransform = instance.LayoutTransform is { } layout ? Transform(layout) : null, Moving = instance.Moving };
                inputs.Add(new(item, data,
                    instance.SetFlags & ~MaterialRules.Flags(instance.Material) & MaterialRules.PlacementFlags,
                    instance.ClearFlags & MaterialRules.PlacementFlags, triangleSet,
                    instance.LayoutBounds is { } layoutBounds ? new Aabb(layoutBounds.Min, layoutBounds.Max) : null));
            }
        }
        foreach (var range in scene.GroundRanges)
            if (range.Bounds.Intersects(region))
                inputs.Add(new(range, null, TriangleFlags.None, TriangleFlags.None, null));
        return inputs;
    }

    private static MeshData Flatten(CollisionModel mesh, out TriangleFlags[]? overrides)
    {
        int vertexCount = 0, faceCount = 0;
        foreach (var part in mesh.Parts)
        {
            vertexCount += part.Vertices.Length;
            faceCount += part.Primitives.Length;
        }

        var vertices = new Vector3[vertexCount];
        var triangles = new MeshTriangle[faceCount];
        overrides = null;
        int offset = 0, index = 0;
        foreach (var part in mesh.Parts)
        {
            part.Vertices.CopyTo(vertices, offset);
            foreach (var face in part.Primitives)
            {
                triangles[index] = new(face.V1 + offset, face.V2 + offset, face.V3 + offset, face.Material);
                var extra = face.Overrides;
                if (extra != TriangleFlags.None)
                {
                    overrides ??= new TriangleFlags[faceCount];
                    overrides[index] = extra;
                }
                index++;
            }
            offset += part.Vertices.Length;
        }
        return new(vertices, triangles);
    }

    private static Matrix4x4 Transform(Matrix4x3 m) => new(
        m.M11, m.M12, m.M13, 0,
        m.M21, m.M22, m.M23, 0,
        m.M31, m.M32, m.M33, 0,
        m.Row3.X, m.Row3.Y, m.Row3.Z, 1);
}
