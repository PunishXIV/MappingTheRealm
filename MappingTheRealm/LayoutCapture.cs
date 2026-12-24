using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using GraphicsObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;

namespace MappingTheRealm.Navigation;

internal static unsafe class LayoutCapture
{
    public static void Append(SceneDefinition scene, LayoutManager* layout)
    {
        if (layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
            return;

        var filter = LayoutAccess.FindFilter(layout);
        scene.TerritoryID = filter == null ? layout->TerritoryTypeId : filter->TerritoryTypeId;
        scene.FilterKey = filter == null ? 0 : filter->Key;
        scene.CFCID = filter == null ? layout->CfcId : filter->CfcId;
        scene.ZoneSGs.AddRange(ZoneRequirements.Active(scene.TerritoryID));

        foreach (var (_, entry) in layout->Layers)
        {
            var layer = entry.Value;
            if (layer->FestivalId != 0)
                scene.FestivalLayers.Add(((uint)layer->FestivalSubId << 16) | layer->FestivalId);
        }
        foreach (var (crc, shape) in layout->CrcToAnalyticShapeData)
            scene.AnalyticShapes[crc.Key] = new(shape.Transform, shape.BoundsMin, shape.BoundsMax);
        foreach (var (_, terrain) in layout->Terrains)
            scene.Terrains.Add($"{terrain.Value->PathString}/collision");

        ReadOnlySpan<InstanceType> types = [InstanceType.BgPart, InstanceType.CollisionBox, InstanceType.ExitRange,
            InstanceType.PopRange, InstanceType.EventRange, InstanceType.ClientPath, InstanceType.WaterRange];
        foreach (var type in types)
        {
            var instances = layout->InstancesByType.FindPtr(type);
            if (instances == null)
                continue;
            foreach (var (key, entry) in *instances)
                Capture(scene, layout, type, key, entry.Value);
        }
    }

    private static void Capture(SceneDefinition scene, LayoutManager* layout, InstanceType type, ulong key, ILayoutInstance* instance)
    {
        switch (type)
        {
            case InstanceType.BgPart:
                Background(scene, layout, key, (BgPartsLayoutInstance*)instance);
                break;
            case InstanceType.CollisionBox:
                var box = (CollisionBoxLayoutInstance*)instance;
                if ((box->Flags3 & 0x10) == 0)
                    break;
                RememberPath(scene, layout, box->PcbPathCrc);
                var collider = new LayoutCollider(key, box->Transform, box->PcbPathCrc,
                    Join(box->MaterialIdHigh, box->MaterialIdLow), Join(box->MaterialMaskHigh, box->MaterialMaskLow),
                    box->TriggerBoxLayoutInstance.Type);
                if (instance->IsColliderLoaded())
                    collider = collider with { Active = instance->IsColliderActive() && (box->GetLayerMask() & 1) != 0 };
                else if (!collider.ConditionalBody && !box->TriggerBoxLayoutInstance.ActiveByDefault)
                    collider = collider with { Active = false };
                scene.Colliders.Add(collider);
                break;
            case InstanceType.ExitRange:
                var exit = (ExitRangeLayoutInstance*)instance;
                scene.ExitRanges.Add(new(key, *instance->GetTransformImpl(), exit->DestInstanceId, exit->TerritoryType));
                break;
            case InstanceType.PopRange:
                scene.PopRanges[instance->Id.InstanceKey] = instance->GetTransformImpl()->Translation;
                break;
            case InstanceType.EventRange:
                scene.EventRanges.Add(new(key, *instance->GetTransformImpl()));
                break;
            case InstanceType.ClientPath:
                var segments = ClientPathLayout.Read(instance);
                if (segments.Length is < 2 or > short.MaxValue)
                    break;
                var positions = new Vector3[segments.Length];
                for (int i = 0; i < segments.Length; i++)
                    positions[i] = segments[i].Position;
                scene.ClientPaths.Add(new(key, positions));
                break;
            case InstanceType.WaterRange:
                var water = (WaterRangeLayoutInstance*)instance;
                byte flags = *((byte*)water + 0x80);
                scene.WaterRanges.Add(new(key, water->Transform, water->TriggerBoxLayoutInstance.Type, (ushort)water->Priority, flags));
                break;
        }
    }

    private static void Background(SceneDefinition scene, LayoutManager* layout, ulong key, BgPartsLayoutInstance* part)
    {
        if ((part->Flags3 & 0x10) == 0)
            return;
        bool analytic = part->AnalyticShapeDataCrc != 0;
        uint crc = analytic ? part->AnalyticShapeDataCrc : part->CollisionMeshPathCrc;
        if (crc == 0)
            return;
        if (!analytic)
            RememberPath(scene, layout, crc);

        var transform = *part->ILayoutInstance.GetTransformImpl();
        var graphics = (GraphicsObject*)part->GraphicsObject;
        if (graphics != null)
        {
            transform.Translation = graphics->Position;
            transform.Rotation = graphics->Rotation;
            transform.Scale = graphics->Scale;
        }
        scene.BgParts.Add(new(key, transform, crc, Join(part->CollisionMaterialIdHigh, part->CollisionMaterialIdLow),
            Join(part->CollisionMaterialMaskHigh, part->CollisionMaterialMaskLow), analytic));
    }

    private static ulong Join(uint high, uint low) => ((ulong)high << 32) | low;

    private static void RememberPath(SceneDefinition scene, LayoutManager* layout, uint crc)
    {
        if (crc == 0)
            return;
        ref var path = ref CollectionsMarshal.GetValueRefOrAddDefault(scene.MeshPaths, crc, out bool known);
        if (!known)
            path = LayoutAccess.ReadString(layout->CrcToPath.FindPtr(crc));
    }
}
