using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using static MappingTheRealm.Navigation.TravelUI.UiWidgets;
using static MappingTheRealm.Navigation.TravelUI.WorldTravelTheme;

namespace MappingTheRealm.Navigation;

internal sealed partial class ZonePage
{
    private static readonly string[] Scopes = ["Current", "Overview"];
    private static readonly string[] Headers = ["Zone", "Ground", "Jumps", "Flight", "Cache"];
    private const int OverviewRows = 8;
    private readonly List<Area> overviewRows = [];
    private Dictionary<string, ZoneFiles>? overviewSource;
    private uint overviewTerritory;
    private int overviewScope = 1, cachedZones;

    internal static float ScopeWidth => SegmentedWidth(Array.ConvertAll(Scopes, L.T));

    internal void DrawScope() => Segmented("##zoneScope", Array.ConvertAll(Scopes, L.T), ref overviewScope);

    internal string OverviewMeta => overviewSource == null ? string.Empty : L.F($"{cachedZones} of {catalog!.Result.Count}");

    internal void DrawOverview(Action manage)
    {
        EnsureInventory();
        if (catalog is not { IsCompletedSuccessfully: true } || inventory is not { IsCompletedSuccessfully: true })
        {
            ImGui.TextColored(Text4, catalog?.Exception != null || inventory?.Exception != null ? L.T("Zone data could not be read.") : L.T("Reading zone data..."));
            if (Button(L.T("Zone management"), ButtonKind.Normal, 0, ImGui.GetFrameHeight())) manage();
            return;
        }
        var counts = inventory.Result.Files;
        var current = Svc.ClientState.TerritoryType;
        if (!ReferenceEquals(overviewSource, counts) || overviewTerritory != current)
        {
            overviewSource = counts;
            overviewTerritory = current;
            overviewRows.Clear();
            cachedZones = 0;
            Area? here = null;
            foreach (var area in catalog.Result)
            {
                if (area.Id == current) here = area;
                else if (counts.ContainsKey(area.Key)) overviewRows.Add(area);
                if (counts.ContainsKey(area.Key)) cachedZones++;
            }
            overviewRows.Sort(static (a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCulture));
            if (here != null) overviewRows.Insert(0, here);
        }

        var shown = overviewScope == 0 ? Math.Min(1, overviewRows.Count) : Math.Min(OverviewRows, overviewRows.Count);
        using (ImRaii.PushStyle(ImGuiStyleVar.CellPadding, new Vector2(Px(7), Px(3))))
        using (var table = ImRaii.Table("##zoneSummary", 5, ImGuiTableFlags.BordersOuter | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
            if (table)
            {
                ImGui.TableSetupColumn("Zone", ImGuiTableColumnFlags.WidthStretch, 2.4f);
                ImGui.TableSetupColumn("Ground", ImGuiTableColumnFlags.WidthStretch, 1);
                ImGui.TableSetupColumn("Jumps", ImGuiTableColumnFlags.WidthStretch, 1);
                ImGui.TableSetupColumn("Flight", ImGuiTableColumnFlags.WidthStretch, 1);
                ImGui.TableSetupColumn("Cache", ImGuiTableColumnFlags.WidthStretch, 0.9f);
                ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
                for (var column = 0; column < 5; column++)
                {
                    ImGui.TableNextColumn();
                    ImGui.TableSetBgColor(ImGuiTableBgTarget.CellBg, U32(Bar));
                    var name = L.T(Headers[column]).ToUpper(System.Globalization.CultureInfo.CurrentCulture);
                    if (column == 4) RightAlign(ImGui.CalcTextSize(name).X);
                    ImGui.TextColored(Text4, name);
                }
                for (var i = 0; i < shown; i++)
                {
                    var area = overviewRows[i];
                    var files = counts.GetValueOrDefault(area.Key);
                    ImGui.TableNextRow();
                    var here = area.Id == current;
                    if (here) ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg0, U32(AccentSoft));
                    ImGui.TableNextColumn();
                    if (here) BoldText(area.Name);
                    else ImGui.TextUnformatted(area.Name);
                    ImGui.SameLine(0, Px(5));
                    ImGui.TextColored(Text4, area.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    CurrentStatus? live = here ? ReadCurrentZone(current) : null;
                    StateCell(files.Ground, live?.Ground);
                    StateCell(files.Jumps, live?.Jumps);
                    if (files.FlightBytes(area.SupportsFlight) is { } flight)
                        StateCell(flight, live?.Flight, session.Territory.LoadTaskProgress);
                    else NoFlightCell();
                    ImGui.TableNextColumn();
                    var size = files.Bytes > 0 ? Size(files.Bytes) : "-";
                    RightAlign(ImGui.CalcTextSize(size).X);
                    ImGui.TextColored(files.Bytes > 0 ? Text3 : Text4, size);
                }
            }

        var ground = session.Ground;
        using (ImRaii.Disabled(ground.BackgroundTerritory == null && ground.QueuedZones == 0))
            if (Button(L.T("Stop and clear queue"), ButtonKind.Normal, 0, ImGui.GetFrameHeight())) ground.StopPrebuild();
        NextButton(L.T("Rescan cache files"));
        using (ImRaii.Disabled(inventory is { IsCompleted: false }))
            if (Button(L.T("Rescan cache files"), ButtonKind.Normal, 0, ImGui.GetFrameHeight())) ScanFiles();
        NextButton(L.T("Open cache folder"));
        if (Button(L.T("Open cache folder"), ButtonKind.Quiet, 0, ImGui.GetFrameHeight()))
            try { Process.Start(new ProcessStartInfo(session.Territory.CacheDirectory) { UseShellExecute = true }); }
            catch (Exception error) { Svc.Log.Warning(error, "Opening the cache folder failed"); }
        var label = L.T("Zone management");
        var width = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2;
        NextButton(label, true);
        if (Button(label, ButtonKind.Normal, width, ImGui.GetFrameHeight())) manage();
    }

    private static void NextButton(string label, bool right = false)
    {
        var width = ImGui.CalcTextSize(label).X + ImGui.GetStyle().FramePadding.X * 2;
        var end = ImGui.GetCursorScreenPos().X + ImGui.GetContentRegionAvail().X;
        if (ImGui.GetItemRectMax().X + Px(4) + width <= end)
            ImGui.SameLine(0, Px(4));
        if (right) RightAlign(width);
    }

    private static void StateCell(long bytes, ComponentStatus? live, float progress = -1)
    {
        ImGui.TableNextColumn();
        if (live?.State == BuildState.Busy && progress >= 0) Chip($"{progress * 100:F0}%", Tint(1));
        else if (live == null && bytes > 0) Chip(L.T("Cached"), Text3);
        else if (live?.State == BuildState.Ready) Chip(L.T("Ready"), Success);
        else Chip(live?.Text ?? L.T("Missing"), Text3);
    }

    private static string Size(long bytes) => bytes < 1048576 ? $"{bytes / 1024d:N0} KB" : $"{bytes / 1048576d:N0} MB";

    private static void RightAlign(float width) =>
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0, ImGui.GetContentRegionAvail().X - width));
}
