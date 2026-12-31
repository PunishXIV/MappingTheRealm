using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;

namespace MappingTheRealm.Navigation.Debug;

internal unsafe sealed class LayoutInspector
{
    private readonly InspectorTree tree = new();
    private readonly CollisionInspector collision;
    private readonly LayoutFileViewer files;
    private readonly LayoutComparison comparison;
    private readonly LayoutObjectView objects;

    internal LayoutInspector(WorldOverlay drawer, CollisionInspector collision)
    {
        this.collision = collision;
        objects = new(tree, collision);
        files = new(tree);
        comparison = new(tree, drawer, collision);
    }

    internal void Draw()
    {
        var world = LayoutWorld.Instance();
        if (world == null || world->ActiveLayout == null || world->ActiveLayout->InitState != 7)
        {
            ImGui.TextDisabled(L.T("Waiting for the active layout."));
            return;
        }
        var map = world->ActiveLayout;
        var id = Svc.ClientState.TerritoryType;
        ImGui.TextUnformatted(L.F($"T{id}    Layout {map->TerritoryTypeId}    Filter {map->LayerFilterKey:X}    {world->LoadedLayouts.Count} loaded"));
        ImGui.TextDisabled(L.F($"Duty {map->CfcId}    Festival state {map->FestivalStatus}    Last update {world->MillisecondsSinceLastUpdate} ms ago"));
        using var tabs = ImRaii.TabBar("##layoutViews");
        if (!tabs) return;
        using (var tab = ImRaii.TabItem(L.T("Live scene")))
            if (tab) World(world);
        using (var tab = ImRaii.TabItem(L.T("Layout files")))
            if (tab)
                if (EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(id) is { } zone)
                    files.Draw($"Territory {id}", $"bg/{zone.Bg}.lvb");
        using (var tab = ImRaii.TabItem(L.T("Compare with files")))
            if (tab) comparison.Draw(map, objects);
    }

    private InspectorTree.Branch Manager(string title, IManagerBase* manager, string detail = "")
    {
        string owner = manager == null ? "" : $" (owner={(nint)manager->Owner:X}, id={manager->Id:X})";
        return tree.Node($"{title} {(nint)manager:X}{owner} {detail}###{title}_{(nint)manager:X}", manager == null);
    }

    private void World(LayoutWorld* world)
    {
        using var root = Manager("World", &world->IManagerBase, $"t={world->MillisecondsSinceLastUpdate}ms");
        if (!root.Opened)
            return;
        Layout("Global", world->GlobalLayout);
        Layout("Active", world->ActiveLayout);
        var count = world->LoadedLayouts.Count;
        using var loaded = tree.Node($"Loaded layouts: {count}###loaded", count == 0);
        if (loaded.Opened)
            foreach (var (key, entry) in world->LoadedLayouts)
                Layout($"Terr {(int)key} (lvb crc={key >> 32:X})", entry);
    }

    private void Layout(string name, LayoutManager* map)
    {
        using var row = Manager($"{name} layout", map == null ? null : &map->IManagerBase);
        if (!row.Opened || map == null)
            return;
        tree.Item($"Init state: {map->InitState}");
        tree.Item($"Init args: type={map->Type}, terrType={map->TerritoryTypeId}, cfc={map->CfcId}, filter-key={map->LayerFilterKey:X}");
        tree.Item($"Festivals: status={map->FestivalStatus} [{LayoutLabels.Festivals(map->ActiveFestivals)}]");
        tree.Item($"Streaming mgr: {(nint)map->StreamingManager:X}");
        tree.Item($"Env mgr: {(nint)map->Environment:X}");
        tree.Item($"OBSet mgr: {(nint)map->OBSetManager:X}");
        tree.Item($"Streaming params: force-update={map->ForceUpdateAllStreaming}, skip-terrain-coll={map->SkipAddingTerrainCollider}");
        tree.Item($"Streaming origin: forced={map->ForcedStreamingOrigin}, last={map->LastUpdatedStreamingOrigin}, type={map->StreamingOriginType}");
        tree.Item($"Last-update: time={map->LastUpdateDT:f3}, flip={map->LastUpdateOdd}");
        LayoutResources.Draw(tree, map);
        Terrain(map);
        Layers(map);
        Instances(map);
        Paths(map);
        Shapes(map);
        Filters(map);
    }

    private void Terrain(LayoutManager* map)
    {
        var count = map->Terrains.Count;
        using var list = tree.Node($"Terrain ({count})###terrains", count == 0);
        if (!list.Opened)
            return;
        foreach (var (key, entry) in map->Terrains)
        {
            var terrain = entry.Value;
            var state = tree.Item($"{key:X8} = {(nint)terrain:X}, path={terrain->PathString}, coll={(nint)terrain->Collider:X}");
            if (state.Highlighted && terrain->Collider != null)
                collision.Highlight(&terrain->Collider->Collider);
        }
    }

    private void Layers(LayoutManager* map)
    {
        var count = map->Layers.Count;
        using var list = tree.Node($"Layers ({count})###layers", count == 0);
        if (!list.Opened)
            return;
        foreach (var (key, entry) in map->Layers)
        {
            var layer = entry.Value;
            var size = layer->Instances.Count;
            using var branch = tree.Node($"[{key:X4}] LG{layer->LayerGroupId}, festival={layer->FestivalId}/{layer->FestivalSubId}, flags={layer->Flags:X}, {size} instances == {(nint)layer:X}", size == 0);
            if (branch.Opened)
                foreach (var (id, obj) in layer->Instances)
                    objects.Inspect($"{id:X8}", map, obj.Value);
        }
    }

    private void Instances(LayoutManager* map)
    {
        var count = map->InstancesByType.Count;
        using var list = tree.Node($"Instances ({count} types)###insts", count == 0);
        if (!list.Opened)
            return;
        foreach (var (type, group) in map->InstancesByType)
        {
            using var branch = tree.Node($"{type} ({group.Value->Count} instances)##{type}");
            if (branch.Opened)
                foreach (var (id, obj) in *group.Value)
                    objects.Inspect($"{id >> 32:X8}.{(uint)id:X8}", map, obj.Value);
        }
    }

    private void Paths(LayoutManager* map)
    {
        var count = map->CrcToPath.Count;
        using var list = tree.Node($"Paths ({count})###paths", count == 0);
        if (list.Opened)
            foreach (var (crc, path) in map->CrcToPath)
                tree.Item(path.Value == null ? $"{crc:X8} = null" : $"{crc:X8} = [{path.Value->NumRefs}] {path.Value->DataString}");
    }

    private void Shapes(LayoutManager* map)
    {
        var count = map->CrcToAnalyticShapeData.Count;
        using var list = tree.Node($"Analytic shapes ({count})###shapes", count == 0);
        if (list.Opened)
            foreach (var (crc, shape) in map->CrcToAnalyticShapeData)
                objects.Shape($"{crc.Key:X8} =", shape);
    }

    private void Filters(LayoutManager* map)
    {
        var count = map->Filters.Count;
        using var list = tree.Node($"Filters ({count})", count == 0);
        if (!list.Opened)
            return;
        var active = LayoutAccess.FindFilter(map);
        foreach (var (key, entry) in map->Filters)
        {
            var filter = entry.Value;
            tree.Item($"{key:X} = terr={filter->TerritoryTypeId} cfc={filter->CfcId}{(filter == active ? " (active)" : "")}");
        }
    }
}
