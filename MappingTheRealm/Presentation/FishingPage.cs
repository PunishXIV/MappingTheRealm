using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using MappingTheRealm.IO;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Navigation.TravelUI;

namespace MappingTheRealm.Navigation;

internal sealed class FishingPage(NavigationSession session)
{
    internal sealed record Area(uint Territory, uint ExpansionId, string Expansion, string Zone, string Name, uint MapId, FishingFile.Spot[] Spots);
    private readonly record struct FileStamp(long Bytes, long Modified);
    private sealed record CacheEntry(FileStamp Ground, FileStamp Areas, FileStamp Stands, uint Territory, uint[] WaterBodies);
    private sealed record Inventory(Dictionary<string, CacheEntry> Files, ILookup<uint, uint> WaterBodies);

    private Task<Area[]>? catalog;
    private Task<Inventory>? scan;
    private Inventory? inventory;
    private long checkedAt;
    private sealed record FishingRow(Area Area, FishingFile.Spot Spot, string Location, string Search);
    private FishingRow[]? rows;
    private readonly List<(FishingRow Row, bool Ready)> visible = [];
    private bool readyOnly, currentZoneOnly;
    private uint? expansionFilter;
    private string search = "";
    private Task? travel;

    internal void Draw()
    {
        var index = catalog ??= Task.Run(ReadCatalog);
        if (scan is { IsCompletedSuccessfully: true }) inventory = scan.Result;
        if ((scan == null || scan.IsCompleted) && (checkedAt == 0 || Stopwatch.GetElapsedTime(checkedAt).TotalSeconds >= 2))
        {
            checkedAt = Stopwatch.GetTimestamp();
            var previous = inventory;
            var directory = session.Territory.CacheDirectory;
            scan = Task.Run(() => ReadInventory(directory, previous));
        }
        if (!index.IsCompletedSuccessfully)
        {
            ImGui.TextWrapped(L.Message(index.Exception?.GetBaseException().Message) ?? L.T("Loading fishing locations…"));
            return;
        }

        rows ??= index.Result.SelectMany(area => area.Spots.Select(spot =>
        {
            var location = spot.Circle is { } circle ? DestinationTable.Location(area.MapId, new(circle.X, circle.Z)) : "—";
            return new FishingRow(area, spot, location, $"{spot.Name} {area.Zone} {area.Name} T{area.Territory} {area.Expansion} {location}");
        })).ToArray();

        UiWidgets.SwitchLabel(L.T("Ready only"), ref readyOnly);
        ImGui.SameLine();
        UiWidgets.SwitchLabel(L.T("Current zone"), ref currentZoneOnly);
        DestinationTable.ExpansionFilter(index.Result.Select(a => (a.ExpansionId, a.Expansion)), ref expansionFilter);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##fishingSearch", L.T("Water body, zone, territory or coordinates"), ref search, 128);

        if (travel is { IsCompletedSuccessfully: true }) ImGui.TextUnformatted(L.T("Arrived at fishing stand."));
        else if (travel?.Exception is { } error) ImGui.TextWrapped(L.Message(error.GetBaseException().Message));
        else if (travel is { IsCompleted: false }) ImGui.TextDisabled(L.T("Preparing or traveling to a fishing stand…"));
        else if (travel is { IsCanceled: true }) ImGui.TextDisabled(L.T("Travel cancelled."));
        if (scan?.Exception is { } scanError) ImGui.TextWrapped(L.Message(scanError.GetBaseException().Message));

        var territory = Svc.ClientState.TerritoryType;
        var loggedIn = Svc.Objects.LocalPlayer != null;
        var busy = !loggedIn || travel is { IsCompleted: false } || session.Travel.IsPathing;
        visible.Clear();
        int readyCount = 0;
        foreach (var row in rows)
        {
            if (currentZoneOnly && row.Area.Territory != territory ||
                expansionFilter != null && row.Area.ExpansionId != expansionFilter ||
                !row.Search.Contains(search, StringComparison.CurrentCultureIgnoreCase)) continue;
            bool ready = inventory?.WaterBodies[row.Area.Territory].Contains(row.Spot.Id) == true;
            if (readyOnly && !ready) continue;
            if (ready) readyCount++;
            visible.Add((row, ready));
        }
        ImGui.TextUnformatted(inventory == null ? L.T("Checking fishing stands…") :
            L.F($"{visible.Count} water bodies shown     {readyCount} ready for travel"));
        if (visible.Count == 0)
        {
            if (inventory != null) ImGui.TextDisabled(L.T("No water bodies match these filters."));
            return;
        }
        var unit = ImGui.GetFontSize();
        using var table = ImRaii.Table("##fishing", 6, DestinationTable.Flags, new Vector2(0, -1));
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn(L.T("Water body"), ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn(L.T("Territory / Zone"), ImGuiTableColumnFlags.WidthStretch, 1.3f);
        ImGui.TableSetupColumn(L.T("Expansion"), ImGuiTableColumnFlags.WidthStretch, 1);
        ImGui.TableSetupColumn(L.T("Log location"), ImGuiTableColumnFlags.WidthFixed, unit * 8);
        ImGui.TableSetupColumn(L.T("Status"), ImGuiTableColumnFlags.WidthFixed, unit * 3.6f);
        ImGui.TableSetupColumn(L.T("Actions"), ImGuiTableColumnFlags.WidthFixed, unit * 7);
        ImGui.TableHeadersRow();
        foreach (var (row, ready) in visible)
        {
            var area = row.Area;
            var spot = row.Spot;
            using var territoryId = ImRaii.PushId((int)area.Territory);
            using var spotId = ImRaii.PushId((int)spot.Id);
            using var tint = ImRaii.PushColor(ImGuiCol.Text, ready ? Vector4.One : WorldTravelTheme.TextSecondary);
            ImGui.TableNextRow();
            if (ImGui.TableNextColumn()) ImGui.TextWrapped(spot.Name);
            if (ImGui.TableNextColumn())
            {
                ImGui.TextWrapped(area.Name);
                ImGui.TextDisabled(area.Name == area.Zone ? $"T{area.Territory}" : $"T{area.Territory}   {area.Zone}");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(area.Zone);
            }
            if (ImGui.TableNextColumn()) ImGui.TextWrapped(area.Expansion);
            if (ImGui.TableNextColumn())
            {
                ImGui.TextUnformatted(row.Location);
                if (spot.Circle != null && ImGui.IsItemHovered())
                    ImGui.SetTooltip(L.T("Map marker for the water body. Travel picks a fishing stand nearby."));
            }
            if (ImGui.TableNextColumn())
            {
                DestinationTable.StatusIcon(inventory == null ? null : ready, L.T("Ready for travel"),
                    L.T("No cached fishing stands for this water body. Check the mesh and fishing files in Zone management."),
                    L.T("Checking fishing stands"));
            }
            if (ImGui.TableNextColumn())
            {
                using var disabled = ImRaii.Disabled(!ready || !loggedIn);
                using (ImRaii.Disabled(busy))
                    if (ImGui.SmallButton(L.T("Travel"))) travel = session.TravelToFishingAsync(area.Territory, spot.Id);
                ImGui.SameLine();
                using (ImRaii.Disabled(area.MapId == 0 || spot.Circle == null))
                    if (ImGui.SmallButton(L.T("Map")) && spot.Circle is { } circle)
                        DestinationTable.ShowOnMap(area.Territory, area.MapId, new(circle.X, circle.Z));
            }
        }
    }
    internal static Area[] ReadCatalog()
    {
        var territories = EnglishData.Sheet<TerritoryType>() ?? throw new InvalidOperationException("Territory data is unavailable.");
        var rows = EnglishData.Sheet<FishingSpot>() ?? throw new InvalidOperationException("Fishing Log data is unavailable.");
        var byTerritory = rows.ToLookup(row => row.TerritoryType.RowId);
        var areas = new List<Area>();
        foreach (var row in territories)
        {
            if (!row.IsInUse) continue;
            var spots = row.TerritoryIntendedUse.RowId == 60 ? FishingAreas.ReadTerritorySpots(row) : FishingAreas.ReadSpots(row, byTerritory[row.RowId]);
            if (spots.Length == 0) continue;
            var name = row.PlaceName.ValueNullable?.Name.ExtractText() ?? L.F($"Territory {row.RowId}");
            var zone = row.PlaceNameZone.ValueNullable?.Name.ExtractText();
            if (string.IsNullOrWhiteSpace(zone)) zone = row.PlaceNameRegion.ValueNullable?.Name.ExtractText();
            var expansion = TravelTerritories.CatalogExpansion(row, territories);
            areas.Add(new(row.RowId, expansion.RowId, expansion.ValueNullable?.Name.ExtractText() ?? L.T("Other"),
                string.IsNullOrWhiteSpace(zone) ? name : zone, name, row.Map.RowId,
                spots.OrderBy(spot => spot.Name, StringComparer.OrdinalIgnoreCase).ToArray()));
        }
        return areas.OrderBy(area => area.ExpansionId)
            .ThenBy(area => area.Zone, StringComparer.OrdinalIgnoreCase).ThenBy(area => area.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static Inventory ReadInventory(string directory, Inventory? previous)
    {
        var files = new Dictionary<string, CacheEntry>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(directory))
            foreach (var path in Directory.EnumerateFiles(directory, "*.groundfishingstands"))
            {
                try
                {
                    var groundPath = path[..^"fishingstands".Length];
                    var ground = Stamp(groundPath);
                    var areas = Stamp(groundPath + "fishing");
                    var stands = Stamp(path);
                    if (ground.Bytes == 0 || areas.Bytes == 0 || stands.Bytes == 0) continue;
                    if (previous != null && previous.Files.TryGetValue(path, out var cached) &&
                        cached.Ground == ground && cached.Areas == areas && cached.Stands == stands)
                    {
                        files.Add(path, cached);
                        continue;
                    }

                    using var stream = File.Open(groundPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                    using var archive = ZoneFile.Open(stream);
                    var territory = archive.Header.Territory;
                    if (archive.Tiles.Count == 0) continue;
                    var mission = EnglishData.Row<TerritoryType>(territory)?.TerritoryIntendedUse.RowId == 60;
                    var ids = FishingPreview.LoadOrBuild(groundPath, territory, [], null, CancellationToken.None,
                        out _, missionFishing: mission, allowBuild: false).Select(stand => stand.SpotId).Where(id => id != 0).Distinct().ToArray();
                    files.Add(path, new(ground, areas, stands, territory, ids));
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                }
            }
        return new(files, files.Values.SelectMany(file => file.WaterBodies.Select(id => (file.Territory, Id: id)))
            .ToLookup(item => item.Territory, item => item.Id));
    }

    private static FileStamp Stamp(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new(info.Length, info.LastWriteTimeUtc.Ticks) : default;
    }
}
