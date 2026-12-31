using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Group;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Entry = MappingTheRealm.Navigation.SceneFiles.LayoutEntry;

namespace MappingTheRealm.Navigation.Debug;

internal unsafe sealed class LayoutComparison(InspectorTree tree, WorldOverlay drawer, CollisionInspector collision)
{
    [Flags]
    private enum State { None = 0, InFile = 1, InGame = 2, InGameMismatch = 4, HasCollider = 8 }

    private struct Row(ulong key, Entry entry, bool fromFile)
    {
        internal readonly Entry Info = entry;
        internal readonly bool FromFile = fromFile;
        internal readonly uint Id = (uint)(key >> 32);
        internal readonly uint Sub = (uint)key;
        internal ILayoutInstance* Instance;
        internal Collider* Collider;

        internal readonly State Status =>
            (FromFile ? State.InFile : 0) |
            (Instance != null ? State.InGame : 0) |
            (Info.Expected != (Instance != null) ? State.InGameMismatch : 0) |
            (Collider != null ? State.HasCollider : 0);
    }

    private readonly Dictionary<ulong, Row> rows = [];
    private readonly bool[] grouping = [true, true, true, false];
    private string search = "";
    private bool differences, collidersOnly;
    private readonly List<Row> visible = [];
    private readonly SceneFiles.LayoutIndex index = new(
        static name => Svc.Data.GetFile(name)?.Data,
        static message => Svc.Log.Error(message));

    internal void Draw(LayoutManager* layout, LayoutObjectView owner)
    {
        if (layout == null)
        {
            index.Reset();
            return;
        }
        var active = LayoutAccess.FindFilter(layout);
        var territory = active == null ? layout->TerritoryTypeId : active->TerritoryTypeId;
        var duty = active == null ? layout->CfcId : active->CfcId;
        if (EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(territory) is not { } sheet)
            return;
        using var root = tree.Node($"Comparison: Territory {territory}/{duty} '{sheet.Bg}'###comparison");
        if (!root.Opened)
        {
            index.Reset();
            return;
        }

        var current = layout->ActiveFestivals;
        Span<(ushort, ushort)> phases = stackalloc (ushort, ushort)[current.Length];
        for (int i = 0; i < phases.Length; i++)
            phases[i] = (current[i].Id, current[i].Phase);
        var files = index.Scan($"bg/{sheet.Bg}.lvb", active == null ? 0 : active->Key, phases);

        try
        {
            rows.EnsureCapacity(files.Count);
            foreach (var (key, entry) in files)
                rows.Add(key, new(key, entry, true));
            foreach (var (_, instances) in layout->InstancesByType)
            {
                if (instances.Value == null) continue;
                foreach (var (key, value) in *instances.Value)
                {
                    var obj = value.Value;
                    if (obj == null || obj->Layer == null) continue;
                    ref var row = ref CollectionsMarshal.GetValueRefOrAddDefault(rows, key, out bool known);
                    if (!known)
                    {
                        var data = new Entry(obj->Layer->LayerGroupId, obj->Id.LayerKey, obj->Id.Type, true);
                        row = new(((ulong)obj->Id.InstanceKey << 32) | obj->SubId, data, false);
                    }
                    row.Instance = obj;
                    row.Collider = obj->GetCollider();
                }
            }

            ImGui.SetNextItemWidth(220);
            ImGui.InputText(L.T("Search type, ID or layer"), ref search, 255);
            UiWidgets.SwitchLabel(L.T("Differences only"), ref differences);
            ImGui.SameLine();
            UiWidgets.SwitchLabel(L.T("With collider"), ref collidersOnly);
            ImGui.SameLine();
            if (ImGui.SmallButton(L.T("Reset filters"))) { search = ""; differences = collidersOnly = false; }
            ImGui.TextDisabled(L.T("Group by"));
            ImGui.SameLine();
            UiWidgets.SwitchLabel(L.T("Layer group"), ref grouping[0]);
            ImGui.SameLine();
            UiWidgets.SwitchLabel(L.T("Layer"), ref grouping[1]);
            ImGui.SameLine();
            UiWidgets.SwitchLabel(L.T("Type"), ref grouping[2]);
            ImGui.SameLine();
            UiWidgets.SwitchLabel(L.T("Material"), ref grouping[3]);
            int unexpected = 0;
            foreach (var item in rows.Values)
            {
                bool mismatch = !item.FromFile || (item.Status & State.InGameMismatch) != 0;
                if (mismatch) unexpected++;
                if (differences && !mismatch || collidersOnly && item.Collider == null) continue;
                if (search.Length > 0 && !Label(item).Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
                visible.Add(item);
            }
            ImGui.TextDisabled(L.F($"{visible.Count:N0} of {rows.Count:N0} objects    {unexpected:N0} differences"));
            Render(visible, 0, owner);
        }
        finally
        {
            rows.Clear();
            visible.Clear();
        }
    }

    private void Render(IEnumerable<Row> items, int depth, LayoutObjectView owner)
    {
        while (depth < grouping.Length && !grouping[depth])
            depth++;
        if (depth == grouping.Length)
        {
            foreach (var row in items)
                DrawRow(row, owner);
            return;
        }

        foreach (var group in items.GroupBy(row => depth switch
        {
            0 => ((ulong)row.Info.Group, 0ul),
            1 => ((ulong)row.Info.Layer, 0ul),
            2 => ((ulong)row.Info.Type, 0ul),
            _ => Material(row.Instance)
        }))
        {
            var (key, mask) = group.Key;
            using var branch = tree.Node(depth switch
            {
                0 => $"Layer group {(int)key}",
                1 => $"Layer {key:X}",
                2 => $"Type {(InstanceType)key}",
                _ => $"Material {key:X}/{mask:X}"
            });
            if (branch.Opened)
                Render(group, depth + 1, owner);
        }
    }

    private static (ulong, ulong) Material(ILayoutInstance* obj)
    {
        if (obj == null)
            return default;
        if (obj->Id.Type == InstanceType.BgPart)
        {
            var part = (BgPartsLayoutInstance*)obj;
            return (((ulong)part->CollisionMaterialIdHigh << 32) | part->CollisionMaterialIdLow,
                ((ulong)part->CollisionMaterialMaskHigh << 32) | part->CollisionMaterialMaskLow);
        }
        if (obj->Id.Type == InstanceType.CollisionBox)
        {
            var box = (CollisionBoxLayoutInstance*)obj;
            return (((ulong)box->MaterialIdHigh << 32) | box->MaterialIdLow, ((ulong)box->MaterialMaskHigh << 32) | box->MaterialMaskLow);
        }
        ulong id = 0, mask = 0;
        if (obj->Id.Type == InstanceType.SharedGroup)
        {
            foreach (var child in ((SharedGroupLayoutInstance*)obj)->Instances.Instances)
            {
                var (bits, enabled) = Material(child.Value->Instance);
                id |= bits;
                mask |= enabled;
            }
        }
        return (id, mask);
    }

    private static string Label(in Row row) => $"{row.Info.Type} {row.Id:X8}.{row.Sub:X8} L{row.Info.Layer:X4} LG{row.Info.Group:X}: in-file={row.FromFile}, in-game={(nint)row.Instance:X}, coll={(nint)row.Collider:X}###{row.Id:X}.{row.Sub:X}";

    private void DrawRow(in Row row, LayoutObjectView owner)
    {
        var label = Label(row);
        var status = row.Status;
        uint color = !row.FromFile ? 0xFF0000FF :
            (status & State.InGameMismatch) != 0 ? 0xFFFF00FF :
            row.Instance == null ? 0xFF00FFFF :
            row.Collider == null ? 0xFF00FF00 : 0xFFFFFFFF;
        using var node = tree.Node(label, row.Instance == null, color);
        if (node.Highlighted)
        {
            if (row.Collider != null)
                collision.Highlight(row.Collider);
            else if (row.Instance != null)
                drawer.DrawWorldLine(Svc.Objects.LocalPlayer?.Position ?? default, *row.Instance->GetTranslationImpl(), 0xFFFF00FF);
        }
        if (node.Hovered)
            ImGui.SetTooltip(status.ToString());
        if (node.Opened && row.Instance != null)
            owner.Inspect("Game", row.Instance->Layout, row.Instance);
    }
}
