using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal sealed partial class ZonePage
{
    private sealed record Area(uint Id, string Name, string Key, string BuildKey, bool Eligible, string Search,
        uint ExpansionId, string Expansion, string Zone, ZoneCategory Category, string Kind, bool LiveOnly, ZoneBuildEstimate Build)
    {
        internal bool SupportsFlight => Build.Flight;
    }
    private uint? expansionId, areaId;
    private string? zoneName, zoneKind;
    private ZoneCategory? category = ZoneCategory.Overworld;
    private static readonly ZoneCategory[] Categories = Enum.GetValues<ZoneCategory>();
    private readonly CancellationTokenSource catalogLifetime = new();
    private Task<List<Area>>? catalog;
    private Task<(Dictionary<string, ZoneFiles> Files, Dictionary<string, ZoneBuildCache> BuildCache)>? inventory;
    private readonly List<Area> matches = [];
    private bool eligibleOnly, cachedOnly, dirty = true;
    private int page, revision = -1;
    private const int PageSize = 25;
    private string search = "", queueMessage = "";
    private long checkedAt;
    private string summary = "";
    private object? lastGeneration, lastFlightOwner;
    private BuildState lastState, lastFlightState;
    private bool lastWalkingSaved;

    private static List<Area> ReadAreas(CancellationToken token)
    {
        var areas = new List<Area>();
        var seeded = new HashSet<uint>();
        GroundMeshManager.ReadSeeds(GroundMeshManager.EmbeddedSeeds, 0, seeded);
        var sheet = EnglishData.Sheet<TerritoryType>() ?? throw new InvalidOperationException("Territory data unavailable.");
        var fishing = EnglishData.Sheet<FishingSpot>()?.Select(row => row.TerritoryType.RowId).ToHashSet();
        var fieldLayouts = sheet.Where(row => row.IsInUse && row.TerritoryIntendedUse.RowId == 1)
            .GroupBy(row => row.Bg.ToString(), StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.First().RowId, StringComparer.Ordinal);
        foreach (var row in sheet)
        {
            token.ThrowIfCancellationRequested();
            string bg = row.Bg.ToString();
            uint id = row.RowId;
            if (id == 0 || bg.Length == 0) continue;
            try
            {
                if (Svc.Data.GetFile($"bg/{bg}.lvb")?.Data is not { } layout) continue;
                string buildKey = SceneInputs.PrebuildLayout(row, bg, layout).Key;
                string key = SceneInputs.BaseKey(buildKey);
                var duty = row.ContentFinderCondition.ValueNullable;
                var dutyName = duty?.Name.ExtractText();
                var place = row.PlaceName.ValueNullable?.Name.ExtractText();
                var label = !string.IsNullOrWhiteSpace(dutyName) && dutyName != "???" ? dutyName
                    : !string.IsNullOrWhiteSpace(place) && place != "???" ? place : bg;
                uint use = row.TerritoryIntendedUse.RowId;
                bool eligible = seeded.Contains(id) && use is 0 or 1 or 3 or 41 or 48 or 61;
                var expansion = TravelTerritories.CatalogExpansion(row, sheet);
                var expansionName = expansion.ValueNullable?.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(expansionName))
                    expansionName = expansion.RowId == 0 ? "A Realm Reborn" : $"Expansion {expansion.RowId}";
                var zone = row.PlaceNameZone.ValueNullable?.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(zone)) zone = row.PlaceNameRegion.ValueNullable?.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(zone)) zone = label;
                var zoneCategory = ZoneCategories.Classify(row.IsInUse, use, row.ContentFinderCondition.RowId != 0,
                    row.QuestBattle.RowId != 0, row.ExclusiveType != 0);
                var kind = ZoneCategories.Kind(use, duty?.ContentType.ValueNullable?.Name.ExtractText(), row.QuestBattle.RowId != 0);
                var flight = TerritoryRules.SupportsFlight(row);
                var buildKind = ZoneBuildEstimate.Classify(use, duty?.ContentType.RowId ?? 0, fieldLayouts.TryGetValue(bg, out var baseField));
                var build = new ZoneBuildEstimate(id, buildKind, row.Map.ValueNullable?.SizeFactor ?? 0, flight,
                    use == 60 || fishing?.Contains(id) == true) { BaseField = buildKind == ZoneBuildKind.FieldVariant ? baseField : 0 };
                areas.Add(new(id, label, key, buildKey, eligible, $"{id} {label} {place} {zone} {expansionName} {key} {ZoneCategories.Name(zoneCategory)} {kind}",
                    expansion.RowId, expansionName, zone, zoneCategory, kind, ZoneCategories.RequiresLiveLayout(use), build));
            }
            catch (Exception error) when (error is IOException or InvalidDataException or OverflowException)
            {
                Svc.Log.Debug(error, "Unable to inspect layout for T{Territory}", id);
            }
        }
        areas.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        return areas;
    }

    private void ScanFiles()
    {
        string directory = session.Territory.CacheDirectory;
        var token = catalogLifetime.Token;
        revision = session.Ground.PrebuildRevision;
        lastGeneration = session.Ground.GenerationId;
        lastState = session.Ground.GenerationState;
        lastWalkingSaved = session.Ground.WalkingSaved;
        lastFlightOwner = session.Territory.LoadOwner;
        lastFlightState = session.Territory.LoadState;
        inventory = Task.Run(() =>
        {
            var buildCache = new Dictionary<string, ZoneBuildCache>(StringComparer.OrdinalIgnoreCase);
            return (ZoneFiles.Scan(directory, token, buildCache), buildCache);
        }, token);
        dirty = true;
    }

    private void EnsureInventory()
    {
        var ground = session.Ground;
        EnsureCatalog();
        if (inventory == null || inventory.IsCompleted && (revision != ground.PrebuildRevision ||
            lastGeneration != ground.GenerationId || lastState != ground.GenerationState ||
            lastWalkingSaved != ground.WalkingSaved || lastFlightOwner != session.Territory.LoadOwner ||
            lastFlightState != session.Territory.LoadState)) ScanFiles();
    }

    private void EnsureCatalog()
    {
        var token = catalogLifetime.Token;
        catalog ??= Task.Run(() => ReadAreas(token), token);
    }

    private bool InScope(Area area) =>
        (category == null || area.Category == category) &&
        (!eligibleOnly || area.Eligible && NavigationPreferences.Current.GroundMeshWanted(area.Id)) &&
        (!cachedOnly || inventory!.Result.Files.ContainsKey(area.Key));

    private bool PickAreas(List<Area> areas, bool scopeChanged)
    {
        if (scopeChanged)
        {
            expansionId = areaId = null;
            zoneName = zoneKind = null;
        }
        var width = (ImGui.GetContentRegionAvail().X - 3 * ImGui.GetStyle().ItemSpacing.X) / 4;
        var changed = false;
        var all = L.T("All");
        ImGui.SetNextItemWidth(width);
        var expansion = expansionId == null ? all : areas.Find(a => a.ExpansionId == expansionId)?.Expansion;
        using (var combo = ImRaii.Combo("##expansion", $"{L.T("Expansion")}  {expansion}"))
            if (combo)
            {
                if (ImGui.Selectable(all, expansionId == null)) { expansionId = null; changed = true; }
                foreach (var a in areas.Where(InScope).DistinctBy(a => a.ExpansionId).OrderBy(a => a.ExpansionId))
                    if (ImGui.Selectable($"{a.Expansion}##{a.ExpansionId}", a.ExpansionId == expansionId))
                    { expansionId = a.ExpansionId; changed = true; }
            }
        if (changed) zoneName = zoneKind = null;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##kind", $"{L.T("Type")}  {(zoneKind == null ? all : L.T(zoneKind))}"))
            if (combo)
            {
                if (ImGui.Selectable(all, zoneKind == null)) { zoneKind = null; changed = true; }
                foreach (var kind in areas.Where(a => InScope(a) && InExpansion(a)).Select(a => a.Kind).Distinct().Order())
                    if (ImGui.Selectable(L.T(kind), kind == zoneKind)) { zoneKind = kind; changed = true; }
            }
        if (changed) zoneName = null;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##zone", $"{L.T("Zone")}  {zoneName ?? all}"))
            if (combo)
            {
                if (ImGui.Selectable(all, zoneName == null)) { zoneName = null; changed = true; }
                foreach (var zone in areas.Where(a => InScope(a) && InKind(a)).Select(a => a.Zone).Distinct().Order())
                    if (ImGui.Selectable(zone, zone == zoneName)) { zoneName = zone; changed = true; }
            }
        if (changed) areaId = null;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(width);
        var label = areaId == null ? all : $"{areas.Find(a => a.Id == areaId)?.Name} (T{areaId})";
        using (var combo = ImRaii.Combo("##area", $"{L.T("Area")}  {label}"))
            if (combo)
            {
                if (ImGui.Selectable(all, areaId == null)) { areaId = null; changed = true; }
                foreach (var a in areas.Where(a => InScope(a) && InZone(a)).OrderBy(a => a.Name))
                    if (ImGui.Selectable($"{a.Name} (T{a.Id})", a.Id == areaId)) { areaId = a.Id; changed = true; }
            }
        return changed;
    }

    private bool InExpansion(Area area) => expansionId == null || expansionId == area.ExpansionId;
    private bool InKind(Area area) => InExpansion(area) && (zoneKind == null || area.Kind == zoneKind);
    private bool InZone(Area area) => InKind(area) && (zoneName == null || area.Zone == zoneName);

    private void AllZones()
    {
        var ground = session.Ground;
        var token = catalogLifetime.Token;
        EnsureInventory();

        if (checkedAt == 0 || Stopwatch.GetElapsedTime(checkedAt).TotalSeconds > 1)
        {
            summary = ground.PrebuildStatus;
            checkedAt = Stopwatch.GetTimestamp();
        }
        ImGui.TextWrapped($"{L.T("Background generation")}    {summary}");
        DrawFishingProgress(ground.BackgroundFishingProgress, background: true);
        var deferred = session.Travel.Shared.SetupPrebuild is { Count: > 0 };
        if (deferred)
            ImGui.TextWrapped(L.T("Selected layouts will queue after reloading the plugin with the new mesh folder."));
        using (ImRaii.Disabled(!deferred && ground.BackgroundTerritory == null && ground.QueuedZones == 0))
            if (ImGui.Button(L.T("Stop and clear queue")))
            {
                ground.StopPrebuild();
                if (deferred)
                {
                    session.Travel.Shared.SetupPrebuild = null;
                    Svc.PluginInterface.SavePluginConfig(session.Travel.Shared);
                }
                checkedAt = 0;
                queueMessage = "";
            }
        ImGui.SameLine();
        using (ImRaii.Disabled(!catalog!.IsCompleted || inventory is { IsCompleted: false }))
            if (ImGui.Button(L.T("Rescan cache files")))
            {
                if (catalog.IsFaulted) catalog = Task.Run(() => ReadAreas(token), token);
                ScanFiles();
            }
        if (catalog.Exception != null || inventory?.Exception != null)
        {
            ImGui.TextWrapped(catalog.Exception?.GetBaseException().Message ?? inventory!.Exception!.GetBaseException().Message);
            return;
        }
        if (!catalog.IsCompletedSuccessfully || inventory is not { IsCompletedSuccessfully: true })
        {
            ImGui.TextDisabled(L.T("Reading local territory and cache data..."));
            return;
        }
        var counts = inventory.Result.Files;
        var current = Svc.ClientState.IsLoggedIn ? Svc.ClientState.TerritoryType : 0;
        var waiting = ground.WaitingTerritories.ToHashSet();
        if (waiting.Count > 0)
            DrawBuildEstimate("Waiting queue", catalog.Result.Where(a => waiting.Contains(a.Id)), inventory.Result.BuildCache);
        ImGui.SetNextItemWidth(220);
        bool filterChanged = ImGui.InputTextWithHint("##zonesearch", L.T("Name, ID or layout"), ref search, 100);
        ImGui.SameLine();
        bool scopeChanged = UiWidgets.SwitchLabel(L.T("Eligible"), ref eligibleOnly);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T("Includes zones with arrival seeds and ground mesh enabled."));
        ImGui.SameLine();
        scopeChanged |= UiWidgets.SwitchLabel(L.T("Cached"), ref cachedOnly);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        using (var combo = ImRaii.Combo("##category", L.T(category is { } selected ? ZoneCategories.Name(selected) : "All categories")))
            if (combo)
            {
                if (ImGui.Selectable(L.T("All categories"), category == null)) { category = null; scopeChanged = true; }
                foreach (var choice in Categories)
                    if (ImGui.Selectable(L.T(ZoneCategories.Name(choice)), category == choice))
                    {
                        category = choice;
                        eligibleOnly = false;
                        scopeChanged = true;
                    }
            }
        filterChanged |= PickAreas(catalog.Result, scopeChanged) || scopeChanged;
        if (filterChanged) page = 0;
        if (dirty || filterChanged)
        {
            matches.Clear();
            foreach (var area in catalog.Result)
                if (InScope(area) && InZone(area) && (areaId == null || areaId == area.Id) &&
                    area.Search.Contains(search, StringComparison.OrdinalIgnoreCase))
                    matches.Add(area);
            dirty = false;
        }
        var additions = QueueableAreas(matches.Where(a => a.Id != current && a.Id != ground.BackgroundTerritory && !waiting.Contains(a.Id))).ToArray();
        using (ImRaii.Disabled(additions.Length == 0))
        if (ImGui.Button(L.T("Queue filtered zones")))
        {
            queueMessage = string.Format(System.Globalization.CultureInfo.CurrentCulture, L.T("{0} new zones queued"), ground.QueuePrebuild(additions.Select(a => a.Id)));
            checkedAt = 0;
        }
        ImGui.SameLine();
        ImGui.TextDisabled(queueMessage);
        DrawBuildEstimate("Filtered selection", additions, inventory.Result.BuildCache);
        ImGui.TextWrapped(L.T("Builds flight, ground and enabled jumps or fishing. Housing wards require a live visit."));
        int pages = Math.Max(1, (matches.Count + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);
        using (ImRaii.Disabled(page == 0))
            if (ImGui.SmallButton(L.T("Previous"))) page--;
        ImGui.SameLine();
        ImGui.TextUnformatted($"{page + 1} / {pages}    " + string.Format(System.Globalization.CultureInfo.CurrentCulture, L.T("{0} zones"), matches.Count));
        ImGui.SameLine();
        using (ImRaii.Disabled(page + 1 == pages))
            if (ImGui.SmallButton(L.T("Next"))) page++;
        using var table = ImRaii.Table("##inventory", 6,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY, new Vector2(0, -1));
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn(L.T("Territory"));
        ImGui.TableSetupColumn(L.T("Ground"));
        ImGui.TableSetupColumn(L.T("Jumps"));
        ImGui.TableSetupColumn(L.T("Flight"));
        ImGui.TableSetupColumn(L.T("State"));
        ImGui.TableSetupColumn(L.T("Build"));
        ImGui.TableHeadersRow();
        for (int i = page * PageSize; i < Math.Min(matches.Count, (page + 1) * PageSize); ++i)
        {
            var area = matches[i];
            var cache = counts.GetValueOrDefault(area.Key);
            var id = area.Id;
            using var row = ImRaii.PushId((int)id);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{id}  {area.Name}");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip($"{area.Name}    T{id}\n{area.Key}\n{cache.Variants} territory files");
            Cell(cache.Ground);
            Cell(cache.Jumps);
            if (cache.FlightBytes(area.SupportsFlight) is { } flight) Cell(flight);
            else NoFlightCell();
            ImGui.TableNextColumn();
            bool queued = ground.Queued(id);
            bool building = ground.BackgroundTerritory == id;
            string state = id == current ? session.Territory.CacheMiss ? "Needs build" :
                session.Territory.LoadState == BuildState.Ready &&
                (!NavigationPreferences.Current.GroundMeshWanted(id) || ground.GenerationState == BuildState.Ready) ? "Loaded" : "Current" :
                building ? ground.BackgroundPhase ?? "Building" : queued ? "Queued" :
                ground.WalkingWindow == id ? "Walk window" : ground.BackgroundResult(id);
            ImGui.TextUnformatted(L.T(area.LiveOnly && id != current ? "Live visit required" : state));
            if (ImGui.IsItemHovered() && state.Length > 0) ImGui.SetTooltip(state);
            ImGui.TableNextColumn();
            if (queued)
            {
                if (ImGui.SmallButton(L.T("Remove"))) { ground.Unqueue(id); checkedAt = 0; }
            }
            else if (!building && id != current && !area.LiveOnly)
            {
                if (ImGui.SmallButton(L.T("Queue"))) { ground.QueuePrebuild([id]); checkedAt = 0; }
            }
            else ImGui.TextDisabled("-");
        }
    }

    private static void NoFlightCell()
    {
        ImGui.TableNextColumn();
        ImGui.TextDisabled("-");
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("No flight volume. Layout and collision files are still used on the ground."));
    }

    private static void Cell(long bytes)
    {
        ImGui.TableNextColumn();
        DestinationTable.StatusIcon(bytes > 0, "Cached", "No cached file", inline: true);
        if (bytes <= 0) return;
        ImGui.SameLine();
        ImGui.TextUnformatted(bytes < 1048576 ? $"{bytes / 1024d:N0} KB" : $"{bytes / 1048576d:N1} MB");
    }
}
