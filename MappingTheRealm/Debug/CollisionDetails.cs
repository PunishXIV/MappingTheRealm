using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using System;
using System.Numerics;
using System.Text;

namespace MappingTheRealm.Navigation.Debug;

public unsafe sealed partial class CollisionInspector
{
    private static string Position(Vector3 p) => $"[{p.X:f3}, {p.Y:f3}, {p.Z:f3}]";
    private static string Sphere(Vector4 sphere) => $"[{sphere.X:f3}, {sphere.Y:f3}, {sphere.Z:f3}] R{sphere.W:f3}";
    private static string Bounds(AABB box) => $"{Position(box.Min)} - {Position(box.Max)}";

    private void Describe(ColliderType type, Collider* obj)
    {
        switch (type)
        {
            case ColliderType.Streamed:
                Stream((ColliderStreamed*)obj);
                break;
            case ColliderType.Mesh:
                Model((ColliderMesh*)obj);
                break;
            case ColliderType.Box:
                var box = (ColliderBox*)obj;
                Pose(box->Translation, box->Rotation, box->Scale, box->World, box->InvWorld);
                break;
            case ColliderType.Cylinder:
                var cylinder = (ColliderCylinder*)obj;
                Pose(cylinder->Translation, cylinder->Rotation, cylinder->Scale, cylinder->World, cylinder->InvWorld, cylinder->Radius);
                break;
            case ColliderType.Sphere:
                var sphere = (ColliderSphere*)obj;
                Pose(sphere->Translation, sphere->Rotation, sphere->Scale, sphere->World, sphere->InvWorld);
                break;
            case ColliderType.Plane or ColliderType.PlaneTwoSided:
                var plane = (ColliderPlane*)obj;
                Tree.Item($"Normal: {plane->World.Row2 / plane->Scale.Z:f3}");
                Pose(plane->Translation, plane->Rotation, plane->Scale, plane->World, plane->InvWorld);
                break;
        }
    }

    private void Pose(Vector3 position, Vector3 rotation, Vector3 scale, in Matrix4x3 world, in Matrix4x3 inverse, float? radius = null)
    {
        Tree.Item($"Translation: {Position(position)}");
        Tree.Item($"Rotation: {Position(rotation)}");
        Tree.Item($"Scale: {Position(scale)}");
        if (radius is { } value)
            Tree.Item($"Radius: {value:f3}");
        Rows("World", world);
        Rows("InvWorld", inverse);
    }

    private void Rows(string name, in Matrix4x3 matrix)
    {
        Tree.Item($"{name} R0: {Position(matrix.Row0)}");
        Tree.Item($"{name} R1: {Position(matrix.Row1)}");
        Tree.Item($"{name} R2: {Position(matrix.Row2)}");
        Tree.Item($"{name} R3: {Position(matrix.Row3)}");
    }

    private void Source(Resource* file)
        => Tree.Item(file == null ? "Resource: null" : $"Resource: {(nint)file:X} '{file->PathString}'");

    private void Stream(ColliderStreamed* group)
    {
        Source(group->Resource);
        var path = group->PathBaseString;
        Tree.Item($"Path: {path}/{Encoding.UTF8.GetString(group->PathBase[(path.Length + 1)..])}");
        Tree.Item($"Streamed: [{group->StreamedMinX:f3}x{group->StreamedMinZ:f3}] - [{group->StreamedMaxX:f3}x{group->StreamedMaxZ:f3}]");
        Tree.Item($"Loaded: {group->Loaded} ({group->NumMeshesLoading} meshes load in progress)");
        var header = group->Header;
        if (header == null || group->Elements == null || group->Entries == null)
            return;
        var raw = (float*)header;
        Tree.Item($"Header: meshes={header->NumMeshes}, u={raw[1]:f3} {raw[2]:f3} {raw[3]:f3} {raw[4]:f3} {raw[5]:f3} {raw[6]:f3} {raw[7]:f3}");
        for (int i = 0; i < header->NumMeshes; i++)
        {
            ref var entry = ref group->Entries[i];
            var mesh = group->Elements[i].Mesh;
            using var row = Tree.Node($"Mesh {i}: file=tr{entry.MeshId:d4}.pcb, bounds={Bounds(entry.Bounds)} == {(nint)mesh:X}###mesh_{i}", mesh == null);
            if (mesh == null)
                continue;
            if (row.Highlighted)
                Highlight(&mesh->Collider);
            if (row.Opened)
                Model(mesh);
        }
    }

    private void Model(ColliderMesh* model)
    {
        Source(model->Resource);
        if (ImGui.Button(L.T("Copy translation to clipboard")))
        {
            var angles = model->Rotation;
            if (MathF.Abs(MathF.Abs(angles.X) - MathF.PI) < 0.1f)
                angles.Y = -angles.Y;
            ImGui.SetClipboardText($"{LayoutLabels.VectorSource(model->Translation)}, {LayoutLabels.VectorSource(angles)}");
        }

        Pose(model->Translation, model->Rotation, model->Scale, model->World, model->InvWorld);
        var sphere = model->BoundingSphere;
        if (Tree.Item($"Bounding sphere: {Sphere(sphere)}").Highlighted)
            View.DrawWorldSphere(new(sphere.X, sphere.Y, sphere.Z), sphere.W, 0xff00ff00);
        if (Tree.Item($"Bounding box: {Bounds(model->WorldBoundingBox)}").Highlighted)
            overlay.Bounds(model->WorldBoundingBox, Matrix4x3.Identity);
        Tree.Item($"Total size: {model->TotalPrimitives} prims, {model->TotalChildren} nodes");
        var source = model->MeshIsSimple ? "simple" : model->MemoryData == null ? "PCB from file" : "PCB in-memory";
        Tree.Item($"Mesh type: {source} {(model->Loaded ? "" : "(loading)")}");
        if (!model->MeshIsSimple && model->Mesh != null)
            Part("Root", ((MeshPCB*)model->Mesh)->RootNode, model->World, model->ObjectMaterialValue & model->ObjectMaterialMask);
    }

    private void Part(string name, MeshPCB.FileNode* part, in Matrix4x3 world, ulong material)
    {
        if (part == null)
            return;
        using var entry = Tree.Node(name);
        if (entry.Highlighted)
            overlay.Subtree(part, world, material);
        if (!entry.Opened)
            return;
        Tree.Item($"Header: {part->Header:X16}");
        if (Tree.Item($"AABB: {Bounds(part->LocalBounds)}").Highlighted)
            overlay.Bounds(part->LocalBounds, world);
        Points(part, world);
        Faces(part, world);
        if (part->Child1 != null)
            Part($"Child 1 (+{part->Child1Offset})", part->Child1, world, material);
        if (part->Child2 != null)
            Part($"Child 2 (+{part->Child2Offset})", part->Child2, world, material);
    }

    private void Points(MeshPCB.FileNode* part, in Matrix4x3 world)
    {
        int count = part->NumVertsRaw + part->NumVertsCompressed;
        using var list = Tree.Node($"Vertices: {part->NumVertsRaw}+{part->NumVertsCompressed}", count == 0);
        if (!list.Opened)
            return;
        for (int i = 0; i < count; i++)
        {
            var point = part->Vertex(i);
            char kind = i < part->NumVertsRaw ? 'r' : 'c';
            if (Tree.Item($"[{i}] ({kind}): {Position(point)}").Highlighted)
                overlay.Vertex(world.TransformCoordinate(point));
        }
    }

    private void Faces(MeshPCB.FileNode* part, in Matrix4x3 world)
    {
        using var list = Tree.Node($"Primitives: {part->NumPrims}", part->NumPrims == 0);
        if (!list.Opened)
            return;
        int index = 0;
        foreach (ref var face in part->Primitives)
        {
            if (Tree.Item($"[{index++}]: {face.V1}x{face.V2}x{face.V3}, material={face.Material:X8}").Highlighted)
                View.DrawWorldTriangle(world.TransformCoordinate(part->Vertex(face.V1)),
                    world.TransformCoordinate(part->Vertex(face.V2)), world.TransformCoordinate(part->Vertex(face.V3)), 0xff00ffff);
        }
    }
}
