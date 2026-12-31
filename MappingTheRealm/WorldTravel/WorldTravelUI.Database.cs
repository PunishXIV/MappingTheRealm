using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;

namespace MappingTheRealm.Navigation.TravelUI;

internal sealed partial class WorldTravelUI
{
    private static readonly string[] PlaceCategories = ["Menders", "Shop NPCs", "Summoning Bells"];
    private static readonly string[] ShopCategories = ["All shops", "Gil shops", "Special shops", "Inclusion shops",
        "Grand Company shops", "Free Company shops", "FATE shops", "Collectables shops", "Disposal shops",
        "Fitting shops", "Lottery exchange shops"];
    private TravelPlace[]? places;
    private Task<(TravelPlace[] Places, int Ward)>? placesTask;
    private string placeError = string.Empty;
    private string placeSearch = string.Empty;
    private int placeCategory;
    private int shopCategory;
    private int placePage;
    private uint placeArea;
    private int placeSortColumn = 2;
    private bool placeSortDescending;
    private readonly string[] placeColumnFilters = ["", "", "", ""];
    private int databaseWard = 1;
    private readonly CancellationTokenSource databaseLifetime = new();
    private static readonly string[] DataKinds =
    [
        "Territories", "Aetherytes", "WKS Aethernet", "Warps", "Area Exits", "Pop Ranges",
        "Warp NPCs", "Warp Objects", "ENPCs", "Menders", "Portals", "Chocobo Porters",
        "Mutex Warps", "World Anchors", "Warp Instances", "Scripted Rides",
    ];
    private int dataKind;
    private int loadedDataKind = -1;
    private string dataSearch = string.Empty;
    private string dataError = string.Empty;
    private int dataSortColumn;
    private bool dataSortDescending;
    private string[] dataColumnFilters = [];
    private Task<(WorldTravel.TravelDataTable Table, int Nodes, int Edges)>? dataTask;
    private WorldTravel.TravelDataTable? dataTable;
    private object?[][]? filteredData;
    private int dataNodes;
    private int dataEdges;

    private bool startedTravel;
    internal bool DrawDatabase()
    {
        startedTravel = false;
        DrawPlaces(_active);
        return startedTravel;
    }

    private static bool Button(string label, bool enabled = true)
    {
        using var disabled = ImRaii.Disabled(!enabled);
        return ImGui.Button(label);
    }

    internal void DrawData()
    {
        ImGui.TextWrapped(L.T("Inspect the travel graph sources used by route planning."));
        ImGui.TextUnformatted(L.T("Data type"));
        ComboSize(DataKinds.Select(L.T));
        if (ImGui.BeginCombo("##travelDataKind", L.T(DataKinds[dataKind]), ImGuiComboFlags.HeightRegular))
        {
            for (var index = 0; index < DataKinds.Length; index++)
                if (ImGui.Selectable(L.T(DataKinds[index]), dataKind == index)) dataKind = index;
            ImGui.EndCombo();
        }
        if (loadedDataKind != dataKind)
        {
            dataTable = null;
            filteredData = null;
            dataError = string.Empty;
            if (dataTask is null)
            {
                dataTask = service.GetTravelDataFromUiAsync(dataKind, databaseLifetime.Token);
                loadedDataKind = dataKind;
            }
        }
        if (dataTask is { IsCompleted: true } loaded)
        {
            dataTask = null;
            try
            {
                var (table, nodes, edges) = loaded.GetAwaiter().GetResult();
                if (loadedDataKind == dataKind)
                {
                    dataTable = table;
                    dataColumnFilters = new string[table.Columns.Length];
                    Array.Fill(dataColumnFilters, string.Empty);
                    dataSortColumn = 0;
                    dataSortDescending = false;
                    dataNodes = nodes;
                    dataEdges = edges;
                }
            }
            catch (Exception exception) { dataError = exception.Message; }
        }
        if (dataTable is null)
        {
            ImGui.TextWrapped(dataError.Length > 0 ? dataError : L.T("Loading travel data..."));
            if (dataError.Length > 0 && Button(L.T("Retry"))) loadedDataKind = -1;
            return;
        }
        ImGui.TextWrapped(L.F($"{dataNodes} nodes, {dataEdges} connections"));
        ImGui.SetNextItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X, ImGuiHelpers.GlobalScale * 420));
        if (ImGui.InputTextWithHint("##travelDataSearch", L.T("Search all columns"), ref dataSearch, 128))
            filteredData = null;
        var rows = filteredData ??= dataTable.SelectRows(dataSearch, dataColumnFilters, dataSortColumn, dataSortDescending);
        ImGui.SameLine();
        ImGui.TextDisabled(L.F($"{rows.Length:N0} of {dataTable.Rows.Length:N0} entries"));

        var columns = dataTable.Columns;
        var em = ImGui.GetFontSize();
        float Width(string label) => MathF.Max(ImGui.CalcTextSize(L.T(label)).X + em * 2, em * (label switch
        {
            "Name" or "NPC name" or "Internal name" => 16,
            "NPC type" or "Owner type" or "Type" => 10,
            _ => 6
        }));
        var inner = MathF.Max(ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ScrollbarSize,
            columns.Sum(Width) + columns.Length * ImGui.GetStyle().CellPadding.X * 2);
        using var tableView = ImRaii.Table($"##travelDataTable{dataKind}", columns.Length,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInner | ImGuiTableFlags.ScrollX |
            ImGuiTableFlags.ScrollY | ImGuiTableFlags.Resizable | ImGuiTableFlags.SizingStretchSame,
            new Vector2(0, -1), inner);
        if (!tableView) return;
        ImGui.TableSetupScrollFreeze(1, 2);
        foreach (var label in columns)
            ImGui.TableSetupColumn(L.T(label), ImGuiTableColumnFlags.WidthStretch, Width(label));
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        for (int i = 0; i < columns.Length; i++)
        {
            ImGui.TableNextColumn();
            var sort = i != dataSortColumn ? "" : dataSortDescending ? " ▼" : " ▲";
            if (ImGui.Selectable($"{L.T(columns[i])}{sort}##dataSort{i}", dataSortColumn == i))
            {
                dataSortDescending = dataSortColumn == i && !dataSortDescending;
                dataSortColumn = i;
                filteredData = null;
            }
        }
        ImGui.TableNextRow();
        for (int i = 0; i < columns.Length; i++)
        {
            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1);
            if (ImGui.InputTextWithHint($"##dataFilter{i}", L.T("Filter..."), ref dataColumnFilters[i], 80))
                filteredData = null;
        }

        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(rows.Length);
            while (clipper.Step())
                for (int r = clipper.DisplayStart; r < clipper.DisplayEnd; ++r)
                {
                    ImGui.TableNextRow();
                    for (int c = 0; c < columns.Length; ++c)
                    {
                        if (!ImGui.TableNextColumn()) continue;
                        if (rows[r][c] is bool flag)
                        {
                            DestinationTable.StatusIcon(flag);
                            continue;
                        }
                        var text = dataTable.Text(c, rows[r][c]).ReplaceLineEndings(" ");
                        var width = ImGui.GetContentRegionAvail().X;
                        ImGui.TextUnformatted(text);
                        if (ImGui.IsItemHovered() && ImGui.CalcTextSize(text).X > width)
                            ImGui.SetTooltip(text);
                    }
                }
        }
        finally { clipper.Destroy(); }
    }

    private void DrawPlaces(bool busy)
    {
        if (placesTask is { IsCompleted: true } loaded)
        {
            placesTask = null;
            try
            {
                (places, databaseWard) = loaded.GetAwaiter().GetResult();
                databaseWard = Math.Clamp(databaseWard, 1, 30);
                placeError = string.Empty;
            }
            catch (Exception exception)
            {
                placeError = exception.Message;
                Svc.Log.Error(exception, "MappingTheRealm place database failed to load.");
            }
        }
        if (places is null)
        {
            if (placesTask is null && placeError.Length == 0)
                placesTask = service.GetTravelPlacesFromUiAsync(databaseLifetime.Token);
            ImGui.TextWrapped(placesTask is null ? L.T("Preparing places.") : L.T("Loading places..."));
            if (placeError.Length > 0) ImGui.TextWrapped(placeError);
            if (placeError.Length > 0 && Button(L.T("Retry loading places"))) placeError = string.Empty;
            return;
        }

        ImGui.TextUnformatted(L.T("Category"));
        ComboSize(PlaceCategories.Select(L.T));
        if (ImGui.BeginCombo("##placeCategory", L.T(PlaceCategories[placeCategory]), ImGuiComboFlags.HeightRegular))
        {
            for (var index = 0; index < PlaceCategories.Length; index++)
                if (ImGui.Selectable(L.T(PlaceCategories[index]), index == placeCategory))
                {
                    placeCategory = index;
                    placeArea = 0;
                    placePage = 0;
                }
            ImGui.EndCombo();
        }
        if (placeCategory == 1)
        {
            ImGui.TextUnformatted(L.T("Shop type"));
            ComboSize(ShopCategories.Select(L.T));
            if (ImGui.BeginCombo("##shopCategory", L.T(ShopCategories[shopCategory]), ImGuiComboFlags.HeightRegular))
            {
                for (var index = 0; index < ShopCategories.Length; index++)
                    if (ImGui.Selectable(L.T(ShopCategories[index]), index == shopCategory))
                    {
                        shopCategory = index;
                        placeArea = 0;
                        placePage = 0;
                    }
                ImGui.EndCombo();
            }
        }
        var categoryPlaces = places.Where(place => place.Category == placeCategory &&
            (placeCategory != 1 || (shopCategory == 0
                ? place.ShopMask != 0 : (place.ShopMask & (1 << shopCategory)) != 0)));
        var areaIds = categoryPlaces.Select(place => place.TerritoryId)
            .Distinct().OrderBy(TravelTerritories.TerritoryName).ToArray();
        ImGui.TextUnformatted(L.T("Area"));
        ComboSize(areaIds.Select(TravelTerritories.TerritoryName).Prepend(L.T("All areas")));
        if (ImGui.BeginCombo("##placeArea", placeArea == 0 ? L.T("All areas") : TravelTerritories.TerritoryName(placeArea),
                ImGuiComboFlags.HeightRegular))
        {
            if (ImGui.Selectable(L.T("All areas"), placeArea == 0)) { placeArea = 0; placePage = 0; }
            foreach (var id in areaIds)
                if (ImGui.Selectable($"{TravelTerritories.TerritoryName(id)}##placeArea{id}", placeArea == id))
                {
                    placeArea = id;
                    placePage = 0;
                }
            ImGui.EndCombo();
        }
        ImGui.TextUnformatted(L.T("Search name or area"));
        ImGui.SetNextItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X, ImGuiHelpers.GlobalScale * 420));
        if (ImGui.InputText("##placeSearch", ref placeSearch, 128)) placePage = 0;
        ImGui.TextUnformatted(L.T("Housing ward (for residential locations)"));
        ImGui.SetNextItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X, ImGuiHelpers.GlobalScale * 110));
        ImGui.InputInt("##placeWard", ref databaseWard);

        var player = Svc.Objects.LocalPlayer;
        var currentTerritory = Svc.ClientState.TerritoryType;
        var filtered = categoryPlaces.Where(place =>
                (placeArea == 0 || place.TerritoryId == placeArea) &&
                (placeSearch.Length == 0 || place.Name.Contains(placeSearch, StringComparison.OrdinalIgnoreCase) ||
                 TravelTerritories.TerritoryName(place.TerritoryId).Contains(placeSearch, StringComparison.OrdinalIgnoreCase)) &&
                place.Name.Contains(placeColumnFilters[0], StringComparison.OrdinalIgnoreCase) &&
                TravelTerritories.TerritoryName(place.TerritoryId).Contains(placeColumnFilters[1], StringComparison.OrdinalIgnoreCase) &&
                (placeColumnFilters[2].Length == 0 ||
                    (place.TerritoryId == currentTerritory && player is not null
                        ? Vector3.Distance(player.Position, place.Position).ToString("F0", CultureInfo.CurrentCulture) : "-")
                    .Contains(placeColumnFilters[2], StringComparison.OrdinalIgnoreCase)) &&
                place.Id.ToString(CultureInfo.InvariantCulture).Contains(placeColumnFilters[3], StringComparison.OrdinalIgnoreCase));
        var ordered = placeSortColumn switch
        {
            0 => placeSortDescending
                ? filtered.OrderByDescending(place => place.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(place => place.Name, StringComparer.OrdinalIgnoreCase),
            1 => placeSortDescending
                ? filtered.OrderByDescending(place => TravelTerritories.TerritoryName(place.TerritoryId), StringComparer.OrdinalIgnoreCase)
                : filtered.OrderBy(place => TravelTerritories.TerritoryName(place.TerritoryId), StringComparer.OrdinalIgnoreCase),
            3 => placeSortDescending
                ? filtered.OrderByDescending(place => place.Id)
                : filtered.OrderBy(place => place.Id),
            _ => filtered.OrderBy(place => place.TerritoryId == currentTerritory ? 0 : 1)
                .ThenBy(place => place.TerritoryId == currentTerritory && player is not null
                    ? (placeSortDescending ? -1 : 1) * Vector3.DistanceSquared(player.Position, place.Position) : 0)
        };
        var rows = ordered.ThenBy(place => place.Id).ToArray();
        var pageCount = Math.Max(1, (rows.Length + 199) / 200);
        placePage = Math.Clamp(placePage, 0, pageCount - 1);
        ImGui.TextWrapped(L.F($"{rows.Length} locations · page {placePage + 1} of {pageCount}"));
        if (Button(L.T("Previous"), enabled: placePage > 0)) placePage--;
        ImGui.SameLine();
        if (Button(L.T("Next"), enabled: placePage + 1 < pageCount)) placePage++;
        ImGui.BeginChild("##places-scroll", new Vector2(0, -1), true, ImGuiWindowFlags.AlwaysVerticalScrollbar);
        if (!ImGui.BeginTable("##places", 5,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
        {
            ImGui.EndChild();
            return;
        }
        ImGui.TableSetupColumn(L.T("Name"), ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn(placeCategory == 2 ? L.T("EOBJ ID") : L.T("ENPC ID"), ImGuiTableColumnFlags.WidthFixed, ImGuiHelpers.GlobalScale * 96);
        ImGui.TableSetupColumn(L.T("Area"), ImGuiTableColumnFlags.WidthStretch, 2);
        ImGui.TableSetupColumn(L.T("Distance"), ImGuiTableColumnFlags.WidthFixed, ImGuiHelpers.GlobalScale * 78);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, ImGuiHelpers.GlobalScale * 70);
        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        PlaceSortHeader(L.T("Name"), 0);
        PlaceSortHeader(placeCategory == 2 ? L.T("EOBJ ID") : L.T("ENPC ID"), 3);
        PlaceSortHeader(L.T("Area"), 1);
        PlaceSortHeader(L.T("Distance"), 2);
        ImGui.TableNextColumn();
        ImGui.TableNextRow();
        PlaceColumnFilter(L.T("Name"), 0);
        PlaceColumnFilter("ID", 3);
        PlaceColumnFilter(L.T("Area"), 1);
        PlaceColumnFilter(L.T("Yalms"), 2);
        ImGui.TableNextColumn();
        foreach (var place in rows.Skip(placePage * 200).Take(200))
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(place.Name);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip($"{place.Position}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(place.Id.ToString(CultureInfo.InvariantCulture));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(TravelTerritories.TerritoryName(place.TerritoryId));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(place.TerritoryId == currentTerritory && player is not null
                ? Vector3.Distance(player.Position, place.Position).ToString("F0", CultureInfo.CurrentCulture) : "-");
            ImGui.TableNextColumn();
            var selected = place;
            var selectedWard = TravelTerritories.IsHousing(selected.TerritoryId) ? databaseWard : (int?)null;
            if (Button(L.T("Travel") + $"##{place.Category}:{place.Id}:{place.TerritoryId}:{place.Position}",
                    enabled: !busy && (!TravelTerritories.IsHousing(place.TerritoryId) || databaseWard is >= 1 and <= 30)))
            {
                startedTravel = true;
                _ = RunAsync(() => service.TravelToPlaceFromUiAsync(selected, selectedWard),
                    selected.TerritoryId, selected.Position, selectedWard);
            }
        }
        ImGui.EndTable();
        ImGui.EndChild();
    }

    private void PlaceSortHeader(string label, int column)
    {
        ImGui.TableNextColumn();
        var direction = placeSortColumn == column ? placeSortDescending ? " ▼" : " ▲" : string.Empty;
        if (!ImGui.Selectable($"{label}{direction}##placeSort{column}")) return;
        placeSortDescending = placeSortColumn == column && !placeSortDescending;
        placeSortColumn = column;
        placePage = 0;
    }

    private void PlaceColumnFilter(string label, int column)
    {
        ImGui.TableNextColumn();
        ImGui.SetNextItemWidth(-1);
        if (ImGui.InputTextWithHint($"##placeFilter{column}", label, ref placeColumnFilters[column], 80))
            placePage = 0;
    }

    private static void ComboSize(IEnumerable<string> entries)
    {
        var longest = entries.Max(entry => ImGui.CalcTextSize(entry).X);
        UiWidgets.FitComboWidth(longest);
        var width = MathF.Max(1, MathF.Min(ImGui.GetContentRegionAvail().X,
            longest + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFrameHeight()));
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0),
            new Vector2(width, ImGui.GetFrameHeight() * 9));
    }
}
