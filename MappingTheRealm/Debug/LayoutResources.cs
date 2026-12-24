using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;

namespace MappingTheRealm.Navigation.Debug;

internal static unsafe class LayoutResources
{
    internal static void Draw(InspectorTree tree, LayoutManager* map)
    {
        ref var paths = ref map->ResourcePaths;
        int count = paths.Strings.Count;
        using (var strings = tree.Node($"Strings ({count}, {paths.NumNulls} nulls)###strings", count == 0))
        {
            if (strings.Opened)
                Rows(tree, map, count, static (layout, index) => PathLabel(layout->ResourcePaths.Strings[index].Value));
        }

        using var resources = tree.Node("Resources");
        if (resources.Opened)
            Rows(tree, map, 4 + map->LayerGroupResourceHandles.Count, ResourceLabel);
    }

    internal static string PathLabel(RefCountedString* entry)
        => entry == null ? "null" : $"[{entry->NumRefs}] {entry->DataString}";

    internal static string ResourceLabel(LayoutManager* map, int index) => index switch
    {
        0 => Handle("LVB", map->LvbResourceHandle),
        1 => Handle("SVB", map->SvbResourceHandle),
        2 => Handle("LCB", map->LcbResourceHandle),
        3 => Handle("UWB", map->UwbResourceHandle),
        _ => Handle($"LGB {index - 4}", map->LayerGroupResourceHandles[index - 4].Value),
    };

    private static string Handle(string name, ResourceHandle* handle)
        => handle == null ? $"{name}: null" : $"{name}: {handle->FileName}";

    private delegate string Label(LayoutManager* map, int index);

    private static void Rows(InspectorTree tree, LayoutManager* map, int count, Label label)
    {
        var rows = ImGui.ImGuiListClipper();
        try
        {
            rows.Begin(count);
            while (rows.Step())
                for (int i = rows.DisplayStart; i < rows.DisplayEnd; ++i)
                    tree.Item(label(map, i));
        }
        finally
        {
            rows.Destroy();
        }
    }
}
