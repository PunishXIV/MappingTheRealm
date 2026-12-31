using System;
using MappingTheRealm.Navigation.TravelUI;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal static class DestinationTable
{
    internal static Vector4 StatusColor(bool? complete) => complete switch
    {
        true => new(0.39f, 0.88f, 0.63f, 1),
        false => new(1, 0.59f, 0.24f, 1),
        null => Vector4.One
    };

    internal static bool StatusIcon(bool? state, string yes = "Yes", string no = "No", string unknown = "Unknown",
        string? buttonId = null, bool inline = false)
    {
        var glyph = (state == true ? FontAwesomeIcon.Check : FontAwesomeIcon.Times).ToIconString();
        bool clicked = false;
        using (ImRaii.PushFont(UiBuilder.IconFont))
        using (ImRaii.PushColor(ImGuiCol.Text, StatusColor(state)))
        {
            if (!inline)
            {
                var width = ImGui.CalcTextSize(glyph).X + (buttonId == null ? 0 : 2 * ImGui.GetStyle().FramePadding.X);
                var space = ImGui.GetContentRegionAvail().X - width;
                if (space > 0) ImGui.SetCursorPosX(ImGui.GetCursorPosX() + space / 2);
            }
            if (buttonId == null) ImGui.TextUnformatted(glyph);
            else clicked = ImGui.SmallButton($"{glyph}##{buttonId}");
        }
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(state switch { true => L.T(yes), false => L.T(no), null => L.T(unknown) });
        return clicked;
    }

    internal const ImGuiTableFlags Flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable |
        ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerV | ImGuiTableFlags.Hideable;

    internal static void ExpansionFilter(IEnumerable<(uint Id, string Name)> expansions, ref uint? filter)
    {
        var widest = ImGui.CalcTextSize(L.T("All expansions")).X;
        foreach (var expansion in expansions) widest = MathF.Max(widest, ImGui.CalcTextSize(expansion.Name).X);
        UiWidgets.FitComboWidth(widest);
        var selected = filter;
        using var combo = ImRaii.Combo("##expansion", expansions.FirstOrDefault(e => e.Id == selected).Name ?? L.T("All expansions"));
        if (!combo) return;
        if (ImGui.Selectable(L.T("All expansions"), filter == null)) filter = null;
        foreach (var expansion in expansions.DistinctBy(e => e.Id))
            if (ImGui.Selectable(expansion.Name, filter == expansion.Id)) filter = expansion.Id;
    }

    internal static string Location(uint mapId, Vector2 position)
    {
        if (Svc.Data.GetExcelSheet<Map>().GetRowOrDefault(mapId) is not { SizeFactor: > 0 } map)
            return $"X {position.X:F1}, Z {position.Y:F1}";
        var coordinates = MapUtil.WorldToMap(position, map);
        return $"X {coordinates.X:F1}, Y {coordinates.Y:F1}";
    }

    internal static unsafe void OpenMap(uint territory, uint mapId)
    {
        var map = AgentMap.Instance();
        if (map != null) map->OpenMap(mapId, territory);
    }

    internal static unsafe void ShowOnMap(uint territory, uint mapId, Vector2 position)
    {
        var map = AgentMap.Instance();
        if (map == null) return;
        map->SetFlagMapMarker(territory, mapId, new Vector3(position.X, 0, position.Y));
        map->OpenMap(mapId, territory);
    }
}
