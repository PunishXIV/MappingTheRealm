using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Numerics;
using static MappingTheRealm.Navigation.TravelUI.UiWidgets;

namespace MappingTheRealm.Navigation;

internal sealed class ThemePage(UiLayout layout, Action save)
{
    private static readonly UiThemeKind[] Kinds = Enum.GetValues<UiThemeKind>();
    private static readonly RouteStyle[] RouteStyles = Enum.GetValues<RouteStyle>();
    private readonly string[] names = new string[Kinds.Length];
    private bool changed;

    internal void Draw()
    {
        for (var i = 0; i < Kinds.Length; i++) names[i] = L.T(Kinds[i].ToString());
        using (var column = Column("##themeLeft", 0, 2))
            if (column)
            {
                using (BeginCard(L.T("Theme")))
                {
                    var selected = Array.IndexOf(Kinds, WorldTravelTheme.Kind);
                    if (Segmented("##theme", names, ref selected)) Select(Kinds[selected]);
                }
                using (BeginCard(L.T("Route in the world")))
                    DrawRouteStyle(NavigationPreferences.Current);
                using (BeginCard(L.T("Copy into custom theme")))
                    DrawPresets();
            }
        using (var column = Column("##themeRight", 1, 2))
            if (column)
                using (BeginCard(L.T("Custom theme")))
                {
                    if (WorldTravelTheme.Kind != UiThemeKind.Custom) Note(L.T("Select the custom theme to edit it."));
                    using (ImRaii.Disabled(WorldTravelTheme.Kind != UiThemeKind.Custom))
                        DrawColors(WorldTravelTheme.Custom);
                }
        if (!changed || ImGui.IsAnyItemActive()) return;
        changed = false;
        save();
    }

    private void Select(UiThemeKind kind)
    {
        WorldTravelTheme.Kind = kind;
        save();
    }

    private static void DrawRouteStyle(NavigationPreferences prefs)
    {
        var display = prefs.Display;
        var start = ControlRow(L.T("Style"));
        using (var combo = ImRaii.Combo("##routeStyle", L.T(display.RouteStyle.ToString())))
            if (combo)
                foreach (var style in RouteStyles)
                    if (ImGui.Selectable(L.T(style.ToString()), display.RouteStyle == style) && display.RouteStyle != style)
                    {
                        display.RouteStyle = style;
                        prefs.NotifyModified();
                    }
        EndSettingRow(start);
        if (display.RouteStyle == RouteStyle.Line) return;
        start = ControlRow(L.T("Density"));
        if (ImGui.SliderFloat("##trailDensity", ref display.TrailDensity, RouteTrail.MinDensity, RouteTrail.MaxDensity, "%.2fx", ImGuiSliderFlags.AlwaysClamp))
            prefs.NotifyModified();
        EndSettingRow(start);
    }

    private void DrawPresets()
    {
        Note(L.T("Hold Ctrl and click a theme. This replaces your custom colors."));
        using var disabled = ImRaii.Disabled(!ImGui.GetIO().KeyCtrl);
        for (var i = 0; i < Kinds.Length; i++)
        {
            if (Kinds[i] == UiThemeKind.Custom) continue;
            if (i > 0) ImGui.SameLine();
            if (!ImGui.Button(names[i])) continue;
            layout.CustomTheme = WorldTravelTheme.Custom = WorldTravelTheme.CustomFrom(Kinds[i]);
            Select(UiThemeKind.Custom);
        }
    }

    private void DrawColors(CustomTheme theme)
    {
        Row("Window background", theme.Background, true, true);
        Row("Bars", theme.Bars, true, true);
        Row("Panels", theme.Panels, true, true);
        Row("Borders", theme.Borders, true);
        Row("Accent", theme.Accent, true);
        Row("Icons and logo", theme.Icons, true);
        Row("Route line", theme.Route, true);
        Row("Buttons and fields", theme.Controls);
        Row("Text", theme.Text);
        Row("Success", theme.Success);
        Row("Warning", theme.Warning);
        Row("Danger", theme.Danger);
        var start = ControlRow(L.T("Corner rounding"));
        var rounding = theme.Rounding;
        if (ImGui.SliderFloat("##rounding", ref rounding, 0, 12, "%.0f", ImGuiSliderFlags.AlwaysClamp))
        {
            theme.Rounding = rounding;
            changed = true;
        }
        EndSettingRow(start);
    }

    private void Row(string label, ThemeColor part, bool allowPride = false, bool alpha = false)
    {
        var start = ImGui.GetCursorScreenPos();
        var side = ImGui.GetFrameHeight();
        var pride = L.T("Pride");
        SettingRow(L.T(label), side + Px(8 + 28 + 6) + ImGui.CalcTextSize(pride).X, side);
        using var id = ImRaii.PushId(label);
        var color = part.Color;
        using (ImRaii.Disabled(part.Pride))
            if (ImGui.ColorEdit4("##color", ref color, ImGuiColorEditFlags.NoInputs | ImGuiColorEditFlags.NoLabel |
                (alpha ? ImGuiColorEditFlags.AlphaBar | ImGuiColorEditFlags.AlphaPreviewHalf : ImGuiColorEditFlags.NoAlpha)))
            {
                part.Color = color;
                changed = true;
            }
        if (allowPride)
        {
            ImGui.SameLine(0, Px(8));
            var on = part.Pride;
            if (SwitchLabel(pride, ref on))
            {
                part.Pride = on;
                changed = true;
            }
        }
        EndSettingRow(start);
    }
}
