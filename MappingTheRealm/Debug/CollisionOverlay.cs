using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using MappingTheRealm.Navigation.Render;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal unsafe sealed class CollisionOverlay(WorldOverlay view, CollisionSelection selection) : IDisposable
{
    private const uint Red = 0xff0000ff;
    private static readonly Vector4 Terrain = new(0, 1, 0, 0.7f);
    private static readonly Vector4 Object = new(1, 1, 0, 0.7f);
    private MeshBatch? batch;
    private MeshBatch.Writer? upload;

    private MeshBatch.Writer Writer()
    {
        batch ??= new(view.RenderContext, 4 * 1024 * 1024, 4 * 1024 * 1024, 512 * 1024);
        return upload ??= batch.Map();
    }

    internal void Flush()
    {
        if (upload == null)
            return;
        upload.Dispose();
        upload = null;
        view.Pipeline?.Draw(view.RenderContext, batch!);
    }

    public void Dispose()
    {
        upload?.Dispose();
        batch?.Dispose();
    }

    internal void Highlight(Collider* obj, bool connect = true)
    {
        if (obj == null)
            return;
        switch (obj->GetColliderType())
        {
            case ColliderType.Streamed:
                var group = (ColliderStreamed*)obj;
                if (group->Elements != null && group->Header != null)
                    for (int i = 0; i < group->Header->NumMeshes; i++)
                        Model(group->Elements[i].Mesh, Terrain);
                break;
            case ColliderType.Mesh:
                Model((ColliderMesh*)obj, selection.IsStreamed(obj) ? Terrain : Object);
                break;
            case ColliderType.Box:
                Box(((ColliderBox*)obj)->World);
                break;
            case ColliderType.Cylinder:
                view.DrawWorldCylinder(((ColliderCylinder*)obj)->World, Red);
                break;
            case ColliderType.Sphere:
                var sphere = (ColliderSphere*)obj;
                view.DrawWorldSphere(sphere->Translation, sphere->Scale.X, Red);
                break;
            case ColliderType.Plane or ColliderType.PlaneTwoSided:
                Plane(((ColliderPlane*)obj)->World);
                break;
        }
        if (!connect)
            return;
        Vector3 position;
        obj->GetTranslation(&position);
        view.DrawWorldLine(Svc.Objects.LocalPlayer?.Position ?? default, position, 0xFFFF00FF);
    }

    private void Box(Matrix4x3 world)
    {
        var writer = Writer();
        int vertex = writer.NumVertices, face = writer.NumPrimitives, instance = writer.NumInstances;
        OverlayShapes.Cube(writer);
        writer.AddInstance(new(world, new(1, 0, 0, 0.7f)));
        writer.AddMesh(vertex, face, 12, instance, 1);
    }

    private void Model(ColliderMesh* item, Vector4 color)
    {
        if (item == null || item->MeshIsSimple || item->Mesh == null)
            return;
        var mask = item->Collider.ObjectMaterialMask;
        Submit(((MeshPCB*)item->Mesh)->RootNode, item->World, color, item->Collider.ObjectMaterialValue & mask, ~mask);
    }

    internal void Subtree(MeshPCB.FileNode* node, Matrix4x3 world, ulong material)
    {
        Submit(node, world, Object, material, material);
    }

    private void Submit(MeshPCB.FileNode* node, Matrix4x3 world, Vector4 color, ulong material, ulong inherited)
    {
        if (node != null)
            Append(Writer(), node, new(world, color), material, inherited, selection.Material, selection.Mask);
    }

    internal static void Append(MeshBatch.Writer writer, MeshPCB.FileNode* node, MeshTransform transform,
        ulong material, ulong inherited, ulong filter, ulong mask)
    {
        while (node != null)
        {
            if (node->NumPrims != 0)
            {
                writer.AddMesh(writer.NumVertices, writer.NumPrimitives, node->NumPrims, writer.NumInstances, 1);
                writer.AddInstance(transform);
                int count = node->NumVertsRaw + node->NumVertsCompressed;
                for (int i = 0; i < count; i++)
                    writer.AddVertex(node->Vertex(i));
                foreach (ref var face in node->Primitives)
                {
                    ulong effective = material | (inherited & face.Material);
                    if (((effective ^ filter) & mask) == 0)
                        writer.AddTriangle(face.V1, face.V3, face.V2);
                    else
                        writer.AddTriangle(face.V1, face.V1, face.V1);
                }
            }
            if (node->Child1 != null)
                Append(writer, node->Child1, transform, material, inherited, filter, mask);
            node = node->Child2;
        }
    }

    private void Plane(Matrix4x3 world)
    {
        view.DrawWorldQuad(world.TransformCoordinate(new(-1, 1, 0)), world.TransformCoordinate(new(-1, -1, 0)),
            world.TransformCoordinate(new(1, -1, 0)), world.TransformCoordinate(new(1, 1, 0)), Red);
    }

    internal void Bounds(AABB box, Matrix4x3 world)
    {
        Span<Vector3> points = stackalloc Vector3[8];
        for (int i = 0; i < points.Length; i++)
            points[i] = world.TransformCoordinate(new(
                (i & 4) == 0 ? box.Min.X : box.Max.X,
                (i & 2) == 0 ? box.Min.Y : box.Max.Y,
                (i & 1) == 0 ? box.Min.Z : box.Max.Z));
        view.DrawBoxEdges(points, 0xff00ff00);
    }

    internal void Vertex(Vector3 point)
    {
        view.DrawWorldSphere(point, 0.1f, 0xff00ffff);
        if (Svc.Objects.LocalPlayer is { } player)
            view.DrawWorldLine(player.Position, point, 0xff00ffff);
    }
}
