using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using System;
using System.Numerics;
using ControlPoint = FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer.PathLayoutInstance.ControlPointData.ControlPoint;

namespace MappingTheRealm.Navigation.Debug;

public unsafe sealed partial class CollisionInspector : IDisposable
{
    internal InspectorTree Tree { get; } = new();
    internal WorldOverlay View { get; }
    internal CollisionSelection Selection { get; } = new();
    private readonly CollisionOverlay overlay;
    private readonly CollisionProbe probe = new();

    public CollisionInspector(WorldOverlay view)
    {
        View = view;
        overlay = new(view, Selection);
    }

    public void Dispose()
    {
        probe.Dispose();
        overlay.Dispose();
    }

    internal void Highlight(Collider* obj) => overlay.Highlight(obj);
    private bool probeVisible, scanned;
    internal void Flush()
    {
        if (!probeVisible) probe.Suspend();
        if (NavigationPreferences.Current.Display.ShowCollision) HighlightScenes();
        probeVisible = scanned = false;
        overlay.Flush();
    }

    private void HighlightScenes()
    {
        var framework = Framework.Instance();
        var module = framework == null ? null : framework->BGCollisionModule;
        if (module == null || module->SceneManager == null || module->SceneManager->FirstScene == null) return;
        if (!scanned) Selection.Scan(Selection.Mask, ref probe.Saved);
        foreach (var scene in module->SceneManager->Scenes)
            if (scene != null && scene->Scene != null)
                HighlightScene(scene->Scene);
    }

    private void HighlightScene(FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Scene* scene)
    {
        if (scene->FirstCollider == null) return;
        foreach (var obj in scene->Colliders)
            if (Selection.Includes(obj))
                overlay.Highlight(obj, false);
    }

    internal void DrawPath(ReadOnlySpan<ControlPoint> points)
    {
        if (points.Length < 2) return;
        var previous = View.Vertex(points[0].Position);
        for (int i = 1; i < points.Length; i++)
        {
            var next = View.Vertex(points[i].Position);
            View.Edge(previous, next, 0xFF00FFAA, 2);
            previous = next;
        }
    }

    public void Draw()
    {
        var framework = Framework.Instance();
        var module = framework == null ? null : framework->BGCollisionModule;
        var manager = module == null ? null : module->SceneManager;
        if (manager == null || manager->FirstScene == null)
        {
            probe.Saved = null;
            ImGui.TextDisabled(L.T("Waiting for collision data."));
            return;
        }
        ImGui.TextUnformatted(L.F($"T{Svc.ClientState.TerritoryType}    {manager->NumScenes} scenes    {module->LoadInProgressCounter} loads in progress"));
        if (ImGui.CollapsingHeader(L.T("Streaming details")))
        {
            ImGui.TextDisabled(L.F($"Module {(nint)module:X}    Manager {(nint)manager:X}"));
            ImGui.TextWrapped(L.F($"Forced {Sphere(module->ForcedStreamingSphere)}    Active {Sphere(manager->StreamingSphere)}"));
        }
        Selection.Refresh(Tree, ref probe.Saved);
        scanned = true;
        using var tabs = Dalamud.Interface.Utility.Raii.ImRaii.TabBar("##collisionViews");
        if (!tabs) return;
        using (var tab = Dalamud.Interface.Utility.Raii.ImRaii.TabItem(L.T("Objects")))
            if (tab) Scenes(0);
        using (var tab = Dalamud.Interface.Utility.Raii.ImRaii.TabItem(L.T("Raycast probe")))
            if (tab)
            {
                ImGui.TextDisabled(L.T("Expand a scene and hold Shift over a surface to pin the hit."));
                probeVisible = true;
                probe.Controls();
                Scenes(1);
            }
        using (var tab = Dalamud.Interface.Utility.Raii.ImRaii.TabItem(L.T("Spatial index")))
            if (tab) Scenes(2);
    }

    private void Scenes(int view)
    {
        int index = 0;
        foreach (var scene in Framework.Instance()->BGCollisionModule->SceneManager->Scenes)
        {
            if (scene == null || scene->Scene == null) continue;
            if (view == 0) SceneObjects(scene->Scene, index);
            else if (view == 1) probe.Draw(scene, index, this);
            else SpatialIndex(scene->Scene->Quadtree, index);
            index++;
        }
    }

    private void SceneObjects(FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Scene* scene, int index)
    {
        using var entry = Tree.Node($"Scene {index}: {scene->NumColliders} colliders, {scene->NumLoading} loading, streaming={Sphere(scene->StreamingSphere)}###scene_{index}");
        if (entry.Highlighted && !NavigationPreferences.Current.Display.ShowCollision)
            HighlightScene(scene);
        if (entry.Opened && scene->FirstCollider != null)
            foreach (var obj in scene->Colliders)
                Inspect(obj);
    }

    private void SpatialIndex(Quadtree* grid, int index)
    {
        if (grid == null)
            return;
        using var root = Tree.Node($"Quadtree {index}: {grid->NumLevels} levels ([{grid->MinX}, {grid->MaxX}]x[{grid->MinZ}, {grid->MaxZ}], leaf {grid->LeafSizeX}x{grid->LeafSizeZ}), {grid->NumNodes} nodes###tree_{index}");
        if (root.Opened)
            for (int level = 0; level < grid->NumLevels; level++)
                Cells(grid, level);
    }

    private void Cells(Quadtree* grid, int level)
    {
        var width = (grid->MaxX - grid->MinX + 1) / (1 << level);
        var height = (grid->MaxZ - grid->MinZ + 1) / (1 << level);
        using var layer = Tree.Node($"Level {level}, {width}x{height} cells ({Quadtree.NumNodesAtLevel(level)} nodes starting at {Quadtree.StartingNodeForLevel(level)})");
        if (!layer.Opened)
            return;
        var cells = grid->NodesAtLevel(level);
        for (int i = 0; i < cells.Length; i++)
        {
            ref var cell = ref cells[i];
            if (cell.Node.NodeLink.Next == null)
                continue;
            var (col, row) = Quadtree.CellCoords((uint)i);
            var x = grid->MinX + col * width;
            var z = grid->MinZ + row * height;
            using var branch = Tree.Node($"[{col}, {row}] ([{x}x{z}]-[{x + width}x{z + height}])###node_{level}_{i}");
            if (branch.Opened)
                foreach (var obj in cell.Colliders)
                    Inspect(obj);
            if (branch.Highlighted)
                foreach (var obj in cell.Colliders)
                    overlay.Highlight(obj, false);
        }
    }

    internal void Inspect(Collider* obj)
    {
        if (!Selection.Includes(obj))
            return;
        var type = obj->GetColliderType();
        var world = LayoutWorld.Instance();
        var layout = world == null ? null : world->ActiveLayout;
        var instance = layout == null ? null : LayoutAccess.FindInstance(layout, BitOperations.RotateLeft(obj->LayoutObjectId, 32));
        string flags = (obj->VisibilityFlags & 3) switch
        {
            1 => "raycast",
            2 => "global visit",
            3 => "raycast, global visit",
            _ => "none"
        };
        uint color = type switch
        {
            ColliderType.Mesh when Selection.IsStreamed(obj) => 0xff00ff00,
            ColliderType.Mesh when ((ColliderMesh*)obj)->MeshIsSimple => 0xff0000ff,
            _ when instance != null && instance->Id.Type is InstanceType.BgPart or InstanceType.CollisionBox => 0xffffffff,
            _ => 0xff00ffff
        };
        string label = $"{type} {(nint)obj:X}, layers={obj->LayerMask:X8}, layout-id={obj->LayoutObjectId:X16}, refs={obj->NumRefs}, material={obj->ObjectMaterialValue:X}/{obj->ObjectMaterialMask:X}, flags={flags}###{(nint)obj:X}";
        using var node = Tree.Node(label, false, color);
        if (ImGui.BeginPopupContextItem($"###popup{(nint)obj:X}"))
        {
            try { Selection.Edit(obj); }
            finally { ImGui.EndPopup(); }
        }
        if (node.Highlighted)
            Highlight(obj);
        if (!node.Opened)
            return;
        Tree.Item($"Raw flags: {obj->VisibilityFlags:X}");
        Describe(type, obj);
        if (instance != null)
            new LayoutObjectView(Tree, this).Describe("Layout instance:", layout, instance);
    }
}
