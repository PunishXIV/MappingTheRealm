using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using static MappingTheRealm.Navigation.TravelUI.UiWidgets;
using static MappingTheRealm.Navigation.TravelUI.WorldTravelTheme;

namespace MappingTheRealm.Navigation.TravelUI;

internal enum DestinationKind { MapFlag, Zone, Coordinates, Housing }

internal sealed partial class WorldTravelUI
{
    private static readonly string[] AllKindLabels = ["Map flag", "Zone", "Coordinates", "Housing"];
    private ReadOnlySpan<string> KindLabels => Array.ConvertAll(AllKindLabels, L.T).AsSpan(0, service.Shared.ShowWorldAndHousingUI ? AllKindLabels.Length : (int)DestinationKind.Housing);
    private DestinationKind destinationKind;

    internal DestinationKind Destination => destinationKind;

    internal bool CanStart => destinationKind switch
    {
        DestinationKind.MapFlag => MapUtils.ReadMapFlag() != null,
        DestinationKind.Housing => _housingWard is >= 1 and <= 30 && _housingPlot is >= 0 and <= 60,
        _ => _territory != 0 && !(TravelTerritories.IsHousing(_territory) && _destinationWard is < 1 or > 30),
    };

    internal void StartSelected() => Request(true);

    internal void PreviewSelected() => Request(false);

    private void Request(bool execute)
    {
        switch (destinationKind)
        {
            case DestinationKind.MapFlag:
                if (UseMapFlag()) RequestSelectedDestination(execute);
                else _message = L.T("No map flag is set.");
                break;
            case DestinationKind.Housing:
                var district = HousingTerritories[_housingDistrict];
                if (execute)
                    _ = TravelAsync(district, null, _housingWard, _housingPlot > 0 ? _housingPlot : null);
                else if (_housingPlot == 0)
                    _ = PreviewAsync(district, null, ward: _housingWard);
                else
                {
                    try { _ = PreviewAsync(district, RouteExecutor.ResolveHousingPlot(district, _housingPlot).Position, ward: _housingWard); }
                    catch (Exception ex) { _message = ex.Message; }
                }
                break;
            default:
                _usePosition = destinationKind == DestinationKind.Coordinates;
                RequestSelectedDestination(execute);
                break;
        }
    }

    internal float DestinationKindsWidth => SegmentedWidth(KindLabels);

    internal void DrawDestinationKinds(bool busy)
    {
        using var disabled = ImRaii.Disabled(busy);
        var kind = (int)destinationKind;
        if (Segmented("##destinationKind", KindLabels, ref kind)) destinationKind = (DestinationKind)kind;
    }

    private static void Label(string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Text3, text);
        ImGui.SameLine(ImGui.GetWindowContentRegionMin().X + Px(64));
    }

    internal void DrawDestinationRows(bool busy)
    {
        RefreshDestinations();
        using var disabled = ImRaii.Disabled(busy);
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(Px(3), Px(4)));
        switch (destinationKind)
        {
            case DestinationKind.MapFlag:
                Label(L.T("Target"));
                var start = ImGui.GetCursorScreenPos();
                var size = new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetFrameHeight());
                var draw = ImGui.GetWindowDrawList();
                draw.AddRectFilled(start, start + size, U32(Field), Rounding);
                Glyph(start + new Vector2(Px(14), size.Y / 2), FontAwesomeIcon.Flag, Accent, Px(11));
                var textY = start.Y + (size.Y - ImGui.GetTextLineHeight()) / 2;
                if (MapUtils.ReadMapFlag() is { } flag)
                {
                    var name = TravelTerritories.TerritoryName(flag.Territory);
                    draw.AddText(new Vector2(start.X + Px(26), textY), U32(Text), name);
                    draw.AddText(new Vector2(start.X + Px(26) + ImGui.CalcTextSize(name).X + Px(8), textY), U32(Text4),
                        $"{flag.Position.X:F1}, {flag.Position.Z:F1}");
                }
                else draw.AddText(new Vector2(start.X + Px(26), textY), U32(Text4), L.T("No map flag set. Place one on the map."));
                ImGui.Dummy(size);
                break;
            case DestinationKind.Zone:
                Label(L.T("Target"));
                ZoneButton(ImGui.GetContentRegionAvail().X);
                break;
            case DestinationKind.Coordinates:
                Label(L.T("Target"));
                ZoneButton(ImGui.GetContentRegionAvail().X);
                Label(L.T("Position"));
                var icon = ImGui.GetFrameHeight();
                var field = (ImGui.GetContentRegionAvail().X - 2 * icon - 4 * Px(3)) / 3;
                Coordinate("##x", ref _position.X, "X", field);
                Coordinate("##y", ref _position.Y, "Y (height)", field);
                Coordinate("##z", ref _position.Z, "Z", field);
                if (IconButton("##here", FontAwesomeIcon.Crosshairs, L.T("Use current position"), size: icon / ImGuiHelpersScale)) UseCurrentPosition();
                ImGui.SameLine();
                if (IconButton("##flag", FontAwesomeIcon.Flag, L.T("Use map flag"), size: icon / ImGuiHelpersScale) && !UseMapFlag()) _message = L.T("No map flag is set.");
                break;
            case DestinationKind.Housing:
                Label(L.T("District"));
                ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X);
                using (var combo = ImRaii.Combo("##district", TravelTerritories.TerritoryName(HousingTerritories[_housingDistrict])))
                    if (combo)
                        for (var i = 0; i < HousingTerritories.Length; ++i)
                            if (ImGui.Selectable(TravelTerritories.TerritoryName(HousingTerritories[i]), i == _housingDistrict))
                                _housingDistrict = i;
                Label(L.T("Ward"));
                Small("##ward", ref _housingWard, L.T("Ward 1-30"));
                ImGui.TextColored(Text3, L.T("Plot"));
                ImGui.SameLine(0, Px(6));
                Small("##plot", ref _housingPlot, L.T("Plot 1-60, or 0 for the ward entrance"));
                ImGui.NewLine();
                break;
        }
    }

    private static float ImGuiHelpersScale => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;

    private void ZoneButton(float width)
    {
        var label = _territory == 0 ? L.T("Choose a zone")
            : TravelTerritories.IsHousing(_territory) && _destinationWard is >= 1 and <= 30
                ? L.F($"{TravelTerritories.TerritoryName(_territory)} · ward {_destinationWard}")
                : TravelTerritories.TerritoryName(_territory);
        if (UiWidgets.Button($"{label}##zone", ButtonKind.Normal, width, ImGui.GetFrameHeight())) ImGui.OpenPopup("##zones");
        using var popup = ImRaii.Popup("##zones");
        if (!popup) return;
        using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, new Vector2(Px(6), Px(4)));
        DrawDestinationSelector();
        if (TravelTerritories.IsHousing(_territory))
        {
            ImGui.SetNextItemWidth(Px(80));
            ImGui.InputInt(L.T("Ward") + "##Destination", ref _destinationWard);
            if (_destinationWard is < 1 or > 30) ImGui.TextColored(Text4, L.T("Choose a ward from 1 to 30."));
        }
    }

    private static void Coordinate(string id, ref float value, string tooltip, float width)
    {
        ImGui.SetNextItemWidth(width);
        ImGui.InputFloat(id, ref value, 0, 0, "%.1f");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
        ImGui.SameLine();
    }

    private static void Small(string id, ref int value, string tooltip)
    {
        ImGui.SetNextItemWidth(Px(56));
        ImGui.InputInt(id, ref value, 0, 0);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
        ImGui.SameLine(0, Px(10));
    }

    private void UseCurrentPosition()
    {
        if (Svc.Objects.LocalPlayer is not { } player) return;
        _territory = Svc.ClientState.TerritoryType;
        _position = player.Position;
        _usePosition = true;
        _destinationWard = TravelTerritories.IsHousing(_territory) ? MappingAddressBookUI.GetHousingWard() ?? 0 : 0;
        SyncDestinationSelection();
    }
}
