using System.Numerics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Scene;

public static class SoupBuilder
{
    public static (CollisionSoup Body, CollisionSoup Water) Build(
        SceneDescription scene, IMeshSource meshes, Aabb region, BodyParams body)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(meshes);
        ArgumentNullException.ThrowIfNull(body);
        var collision = new SceneCollision(region, meshes);
        for (int i = 0; i < scene.Instances.Length; i++)
            collision.Add(i, scene.Instances[i]);
        return collision.Build(body);
    }
}

internal sealed class SceneCollision(Aabb region, IMeshSource? source = null, bool allMaterials = false, bool collectBody = true)
{
    private readonly CollisionSoup.Builder bodySoup = new();
    private readonly CollisionSoup.Builder waterSoup = new();

    internal void Add(int index, SceneInstance item, MeshData? mesh = null,
        TriangleFlags set = default, TriangleFlags clear = default, ReadOnlySpan<TriangleFlags> perTriangle = default)
    {
        if (!item.Bounds.Intersects(region) ||
            (item.Source == InstanceSource.Collider && MaterialRules.Conditional(item.Material) && !MaterialRules.IsMissionFishingWater(item.Material)))
            return;

        bool analytic = item.Kind is not (InstanceKind.Terrain or InstanceKind.FileMesh);
        if (analytic)
            mesh = AnalyticMeshes.Create(item.Kind, item.Transform);
        else if (source != null)
            mesh = source.Load(item.Path);
        if (mesh is null || item.Source == InstanceSource.ExitRange) return;

        const TriangleFlags overrideBits = ~(TriangleFlags.OneSided | TriangleFlags.Analytic);
        set &= overrideBits;
        clear &= overrideBits;
        var fixedFlags = analytic ? TriangleFlags.Analytic : TriangleFlags.None;
        if (item.Kind != InstanceKind.PlaneTwoSided) fixedFlags |= TriangleFlags.OneSided;
        for (var t = 0; t < mesh.Triangles.Length; t++)
        {
            var tri = mesh.Triangles[t];
            if ((uint)tri.A >= mesh.Vertices.Length || (uint)tri.B >= mesh.Vertices.Length ||
                (uint)tri.C >= mesh.Vertices.Length) continue;
            var material = analytic ? item.Material : MaterialRules.Effective(tri.Material, item.Material, item.MaterialMask);
            var inBody = collectBody && (allMaterials || MaterialRules.InBodySoup(material));
            var inWater = MaterialRules.InWaterSoup(material);
            if (!inBody && !inWater) continue;
            var a = analytic ? mesh.Vertices[tri.A] : Vector3.Transform(mesh.Vertices[tri.A], item.Transform);
            var b = analytic ? mesh.Vertices[tri.B] : Vector3.Transform(mesh.Vertices[tri.B], item.Transform);
            var c = analytic ? mesh.Vertices[tri.C] : Vector3.Transform(mesh.Vertices[tri.C], item.Transform);
            var bounds = new Aabb(a, a).Encapsulate(b).Encapsulate(c);
            if (!bounds.Intersects(region)) continue;
            var flags = MaterialRules.Flags(material) | fixedFlags | set;
            var triangleSet = !analytic && t < perTriangle.Length ? perTriangle[t] : TriangleFlags.None;
            flags = (flags | (triangleSet & overrideBits)) & ~clear;
            if (inBody) bodySoup.Add(a, b, c, material, index, flags);
            if (inWater) waterSoup.Add(a, b, c, material, index, flags);
        }
    }

    internal (CollisionSoup Body, CollisionSoup Water) Build(BodyParams body) =>
        (bodySoup.Build(body), waterSoup.Build(body));
}
