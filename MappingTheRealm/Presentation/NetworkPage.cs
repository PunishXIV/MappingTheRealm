using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Lumina.Excel.Sheets;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.Enums;

namespace MappingTheRealm.Navigation;

internal sealed class NetworkPage(NavigationSession session)
{
    private Task<Connection[]>? task;
    private uint source, captured;
    private ulong character;
    private bool available;
    private string search = "";
    private object? fromWidthRows;
    private float fromWidth;
    private Connection? selected;
    private Task? trip;
    private readonly ZoneMapView view = new();
    private Map[] maps = [];
    private uint floor;
    private bool scroll;

    private void Browse(uint territory)
    {
        source = territory;
        selected = null;
        search = "";
        var primary = Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(source)?.Map.RowId ?? 0;
        maps = Svc.Data.GetExcelSheet<Map>().Where(m => m.SizeFactor > 0 &&
            (m.TerritoryType.RowId == source || m.RowId == primary) && m.Id.ToString().Length > 0)
            .OrderByDescending(m => m.RowId == primary).ThenBy(m => m.RowId).ToArray();
        ShowFloor(source == captured ? Svc.ClientState.MapId : primary);
    }

    private void ShowFloor(uint id)
    {
        var index = Array.FindIndex(maps, m => m.RowId == id);
        Map? map = maps.Length == 0 ? null : maps[Math.Max(0,index)];
        floor = map?.RowId ?? 0;
        view.Load(map);
    }

    private static string Label(Map map)
    {
        var name = map.PlaceNameSub.ValueNullable?.Name.ExtractText();
        return string.IsNullOrWhiteSpace(name) ? L.F($"Map {map.RowId}") : $"{name} ({map.RowId})";
    }

    internal void Draw()
    {
        var current = (uint)Svc.ClientState.TerritoryType;
        if (Svc.Objects.LocalPlayer == null) return;
        if (task == null || character != Svc.PlayerState.ContentId || captured != current)
        {
            character = Svc.PlayerState.ContentId;
            captured = current;
            Browse(current);
            task = session.Travel.NetworkAsync(current);
        }
        if (ImGui.SmallButton(L.T("Refresh"))) { task = null; return; }
        if (!task.IsCompletedSuccessfully)
        {
            ImGui.TextWrapped(L.Message(task.Exception?.GetBaseException().Message) ?? L.T("Reading transport network..."));
            return;
        }
        var rows = task.Result;
        ImGui.SameLine();
        if (fromWidthRows != rows)
        {
            fromWidthRows = rows;
            fromWidth = 0;
            foreach (var row in rows) fromWidth = MathF.Max(fromWidth, ImGui.CalcTextSize($"{TravelTerritories.TerritoryName(row.From)} (T{row.From})").X);
        }
        UiWidgets.FitComboWidth(fromWidth);
        using (var combo = ImRaii.Combo(L.T("From"), TravelTerritories.TerritoryName(source)))
            if (combo)
                foreach (var t in rows.Select(r=>r.From).Distinct().OrderBy(TravelTerritories.TerritoryName))
                    if (ImGui.Selectable($"{TravelTerritories.TerritoryName(t)} (T{t})",source==t))
                        Browse(t);
        ImGui.SameLine();
        if (ImGui.SmallButton(L.T("Current zone"))) Browse(current);
        ImGui.SameLine();
        UiWidgets.SwitchLabel(L.T("Available only"),ref available);
        if (maps.Length > 1)
        {
            var widest = 0f;
            foreach (var map in maps) widest = MathF.Max(widest, ImGui.CalcTextSize(Label(map)).X);
            UiWidgets.FitComboWidth(widest);
            using var floors = ImRaii.Combo(L.T("Floor"), Label(maps.First(m => m.RowId == floor)));
            if (floors)
                foreach (var map in maps)
                    if (ImGui.Selectable(Label(map), floor == map.RowId)) ShowFloor(map.RowId);
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##network",L.T("Filter connections by name, destination or travel method"),ref search,120);
        var links = rows.Where(r=>r.From==source && (!available || r.Available) &&
            $"{r.Name} {r.Destination} {r.Mode} {ModeLabel(r.Mode)}".Contains(search,StringComparison.OrdinalIgnoreCase)).Distinct()
            .OrderBy(r=>r.Destination).ThenBy(r=>r.Name).ToArray();
        if (selected == null || !links.Contains(selected)) selected = links.FirstOrDefault();
        DrawMap(links);
        if (selected == null) { ImGui.TextDisabled(L.T("No indexed connections for this selection.")); return; }
        ImGui.TextWrapped($"{selected.Name} → {selected.Destination}     {selected.Mode}     {selected.Gil} gil");
        using (ImRaii.Disabled(session.Travel.IsPathing || trip is {IsCompleted:false}))
            if (ImGui.Button(L.T("Travel to departure"))) trip=session.Travel.ApproachAsync(selected.From,selected.Departure,3);
        ImGui.SameLine();
        if (ImGui.Button(L.T("Browse destination"))) { Browse(selected.To); return; }
        if (trip?.Exception is {} ex) ImGui.TextWrapped(L.Message(ex.GetBaseException().Message));
        using var table = ImRaii.Table("##edges",4,DestinationTable.Flags,new Vector2(0,-1));
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0,1);
        foreach (var name in new[]{"Departure","Destination","Method","Requirements"}) ImGui.TableSetupColumn(L.T(name));
        ImGui.TableHeadersRow();
        for (int i=0;i<links.Length;i++)
        {
            var r=links[i];
            using var id=ImRaii.PushId(i);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Selectable(r.Name,selected==r,ImGuiSelectableFlags.SpanAllColumns))
            {
                selected = r;
                if (r.MapId != 0 && maps.Any(m => m.RowId == r.MapId)) ShowFloor(r.MapId);
                view.Center(r.Departure);
            }
            if (scroll && selected == r) { ImGui.SetScrollHereY(); scroll = false; }
            ImGui.TableNextColumn(); ImGui.TextWrapped(r.Destination);
            ImGui.TableNextColumn(); ImGui.TextUnformatted(ModeLabel(r.Mode));
            ImGui.TableNextColumn(); DestinationTable.StatusIcon(r.Available, L.T("Requirements met"), L.T("Unavailable"));
        }
    }

    private void DrawMap(Connection[] links)
    {
        var area = ImGui.GetContentRegionAvail();
        var size = new Vector2(Math.Max(1, Math.Min(area.X, area.Y * 0.58f)));
        var origin = ImGui.GetCursorScreenPos();
        if (!view.Draw(size)) return;
        var draw = ImGui.GetWindowDrawList();
        var radius = ImGui.GetFontSize() * 0.8f;
        var nearest = radius * radius;
        IGrouping<Vector3,Connection>? hovered = null;
        var unknown = false;
        draw.PushClipRect(origin, origin + size, true);
        ImGui.PushFont(UiBuilder.IconFont);
        foreach (var group in links.GroupBy(l => l.Departure))
        {
            var row = group.FirstOrDefault(l => l == selected) ?? group.FirstOrDefault(l => l.Available) ?? group.First();
            if (maps.Length > 1 && row.MapId != 0 && row.MapId != floor && maps.Any(m => m.RowId == row.MapId)) continue;
            if (!view.Project(row.Departure, out var pos)) continue;
            var glyph = Icon(row.Mode).ToIconString();
            if (row == selected) draw.AddCircle(pos,radius+3,0xffffffff,24,2);
            draw.AddCircleFilled(pos,radius,0xf0201814);
            draw.AddText(pos-ImGui.CalcTextSize(glyph)/2,ImGui.GetColorU32(DestinationTable.StatusColor(row.Available)),glyph);
            if (maps.Length > 1 && row.MapId != floor)
            {
                unknown = true;
                draw.AddCircle(pos,radius,0xffdddddd,24,1);
            }
            var distance = Vector2.DistanceSquared(ImGui.GetMousePos(),pos);
            if (view.Hovering && distance < nearest) { nearest = distance; hovered = group; }
        }
        ImGui.PopFont();
        if (source == captured && floor == Svc.ClientState.MapId && Svc.Objects.LocalPlayer is { } player &&
            view.Project(player.Position, out var here))
        {
            draw.AddCircleFilled(here,6,0xff211917);
            draw.AddCircleFilled(here,4,0xffffda43);
        }
        draw.PopClipRect();
        if (hovered != null)
        {
            var routes = hovered.OrderByDescending(r => r.Available).ToArray();
            var index = Array.IndexOf(routes, selected);
            if (view.Clicked)
            {
                index = (index + 1) % routes.Length;
                selected = routes[index];
                scroll = true;
            }
            var row = routes[Math.Max(0,index)];
            ImGui.SetTooltip($"{row.Name} → {row.Destination}\n{ModeLabel(row.Mode)}   {row.Gil:N0} gil   {(row.Available ? L.T("Available") : L.T("Unavailable"))}" +
                Requirements(row) + (routes.Length > 1 ? L.F($"\n{Math.Max(0,index)+1} / {routes.Length}   Click to cycle destinations") : L.T("\nClick to select")));
        }
        if (area.X > size.X + 145)
        {
            ImGui.SameLine();
            ImGui.BeginGroup();
            ImGui.TextColored(DestinationTable.StatusColor(true), L.T("Available"));
            ImGui.TextColored(DestinationTable.StatusColor(false), L.T("Unavailable"));
            if (source == captured && floor == Svc.ClientState.MapId)
                ImGui.TextColored(new Vector4(0.26f,0.85f,1,1), L.T("You"));
            ImGui.Spacing();
            foreach (var mode in links.Select(l => l.Mode).Distinct().Order())
            {
                ImGui.PushFont(UiBuilder.IconFont);
                ImGui.TextUnformatted(Icon(mode).ToIconString());
                ImGui.PopFont();
                ImGui.SameLine();
                ImGui.TextUnformatted(ModeLabel(mode));
            }
            ImGui.Spacing();
            ImGui.TextDisabled(L.T("Scroll to zoom"));
            ImGui.TextDisabled(L.T("Drag to pan"));
            if (unknown) ImGui.TextWrapped(L.T("Thin rings mark stops with an unknown floor."));
            ImGui.EndGroup();
        }
    }

    private static string ModeLabel(TravelMode mode) => L.T(mode switch
    {
        TravelMode.ExitRange => "Zone exit",
        TravelMode.ChocoboPorter => "Chocobo porter",
        TravelMode.EventPathMove => "Event passage",
        TravelMode.MoonTravel => "Moon travel",
        _ => mode.ToString()
    });

    private static FontAwesomeIcon Icon(TravelMode mode) => mode switch
    {
        TravelMode.Aethernet => FontAwesomeIcon.Gem,
        TravelMode.ExitRange => FontAwesomeIcon.DoorOpen,
        TravelMode.ChocoboPorter => FontAwesomeIcon.Horse,
        TravelMode.Warp => FontAwesomeIcon.ExchangeAlt,
        TravelMode.Portal => FontAwesomeIcon.Dungeon,
        TravelMode.MoonTravel => FontAwesomeIcon.Moon,
        _ => FontAwesomeIcon.Route
    };

    private static string Requirements(Connection row)
    {
        if (row.Passage is not { } passage) return row.Mode switch
        {
            TravelMode.Aethernet => "\n" + L.T("Aethernet access"),
            TravelMode.ChocoboPorter => "\n" + L.T("Porter access"),
            _ => ""
        };
        var level = passage.MinLevelRequirement;
        var text = level > 0 ? L.F($"\nLevel {level}") : "";
        var quests = passage.RequiredQuests.Where(q => q != 0).Select(q =>
            Svc.Data.GetExcelSheet<Quest>().GetRowOrDefault(q)?.Name.ExtractText() ?? L.F($"Quest {q}"));
        return text + string.Concat(quests.Select((name,i) => (i == 0 ? "\n" : L.T(passage.CompleteParam == 1 ? " and " : " or ")) + name));
    }
}
