using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;

namespace MappingTheRealm.Navigation.Debug;

internal readonly unsafe struct LayoutObjectView(InspectorTree tree, CollisionInspector collision)
{
    internal void Inspect(string tag, LayoutManager* layout, ILayoutInstance* obj)
    {
        if (!Describe(tag, layout, obj))
            return;

        if (obj->Id.Type == InstanceType.SharedGroup)
            foreach (var child in ((SharedGroupLayoutInstance*)obj)->Instances.Instances)
                Highlight(child.Value->Instance);
        Highlight(obj);
    }

    private void Highlight(ILayoutInstance* obj)
    {
        if (obj == null)
            return;
        var shape = obj->GetCollider();
        if (shape != null)
            collision.Highlight(shape);
    }

    internal bool Describe(string tag, LayoutManager* layout, ILayoutInstance* obj)
    {
        if (obj == null)
            return false;
        ref var id = ref obj->Id;
        string label = $"{tag} {id.Type} L{id.LayerKey:X4} I{id.InstanceKey:X8}.{obj->SubId:X8} ({id.u0:X2}) = {(nint)obj:X}, pool-idx={obj->IndexInPool}, prefab-index={obj->IndexInPrefab}, nesting={obj->NestingLevel}, u29low={obj->Flags1 & 0xF}, u29hi={(obj->Flags1 >> 7) != 0}, flags={obj->Flags2:X2} {obj->Flags3:X2}###{tag}";
        using var entry = tree.Node(label);
        if (!entry.Opened)
            return entry.Highlighted;

        Properties(obj);
        switch (id.Type)
        {
            case InstanceType.BgPart: Background(layout, (BgPartsLayoutInstance*)obj); break;
            case InstanceType.SharedGroup or InstanceType.HelperObject: Children(layout, (SharedGroupLayoutInstance*)obj); break;
            case InstanceType.CollisionBox: Box(layout, (CollisionBoxLayoutInstance*)obj); break;
            case InstanceType.ClientPath: Path(obj); break;
        }
        return entry.Highlighted;
    }

    private void Properties(ILayoutInstance* obj)
    {
        var collider = obj->GetCollider();
        tree.Item($"Primary: {obj->HavePrimary()} '{LayoutAccess.ReadString(obj->GetPrimaryPath())}'");
        tree.Item($"Secondary: {obj->HaveSecondary()} '{LayoutAccess.ReadString(obj->GetSecondaryPath())}'");
        tree.Item($"Translation: {*obj->GetTranslationImpl()}");
        tree.Item($"Rotation: {*obj->GetRotationImpl()}");
        tree.Item($"Scale: {*obj->GetScaleImpl()}");
        tree.Item($"Graphics: {(nint)obj->GetGraphics():X}");
        tree.Item($"Collider: {(nint)collider:X} (loaded={obj->IsColliderLoaded()}, active={obj->IsColliderActive()})");
        tree.Item($"Want to be active: {obj->WantToBeActive()}");
    }

    private void Background(LayoutManager* layout, BgPartsLayoutInstance* part)
    {
        uint mesh = part->CollisionMeshPathCrc, shape = part->AnalyticShapeDataCrc;
        tree.Item($"Gfx obj: {(nint)part->GraphicsObject:X}");
        tree.Item($"Collider: {(nint)part->Collider:X} ({mesh:X8} / {shape:X8})");
        if (mesh != 0 && layout != null)
        {
            var path = layout->CrcToPath.FindPtr(mesh);
            if (path != null)
                tree.Item($"Collider path: {path->DataString}");
        }
        if (shape != 0 && layout != null)
        {
            foreach (var (key, value) in layout->CrcToAnalyticShapeData)
            {
                if (key.Key != shape)
                    continue;
                Shape("Shape data:", value);
                break;
            }
        }
        tree.Item($"Collision material: {part->CollisionMaterialIdHigh:X8}{part->CollisionMaterialIdLow:X8} / {part->CollisionMaterialMaskHigh:X8}{part->CollisionMaterialMaskLow:X8}");
    }

    internal void Shape(string title, AnalyticShapeData shape)
    {
        var pose = shape.Transform;
        tree.Item($"{title} [{shape.NumRefs}] {shape.Type} trans=[{pose.Translation} {pose.Rotation} {pose.Scale}] bb=[{shape.BoundsMin}-{shape.BoundsMax}], mat={shape.MaterialId:X}/{shape.MaterialMask:X}");
    }

    private void Children(LayoutManager* layout, SharedGroupLayoutInstance* group)
    {
        var handle = group->ResourceHandle;
        tree.Item($"Resource: {(handle == null ? "<null>" : handle->FileName)}");
        tree.Item($"Flags: {group->PrefabFlags1:X8} {group->PrefabFlags2:X8}");
        ref var children = ref group->Instances.Instances;
        using var list = tree.Node($"Instances ({children.Count})###instances", children.Count == 0);
        if (!list.Opened)
            return;
        int index = 0;
        foreach (var child in children)
        {
            var obj = child.Value->Instance;
            if (Describe($"[{index++}]", layout, obj))
                Highlight(obj);
        }
    }

    private void Box(LayoutManager* layout, CollisionBoxLayoutInstance* box)
    {
        var crc = box->PcbPathCrc;
        var path = layout != null && crc != 0 ? layout->CrcToPath.FindPtr(crc) : null;
        tree.Item($"Type: {box->TriggerBoxLayoutInstance.Type} (pcb={crc:X} '{LayoutAccess.ReadString(path)}')");
        tree.Item($"Layer: {box->GetLayerMask():X} (is-43h={box->LayerMaskIs43h})");
        tree.Item($"Material: {box->MaterialIdHigh:X8}{box->MaterialIdLow:X8}/{box->MaterialMaskHigh:X8}{box->MaterialMaskLow:X8}");
        tree.Item($"Misc: active-by-default={box->TriggerBoxLayoutInstance.ActiveByDefault}");
    }

    private void Path(ILayoutInstance* obj)
    {
        var path = ClientPathLayout.Read(obj);
        using var list = tree.Node($"Num path nodes: {path.Length}");
        if (list.Opened)
        {
            int index = 0;
            foreach (var point in path)
                ImGui.Text($"[{index++}] {point.Position} {point.Id:X2} {(point.Select ? 1 : 0)}");
        }
        if (list.Highlighted)
            collision.DrawPath(path);
    }
}
