using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal unsafe sealed class CollisionSelection
{
    internal ulong Layers = 1;
    internal ulong Mask;
    internal ulong Material;
    private bool zeroLayer = true;
    private bool requireRaycast, requireVisit;
    private readonly CollisionMaterialScan materials = new();
    private readonly HashSet<nint> streamed = [];
    private ulong knownLayers, knownMaterials;

    internal bool IsStreamed(Collider* obj) => streamed.Contains((nint)obj);

    internal bool Includes(Collider* obj)
    {
        if (obj == null)
            return false;
        int required = (requireRaycast ? 1 : 0) | (requireVisit ? 2 : 0);
        if ((obj->VisibilityFlags & required) != required)
            return false;
        if (obj->LayerMask == 0 ? !zeroLayer : (Layers & obj->LayerMask) == 0)
            return false;
        ulong mismatch = (Material ^ obj->ObjectMaterialValue) & Mask & knownMaterials;
        return mismatch == 0 || obj->GetColliderType() == ColliderType.Mesh;
    }

    internal void Refresh(InspectorTree tree, ref RaycastHit? saved)
    {
        using var settings = tree.Node("Layer, material and visibility filters");
        Scan(settings.Opened ? ulong.MaxValue : Mask, ref saved);
        if (settings.Opened)
            Controls();
    }

    internal void Scan(ulong needed, ref RaycastHit? saved)
    {
        knownLayers = knownMaterials = 0;
        streamed.Clear();
        materials.BeginFrame();
        var remembered = saved is { } hit ? hit.Object : null;
        bool present = false;
        foreach (var scene in Framework.Instance()->BGCollisionModule->SceneManager->Scenes)
        {
            if (scene == null || scene->Scene == null || scene->Scene->FirstCollider == null) continue;
            foreach (var obj in scene->Scene->Colliders)
            {
                if (obj == null) continue;
                present |= obj == remembered;
                knownLayers |= obj->LayerMask;
                knownMaterials |= obj->ObjectMaterialValue;
                switch (obj->GetColliderType())
                {
                    case ColliderType.Streamed:
                        var group = (ColliderStreamed*)obj;
                        if (group->Elements == null || group->Header == null)
                            continue;
                        for (int i = 0; i < group->Header->NumMeshes; i++)
                        {
                            var mesh = group->Elements[i].Mesh;
                            if (mesh != null)
                            {
                                streamed.Add((nint)mesh);
                                present |= &mesh->Collider == remembered;
                            }
                        }
                        break;
                    case ColliderType.Mesh:
                        ulong relevant = needed & ~knownMaterials & ~obj->ObjectMaterialMask;
                        if (relevant == 0)
                            continue;
                        var item = (ColliderMesh*)obj;
                        if (item->MeshIsSimple || item->Mesh == null)
                            continue;
                        var root = ((MeshPCB*)item->Mesh)->RootNode;
                        if (root != null)
                            Collect(root, materials.Unseen((nint)root, relevant));
                        break;
                }
            }
        }
        if (!present)
            saved = null;
    }

    private void Collect(MeshPCB.FileNode* node, ulong relevant)
    {
        if (node == null || (relevant & ~knownMaterials) == 0)
            return;
        ulong found = 0;
        foreach (ref var face in node->Primitives)
            found |= face.Material;
        knownMaterials |= relevant & found;
        Collect(node->Child1, relevant);
        Collect(node->Child2, relevant);
    }

    private void Controls()
    {
        UiWidgets.SwitchLabel(L.T("Show objects with zero layer"), ref zeroLayer);
        FilterCombo(L.T("Shown layers"), knownLayers, ref Layers, true);
        FilterCombo(L.T("Material mask"), knownMaterials, ref Mask, false);
        FilterCombo(L.T("Material id"), knownMaterials, ref Material, false);

        var caption = (requireRaycast, requireVisit) switch
        {
            (true, true) => L.T("Only when both flags are set"),
            (true, false) => L.T("Only if raycast flag is set"),
            (false, true) => L.T("Only if global visit flag is set"),
            _ => L.T("Show everything")
        };
        UiWidgets.FitCombo(L.T("Only when both flags are set"), L.T("Only if raycast flag is set"), L.T("Only if global visit flag is set"), L.T("Show everything"));
        using var combo = ImRaii.Combo(L.T("Flag filter"), caption);
        if (combo)
        {
            UiWidgets.SwitchLabel(L.T("Hide objects without raycast flag (0x1)"), ref requireRaycast);
            UiWidgets.SwitchLabel(L.T("Hide objects without global visit flag (0x2)"), ref requireVisit);
        }
    }

    private static void FilterCombo(string label, ulong available, ref ulong selected, bool layers)
    {
        ulong visible = selected & available;
        string preview = layers && visible == available ? L.T("All") : visible == 0 ? L.T("None")
            : layers ? LayerNames(visible) : visible.ToString("X");
        UiWidgets.FitCombo("FFFFFFFFFFFFFFFF");
        using var combo = ImRaii.Combo(label, preview);
        if (combo)
            EditBits(available, ref selected, layers);
    }

    private static string LayerNames(ulong visible)
    {
        var names = new System.Text.StringBuilder();
        while (visible != 0)
        {
            if (names.Length != 0)
                names.Append(", ");
            names.Append(BitOperations.TrailingZeroCount(visible));
            visible &= visible - 1;
        }
        return names.ToString();
    }

    private static bool EditBits(ulong available, ref ulong selected, bool layers)
    {
        ulong original = selected;
        while (available != 0)
        {
            int index = BitOperations.TrailingZeroCount(available);
            ulong bit = 1UL << index;
            available &= available - 1;
            bool enabled = (selected & bit) != 0;
            string label = CollisionBitLabels.At(index, layers);
            if (UiWidgets.SwitchLabel(label, ref enabled))
                selected = enabled ? selected | bit : selected & ~bit;
        }
        return original != selected;
    }

    internal void Edit(Collider* coll)
    {
        var activeLayers = coll->LayerMask;
        if (EditBits(knownLayers, ref activeLayers, true))
            coll->LayerMask = activeLayers;

        EditVisibility(coll, 1, L.T("Flag: raycast"));
        EditVisibility(coll, 2, L.T("Flag: global visit"));
    }

    private static void EditVisibility(Collider* collider, byte bit, string label)
    {
        bool enabled = (collider->VisibilityFlags & bit) != 0;
        if (UiWidgets.SwitchLabel(label, ref enabled))
            collider->VisibilityFlags ^= bit;
    }
}
