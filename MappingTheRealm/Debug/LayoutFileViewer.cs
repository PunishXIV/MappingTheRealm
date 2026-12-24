using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.Interop;
using System.Text;

namespace MappingTheRealm.Navigation.Debug;

internal unsafe sealed class LayoutFileViewer(InspectorTree tree)
{
    private readonly StringBuilder filterText = new();

    internal void Draw(string title, string path)
    {
        using var root = tree.Node($"{title}: '{path}'");
        if (!root.Opened || Svc.Data.GetFile(path)?.Data is not { Length: >= 12 } bytes)
            return;

        fixed (byte* start = bytes)
        {
            var file = (FileHeader*)start;
            using var header = tree.Node($"{Tag(file->Magic)} (size={file->TotalSize}): {file->NumSections} sections");
            if (!header.Opened)
                return;
            foreach (var section in file->Sections)
            {
                string name = $"{Tag(section->Magic)} (size={section->TotalSize})";
                switch (section->Magic)
                {
                    case 0x314E4353: Scene(name, section->Data<FileSceneHeader>()); break;
                    case 0x3150474C: Group(name, section->Data<FileLayerGroupHeader>()); break;
                    default: tree.Item($"{name}: unknown"); break;
                }
            }
        }
    }

    private static string Tag(uint code) => string.Create(4, code, static (text, value) =>
    {
        for (int i = 0; i < text.Length; i++, value >>= 8)
            text[i] = (char)(byte)value;
    });

    private void Scene(string title, FileSceneHeader* scene)
    {
        using var node = tree.Node($"{title}: general at +{scene->OffsetGeneral}");
        if (!node.Opened)
            return;
        var info = scene->General;
        if (info != null)
        {
            tree.Item($"Have layer groups: {info->HaveLayerGroups}");
            tree.Item($"Terrain: {LayoutAccess.ReadString(info->PathTerrain)}");
            tree.Item($"Env spaces: {info->NumEnvSpaces} at +{info->OffsetEnvSpaces}");
            tree.Item($"Sky visibility: {LayoutAccess.ReadString(info->PathSkyVisibility)}");
            tree.Item($"LCB: {LayoutAccess.ReadString(info->PathLCB)} (uw={info->HaveLCBUW})");
        }
        Embedded(scene);
        Resources(scene);

        var filters = scene->Filters;
        if (filters == null)
            return;
        using var list = tree.Node($"Filters ({filters->NumEntries} at +{scene->OffsetFilters}+{filters->OffsetEntries})", filters->NumEntries == 0);
        if (list.Opened)
            foreach (ref var filter in filters->Entries)
                tree.Item($"[{filter.Key:X}] = terr={filter.TerritoryTypeId} cfc={filter.CfcId}");
    }

    private void Embedded(FileSceneHeader* scene)
    {
        int count = scene->NumEmbeddedLayerGroups;
        using var node = tree.Node($"Embedded layer groups ({count} at +{scene->OffsetEmbeddedLayerGroups})", count == 0);
        if (node.Opened)
            for (int i = 0; i < count; i++)
                Group(i.ToString(), scene->EmbeddedLayerGroups.GetPointer(i));
    }

    private void Resources(FileSceneHeader* scene)
    {
        int count = scene->NumLayerGroupResources;
        using var list = tree.Node($"Layer group resources ({count} at +{scene->OffsetLayerGroupResources})", count == 0);
        if (!list.Opened)
            return;
        int index = 0;
        foreach (int offset in scene->LayerGroupResourceOffsets)
            Draw($"Layer group {index++}", LayoutAccess.ReadString(scene->LayerGroupResource(offset)));
    }

    private void Group(string title, FileLayerGroupHeader* group)
    {
        using var node = tree.Node($"{title}: {group->Id} '{LayoutAccess.ReadString(group->LayerGroupName)}', {group->NumLayers} layers at +{group->OffsetLayers}", group->NumLayers == 0);
        if (!node.Opened)
            return;
        foreach (int offset in group->LayerOffsets)
        {
            var layer = group->Layer(offset);
            var label = $"[{layer->Key:X4}] '{LayoutAccess.ReadString(layer->LayerName)}': festival={layer->Festival.Id}/{layer->Festival.Phase}, filter={Filter(layer)}, {layer->NumInstances} instances at +{layer->OffsetInstances}, offset=+{group->OffsetLayers}+{offset}";
            using var branch = tree.Node(label, layer->NumInstances == 0);
            if (branch.Opened)
                Instances(layer);
        }
    }

    private string Filter(FileLayerGroupLayer* layer)
    {
        var filter = layer->Filter;
        if (filter == null)
            return "<none>";
        filterText.Clear().Append($"{filter->Operation} [");
        bool first = true;
        foreach (var id in filter->Entries)
        {
            if (!first)
                filterText.Append(',');
            filterText.Append($"{id:X}");
            first = false;
        }
        return filterText.Append(']').ToString();
    }

    private void Instances(FileLayerGroupLayer* layer)
    {
        foreach (int offset in layer->InstanceOffsets)
        {
            var obj = layer->Instance(offset);
            var transform = obj->Transform;
            using var node = tree.Node($"[{obj->Key:X}] '{LayoutAccess.ReadString(obj->Name)}': type={obj->Type}, trans={transform.Translation}, rot={transform.Rotation}, scale={transform.Scale}, offset=+{layer->OffsetInstances}+{offset}");
            if (!node.Opened)
                continue;
            switch (obj->Type)
            {
                case InstanceType.BgPart:
                    Part((FileLayerGroupInstanceBgPart*)obj);
                    break;
                case InstanceType.HelperObject or InstanceType.SharedGroup:
                    Draw("Path", LayoutAccess.ReadString(((FileLayerGroupInstanceSharedGroup*)obj)->Path));
                    break;
                case InstanceType.CollisionBox:
                    var box = (FileLayerGroupInstanceCollisionBox*)obj;
                    tree.Item($"Type: {box->ColliderType}");
                    tree.Item($"Material: {box->MaterialIdHigh:X8}{box->MaterialIdLow:X8}/{box->MaterialMaskHigh:X8}{box->MaterialMaskLow:X8}");
                    tree.Item($"Misc: active={box->ActiveByDefault}, layer43h={box->Layer43h}");
                    tree.Item($"Pcb: {LayoutAccess.ReadString(box->Path)}");
                    break;
            }
        }
    }

    private void Part(FileLayerGroupInstanceBgPart* part)
    {
        tree.Item($"Mdl: {LayoutAccess.ReadString(part->PathMdl)}");
        tree.Item($"Pcb: {LayoutAccess.ReadString(part->PathPcb)}");
        tree.Item($"Collider type: {part->ColliderType}");
        tree.Item($"Material: {part->MaterialIdHigh:X8}{part->MaterialIdLow:X8}/{part->MaterialMaskHigh:X8}{part->MaterialMaskLow:X8}");
        int offset = part->OffsetColliderAnalyticData;
        using var shape = tree.Node($"Shape data: +{offset}", offset == 0);
        if (!shape.Opened)
            return;
        var geometry = part->ColliderAnalyticData;
        if (geometry == null)
            return;
        tree.Item($"Type: {geometry->ColliderType}");
        tree.Item($"Material: {geometry->MaterialId:X} / {geometry->MaterialMask:X}");
        tree.Item($"Transform: {geometry->Transform.Translation} {geometry->Transform.Rotation} {geometry->Transform.Scale}");
        tree.Item($"Bounds: {geometry->Bounds}");
    }
}
