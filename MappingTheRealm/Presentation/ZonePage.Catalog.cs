using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Collections.Generic;
using System.Globalization;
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
    private uint? expansionId;
    private string? zoneKind;
    private ZoneCategory? category = ZoneCategory.Overworld;
    private static readonly ZoneCategory[] Categories = Enum.GetValues<ZoneCategory>();
    private readonly CancellationTokenSource catalogLifetime = new();
    private Task<List<Area>>? catalog;
    private Task<(Dictionary<string, ZoneFiles> Files, Dictionary<string, ZoneBuildCache> BuildCache)>? inventory;
    private readonly List<Area> matches = [];
    private bool eligibleOnly, cachedOnly, dirty = true;
    private int page, revision = -1;
    private const int PageSize = 25;
    private string search = "", scannedFolder = "";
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
                    expansionName = expansion.RowId == 0 ? "A Realm Reborn" : L.F($"Expansion {expansion.RowId}");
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
        string directory = scannedFolder = session.Territory.CacheDirectory;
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
        if (inventory == null || inventory.IsCompleted && (scannedFolder != session.Territory.CacheDirectory || revision != ground.PrebuildRevision ||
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

    private bool PickAreas(List<Area> areas, bool scopeChanged, float width)
    {
        if (scopeChanged)
        {
            expansionId = null;
            zoneKind = null;
        }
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
        if (changed) zoneKind = null;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##kind", $"{L.T("Type")}  {(zoneKind == null ? all : L.T(zoneKind))}"))
            if (combo)
            {
                if (ImGui.Selectable(all, zoneKind == null)) { zoneKind = null; changed = true; }
                foreach (var kind in areas.Where(a => InScope(a) && InExpansion(a)).Select(a => a.Kind).Distinct().Order())
                    if (ImGui.Selectable(L.T(kind), kind == zoneKind)) { zoneKind = kind; changed = true; }
            }
        return changed;
    }

    private bool InExpansion(Area area) => expansionId == null || expansionId == area.ExpansionId;
    private bool InKind(Area area) => InExpansion(area) && (zoneKind == null || area.Kind == zoneKind);

    private void DrawQueue()
    {
        var ground = session.Ground;
        var deferred = session.Travel.Shared.SetupPrebuild is { Count: > 0 };
        var active = ground.BackgroundTerritory;
        if (!deferred && active == null && ground.QueuedZones == 0) return;
        EnsureInventory();
        if (ImGui.Button(L.T("Stop and clear queue")))
        {
            ground.StopPrebuild();
            if (deferred)
            {
                session.Travel.Shared.SetupPrebuild = null;
                Svc.PluginInterface.SavePluginConfig(session.Travel.Shared);
            }
            return;
        }
        ImGui.SameLine();
        ImGui.AlignTextToFramePadding();
        if (deferred)
            ImGui.TextWrapped(L.T("Selected layouts will queue once the new mesh folder is active."));
        else
        {
            var text = active is { } id ? $"{TravelTerritories.TerritoryName(id)} (T{id}) · {ground.BackgroundPhase}"
                : ground.QueueWait.Length > 0 ? ground.QueueWait : L.T("Queued");
            var waiting = ground.WaitingTerritories.ToHashSet();
            Area[] areas = waiting.Count > 0 && catalog is { IsCompletedSuccessfully: true }
                ? [.. catalog.Result.Where(a => waiting.Contains(a.Id))] : [];
            var cache = inventory is { IsCompletedSuccessfully: true } ? inventory.Result.BuildCache : null;
            if (waiting.Count > 0) text += " · " + string.Format(CultureInfo.CurrentCulture, L.T("{0} waiting"), waiting.Count);
            if (areas.Length > 0) text += $" · ~{EstimateTime(EstimateBuild(areas, cache).Time.Total)}";
            ImGui.TextWrapped(text);
            if (ImGui.IsItemHovered())
            {
                using var tooltip = ImRaii.Tooltip();
                using var wrap = ImRaii.TextWrapPos(ImGui.GetFontSize() * 32);
                ImGui.TextWrapped(ground.PrebuildStatus);
                if (areas.Length > 0) DrawBuildEstimate("Waiting queue", areas, cache);
            }
        }
        if (ground.BackgroundFishingProgress is { Finished: false } fishing) DrawFishingProgress(fishing, background: true);
        ImGui.Separator();
    }

    private void AllZones()
    {
        var ground = session.Ground;
        EnsureInventory();

        if (catalog!.Exception != null || inventory?.Exception != null)
        {
            ImGui.TextWrapped(L.Message(catalog.Exception?.GetBaseException().Message) ?? L.Message(inventory!.Exception!.GetBaseException().Message));
            RescanButton();
            return;
        }
        if (!catalog.IsCompletedSuccessfully || inventory is not { IsCompletedSuccessfully: true })
        {
            ImGui.TextDisabled(L.T("Reading local territory and cache data..."));
            return;
        }
        var counts = inventory.Result.Files;
        var current = Svc.ClientState.IsLoggedIn ? Svc.ClientState.TerritoryType : 0;
        var width = (ImGui.GetContentRegionAvail().X - 3 * ImGui.GetStyle().ItemSpacing.X) / 4;
        ImGui.SetNextItemWidth(width);
        bool filterChanged = ImGui.InputTextWithHint("##zonesearch", L.T("Name, ID or layout"), ref search, 100);
        ImGui.SameLine();
        bool scopeChanged = false;
        ImGui.SetNextItemWidth(width);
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
        ImGui.SameLine();
        filterChanged |= PickAreas(catalog.Result, scopeChanged, width);
        scopeChanged |= UiWidgets.SwitchLabel(L.T("Eligible"), ref eligibleOnly);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T("Includes zones with arrival seeds and ground mesh enabled."));
        ImGui.SameLine();
        scopeChanged |= UiWidgets.SwitchLabel(L.T("Cached"), ref cachedOnly);
        ImGui.SameLine();
        RescanButton();
        filterChanged |= scopeChanged;
        if (filterChanged) page = 0;
        if (dirty || filterChanged)
        {
            matches.Clear();
            foreach (var area in catalog.Result)
                if (InScope(area) && InKind(area) &&
                    area.Search.Contains(search, StringComparison.OrdinalIgnoreCase))
                    matches.Add(area);
            dirty = false;
        }
        ImGui.SameLine();
        int pages = Math.Max(1, (matches.Count + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);
        using (ImRaii.Disabled(page == 0))
            if (ImGui.SmallButton(L.T("Previous"))) page--;
        ImGui.SameLine();
        ImGui.TextUnformatted($"{page + 1} / {pages}    " + string.Format(CultureInfo.CurrentCulture, L.T("{0} zones"), matches.Count));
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
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.F($"{area.Name}    T{id}\n{area.Key}\n{cache.Variants} territory files") +
                (cache.States > 0 ? $"\n{L.T("Saved states")}: {Size(cache.States)}" : ""));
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
            ImGui.TextUnformatted(L.Message(area.LiveOnly && id != current ? "Live visit required" : state));
            if (ImGui.IsItemHovered() && state.Length > 0) ImGui.SetTooltip(L.Message(state));
            ImGui.TableNextColumn();
            if (queued)
            {
                if (ImGui.SmallButton(L.T("Remove"))) ground.Unqueue(id);
            }
            else if (!building && id != current && !area.LiveOnly)
            {
                if (ImGui.SmallButton(L.T("Queue"))) ground.QueuePrebuild([id]);
            }
            else ImGui.TextDisabled("-");
        }
    }

    private void RescanButton()
    {
        using var disabled = ImRaii.Disabled(!catalog!.IsCompleted || inventory is { IsCompleted: false });
        if (!ImGui.Button(L.T("Rescan cache files"))) return;
        var token = catalogLifetime.Token;
        if (catalog.IsFaulted) catalog = Task.Run(() => ReadAreas(token), token);
        ScanFiles();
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
        DestinationTable.StatusIcon(bytes > 0, L.T("Cached"), L.T("No cached file"), inline: true);
        if (bytes <= 0) return;
        ImGui.SameLine();
        ImGui.TextUnformatted(bytes < 1048576 ? $"{bytes / 1024d:N0} KB" : $"{bytes / 1048576d:N1} MB");
    }
}
