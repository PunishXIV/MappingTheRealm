using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Enums;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.Navigation.Settings;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using static MappingTheRealm.Navigation.TravelUI.UiWidgets;

namespace MappingTheRealm.Navigation.TravelUI;

internal sealed partial class WorldTravelUI(
    TravelHost service,
    TerritoryNavigation manager,
    System.Action stopTravel) : IDisposable
{
    private readonly MappingAddressBookUI addresses = new(service.Shared, service,
        () => Svc.PluginInterface.SavePluginConfig(service.Shared));
    private CancellationTokenSource? preview;
    private Task<TransportStop[]>? previewStops;
    internal bool IsPathing => service.IsPathing;
    private bool _active => IsPathing || preview != null;
    private Vector3? flagPosition;
    private uint flagTerritory;
    private string worldSearch = string.Empty;

    public void Dispose()
    {
        LocalPaths.Clear();
        preview?.Cancel();
        _reachCollectionCancellation?.Cancel();
        databaseLifetime.Cancel();
        databaseLifetime.Dispose();
    }

    internal void DrawAddresses(Action<int> shortcut) => addresses.Draw(shortcut);

    internal void DrawWorldVisit()
    {
        ImGui.TextDisabled(L.T("World Visit").ToUpper(System.Globalization.CultureInfo.CurrentCulture));
        var selected = TravelHost.GetWorldVisitHub(service.Shared.WorldVisitAetheryte);
        var widestHub = 0f;
        foreach (var hub in TravelHost.WorldVisitHubs) widestHub = MathF.Max(widestHub, ImGui.CalcTextSize(hub.Name).X);
        UiWidgets.FitComboWidth(widestHub);
        if (ImGui.BeginCombo(L.T("Departure aetheryte"), selected.Name))
        {
            foreach (var hub in TravelHost.WorldVisitHubs)
                if (ImGui.Selectable(hub.Name, selected == hub))
                {
                    service.Shared.WorldVisitAetheryte = hub.Aetheryte;
                    Svc.PluginInterface.SavePluginConfig(service.Shared);
                }
            ImGui.EndCombo();
        }
        ImGui.TextWrapped(L.Message(service.WorldVisitStatus ?? _message));

        if (Svc.Objects.LocalPlayer?.CurrentWorld.ValueNullable is not { } current) return;
        ImGui.InputTextWithHint("##world", L.T("Search world or data center"), ref worldSearch, 80);
        using var disabled = ImRaii.Disabled(_active);
        var dataCenters = Svc.Data.GetExcelSheet<WorldDCGroupType>();
        var region = current.DataCenter.Value.Region.RowId;
        var groups = Svc.Data.GetExcelSheet<World>()
            .Where(world => world.IsPublic && world.RowId != current.RowId && world.DataCenter.Value.Region.RowId == region)
            .GroupBy(world => TravelHost.WorldVisitDataCenter(world, dataCenters).RowId)
            .OrderBy(group => group.Key).ToArray();
        using var table = ImRaii.Table("##WorldVisitDataCenters", 2, ImGuiTableFlags.SizingStretchSame);
        if (!table) return;
        foreach (var group in groups)
        {
            ImGui.TableNextColumn();
            var dataCenter = dataCenters.GetRow(group.Key).Name.ExtractText();
            ImGui.TextUnformatted(dataCenter);
            var matchesDataCenter = dataCenter.Contains(worldSearch, StringComparison.OrdinalIgnoreCase);
            foreach (var world in group.OrderBy(world => world.Name.ExtractText(), StringComparer.OrdinalIgnoreCase))
            {
                var name = world.Name.ExtractText();
                if ((matchesDataCenter || name.Contains(worldSearch, StringComparison.OrdinalIgnoreCase)) &&
                    ImGui.Button($"{name}##{world.RowId}", new Vector2(-1, 0)))
                    _ = RunAsync(() => service.VisitWorldFromUiAsync(world.RowId), 0);
            }
        }
    }

    internal void Stop() => stopTravel();

    internal void CancelPreviews()
    {
        LocalPaths.Clear();
        preview?.Cancel();
        _reachCollectionCancellation?.Cancel();
        alternatives.Clear();
        chosen = null;
        _steps = [];
        _goalTerritory = 0;
        _message = L.T("Stopped.");
    }

    internal bool PreviewPending => preview != null;

    internal RemoteMapPaths LocalPaths { get; } = new();
    internal bool PreviewMatches(uint territory, Vector3 point, int? ward = null) => _goalWard == ward && _goalTerritory == territory && _goalPosition == point;

    internal void ClearPlannerPreview(uint territory, Vector3 point, int? ward = null)
    {
        if (!PreviewMatches(territory, point, ward)) return;
        preview?.Cancel();
        alternatives.Clear();
        chosen = null;
        _steps = [];
        _goalTerritory = 0;
    }

    private PlannerOrigin? plannerOrigin;

    internal void DrawPlannerRoute(uint territory, Vector3 point, bool followPlayer = false, bool edited = false, int? ward = null)
    {
        if (!IsPathing && !PreviewMatches(territory, point, ward))
        {
            ImGui.TextDisabled(L.T("Refresh route to preview this destination."));
            return;
        }
        if (followPlayer && !IsPathing && !PreviewPending && !LocalPaths.Pending &&
            (alternatives.Count == 0 || chosen != null) && plannerOrigin is { } origin &&
            Svc.Objects.LocalPlayer is { } player && origin.NeedsRefresh(player.Position, Environment.TickCount64))
            _ = PreviewAsync(territory, point, planner: true, flag: previewFlag, refresh: true, ward: ward);

        var steps = IsPathing ? service.UiRouteSteps : _steps;
        if (!IsPathing) { ImGui.TextWrapped(L.Message(_message)); if (!edited) DrawComparison(); }
        if (steps.Count == 0) return;
        if (!IsPathing) DrawPreviewActions(steps);
        DrawRouteList(steps, IsPathing ? service.UiRouteStepIndex : -1);
    }

    internal Task TravelAsync(uint territory, Vector3? position, int? ward, int? plot = null, bool flag = false)
    {
        if (TravelTerritories.IsHousing(territory) != ward.HasValue || ward is < 1 or > 30 || plot is < 1 or > 60 || plot.HasValue && !ward.HasValue)
        {
            Svc.Chat.Print(L.T("Choose an outdoor housing district, ward 1-30 and optional plot 1-60."));
            return Task.CompletedTask;
        }
        Ipc.MovementOptions? policy = chosen != null && territory == _goalTerritory && position == _goalPosition
            ? new() { Profile = chosen } : null;
        return RunAsync(() => plot is { } number ? service.TravelToPlotFromUiAsync(territory, ward!.Value, number)
            : flag && position is { } point ? service.TravelToMapFlagFromUiAsync(territory, point, ward, policy)
            : service.TravelFromUiAsync(territory, position, ward, policy), territory, position, ward);
    }

    internal Task GoToObjectiveAsync(GuideDestination target) =>
        RunAsync(() => service.ApproachAsync(target.Territory, target.Position,
            target.Radius > 0 ? target.Radius : 3f, includeHeight: target.Radius <= 0), target.Territory, target.Position);

    private async Task RunAsync(Func<Task> run, uint territory, Vector3? position = null, int? ward = null)
    {
        if (_active) { Svc.Chat.Print(L.T("Movement is already in progress. Use /mtr stop first.")); return; }
        SetRoute([], territory, position, ward);
        _message = L.T("Planning route...");
        try
        {
            await run();
            _message = L.T("Route complete.");
        }
        catch (OperationCanceledException) { _message = L.T("Stopped."); }
        catch (Exception ex) { Svc.Log.Error(ex, "Travel failed"); _message = ex.Message; }
        Svc.Chat.Print(L.F($"World Travel: {L.Message(_message)}"));
    }

    internal async Task PreviewAsync(uint territory, Vector3? position, bool check = false, bool planner = false, bool flag = false, bool refresh = false, int? ward = null)
    {
        if (IsPathing || !planner && preview != null) return;
        preview?.Cancel();
        if (!check && !refresh) SetRoute([], territory, position, ward);
        var from = planner ? Svc.Objects.LocalPlayer?.Position : null;
        using var source = preview = CancellationTokenSource.CreateLinkedTokenSource(databaseLifetime.Token);
        _message = L.T("Planning route...");
        try
        {
            if (check && position is { } point)
            {
                var reachable = await service.CanReachFromUiAsync(territory, point, source.Token);
                source.Token.ThrowIfCancellationRequested();
                _message = reachable ? L.T("Reachable.") : L.T("Unreachable.");
            }
            else
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                var steps = await service.PreviewFromUiAsync(territory, position, source.Token, refresh ? chosen : null, ward);
                source.Token.ThrowIfCancellationRequested();
                if (steps.Length > 0 && position != null && (flag || !planner && position == flagPosition && territory == flagTerritory) &&
                    territory != Svc.ClientState.TerritoryType)
                    steps[^1] = steps[^1] with { ResolveDestinationHeight = true };
                SetRoute(steps, territory, position, ward, refresh: refresh);
                if (ward.HasValue && position == null && steps.Length == 0)
                    _message = L.F($"Already in ward {ward}.");
                previewFlag = flag || !planner && position == flagPosition && territory == flagTerritory;
                previewStops = service.Transport;
                var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                _message += L.F($"   Planned in {elapsed.TotalMilliseconds:F0} ms");
                if (!refresh) Svc.Log.Information($"World Travel preview to T{territory}: {steps.Length} steps in {elapsed.TotalMilliseconds:F0} ms");
                foreach (var step in steps)
                    Svc.Log.Debug($"  {step.Mode} T{step.FromTerritoryId} to T{step.ToTerritoryId} (metadata {step.MetadataId})");
            }
        }
        catch (Exception) when (source.IsCancellationRequested)
        {
            if (ReferenceEquals(preview, source)) _message = L.T("Stopped.");
            return;
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"World Travel preview failed for T{territory}");
            _message = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(preview, source))
            {
                preview = null;
                if (!source.IsCancellationRequested && from is { } start)
                    plannerOrigin = new(start, Environment.TickCount64);
            }
        }
        if (!planner) Svc.Chat.Print(L.F($"World Travel: {L.Message(_message)}"));
    }

    private IReadOnlyList<CoreTravelStep> _steps = [];
    internal IReadOnlyList<CoreTravelStep> PreviewSteps => _steps;
    internal long PreviewSelectedAt { get; private set; }
    private uint _territory = Svc.ClientState.TerritoryType;
    private int _destinationWard;
    private DestinationMenu? _destinations;
    private HashSet<uint>? accessible;
    private Task<uint[]>? destinationTask;
    private (ulong Character, uint Territory) destinationContext, destinationRequest;
    private long nextDestinationRefresh;

    private uint? _selectedExpansion;
    private uint? _selectedRegion;
    private bool _destinationSelectionInitialized;
    private Vector3 _position;
    private bool _usePosition;
    private uint _goalTerritory;
    private int? _goalWard;
    private Vector3? _goalPosition;
    private string _message = string.Empty;
    private static readonly uint[] HousingTerritories = TravelTerritories.HousingDistricts;
    private int _housingDistrict;
    private int _housingWard = 1;
    private int _housingPlot;

    internal void SetRoute(IReadOnlyList<CoreTravelStep> steps, uint territory, Vector3? position, int? ward = null, bool refresh = false)
    {
        alternatives.Clear();
        plannerOrigin = null;
        if (!refresh) chosen = null;
        previewFlag = false;
        _steps = steps;
        if (!refresh && steps.Count != 0) PreviewSelectedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        _goalTerritory = territory;
        _goalWard = ward;
        _goalPosition = position;
        _message = steps.Count == 0 ? L.T("No route found, or already at the destination.") : L.F($"{steps.Count} route steps");
        if (ward.HasValue && steps.Any(s => s.IsWardChange))
            _message += L.F($"   Ward {ward} arrival estimated. Travel recalculates inside the ward.");
    }

    private void DrawPreviewActions(IReadOnlyList<CoreTravelStep> steps)
    {
        if (ImGui.SmallButton(L.T("Show preview on map")))
        {
            PreviewSelectedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var display = NavigationPreferences.Current.Display;
            display.ShowPreviewRoute = true;
            NavigationPreferences.Current.NotifyModified();
            var leg = steps[0];
            var map = Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(leg.FromTerritoryId)?.Map.RowId ?? 0;
            if (map != 0) DestinationTable.OpenMap(leg.FromTerritoryId, map);
        }
        ImGui.SameLine();
        ImGui.TextDisabled(L.F($"~{steps.Sum(s => s.Cost):F0} s   ~{steps.Sum(s=>(decimal)s.GilCost):N0} gil   Dashed lines connect planned stops."));
        ImGui.SameLine();
        if (ImGui.SmallButton(L.T("Clear preview")))
        {
            preview?.Cancel();
            plannerOrigin = null;
            _steps = [];
        }
    }

    internal IReadOnlyList<CoreTravelStep> RouteSteps => service.IsPathing ? service.UiRouteSteps : _steps;
    internal int RouteStepIndex => service.IsPathing ? service.UiRouteStepIndex : -1;
    internal bool HasComparison => !_active && _goalTerritory != 0 && _steps.Count > 0;
    internal TravelReport? LatestReport => service.LatestReport;

    internal void DrawTravelNotes()
    {
        if (service.IsNavigatorUnavailable) ImGui.TextWrapped(L.T("Travel data unavailable. Retry from Developer tools > Travel diagnostics."));
        else if (!service.IsNavigatorReady) ImGui.TextDisabled(L.T("Loading travel data..."));
        if (!service.IsPathing && !string.IsNullOrEmpty(_message))
            using (ImRaii.PushColor(ImGuiCol.Text, WorldTravelTheme.Text3))
                ImGui.TextWrapped(L.Message(_message));
        if (!_active && _goalTerritory != 0 &&
            previewStops is { IsCompletedSuccessfully: true } stops &&
            stops.Result.Where(s => s.Territory == _goalTerritory && s.Kind == "Aetheryte" && !s.TargetOnly &&
                s.Position != null && s.Unlocked() == false)
            .MinBy(s => Vector3.DistanceSquared(s.Position!.Value, _goalPosition ?? default)) is { } locked)
        {
            UiWidgets.Notice(FontAwesomeIcon.ExclamationTriangle, WorldTravelTheme.Warning,
                L.F($"Unattuned in this zone: {locked.Name}. Attuning enables future teleports."));
            if (ImGui.SmallButton(L.T("Travel to aetheryte"))) _ = TravelAsync(locked.Territory, locked.Position, null);
        }
        if (!_active && destinationKind == DestinationKind.Coordinates && _territory != 0 && !TravelTerritories.IsHousing(_territory) &&
            ImGui.SmallButton(L.T("Check reachability")))
            _ = PreviewAsync(_territory, _position, true);
    }

    internal void DrawRoute()
    {
        var steps = RouteSteps;
        if (steps.Count == 0)
        {
            ImGui.TextColored(WorldTravelTheme.Text4, L.T("Choose a destination, then Start travel or Preview."));
            return;
        }
        DrawRouteList(steps, RouteStepIndex);
        if (!_active) DrawPreviewActions(steps);
    }

    private void RequestSelectedDestination(bool execute)
    {
        if (TravelTerritories.IsHousing(_territory) && _destinationWard is < 1 or > 30)
        {
            _message = L.T("Select the destination ward (1-30). Map flags do not store a ward.");
            return;
        }
        Vector3? point = _usePosition ? _position : null;
        int? ward = TravelTerritories.IsHousing(_territory) ? _destinationWard : null;
        if (execute)
            _ = TravelAsync(_territory, point, ward, flag: point.HasValue && point == flagPosition && _territory == flagTerritory);
        else
            _ = PreviewAsync(_territory, point, ward: ward);
    }

    private void RefreshDestinations()
    {
        var context = (Character: Svc.PlayerState.ContentId, Territory: (uint)Svc.ClientState.TerritoryType);
        if (context != destinationContext)
        {
            accessible = null;
            _destinations = null;
            destinationContext = context;
            nextDestinationRefresh = 0;
        }
        if (destinationTask is { IsCompleted: true } finished)
        {
            destinationTask = null;
            if (finished.IsFaulted) Svc.Log.Error(finished.Exception!, "Loading available destinations failed");
            if (destinationRequest == context && finished.IsCompletedSuccessfully &&
                accessible?.SetEquals(finished.Result) != true)
            {
                accessible = finished.Result.ToHashSet();
                _destinations = null;
                if (_territory != 0)
                    SyncDestinationSelection();
            }
        }
        if (destinationTask is null && context.Character != 0 && Svc.Objects.LocalPlayer != null &&
            !_active && Environment.TickCount64 >= nextDestinationRefresh)
        {
            destinationRequest = context;
            destinationTask = service.GetTravelDestinationsFromUiAsync(context.Territory, databaseLifetime.Token);
            nextDestinationRefresh = Environment.TickCount64 + 10_000;
        }
    }

    private DestinationMenu? Destinations()
    {
        if (_destinations is not null)
            return _destinations;
        var sheet = Svc.Data.GetExcelSheet<TerritoryType>();
        if (sheet is null)
            return null;

        var menu = new DestinationMenu();
        foreach (var row in sheet)
        {
            if (!row.IsInUse || !(TravelTerritories.IsHousing(row.RowId) ||
                (accessible?.Contains(row.RowId) ?? row.TerritoryIntendedUse.RowId is 0 or 1 or 23)) ||
                row.PlaceName.RowId == 0 || row.PlaceNameRegion.RowId == 0)
                continue;

            var expansion = TravelTerritories.CatalogExpansion(row, sheet);
            var region = row.PlaceNameRegion;
            var group = menu.ExpansionById(expansion.RowId);
            menu.Add(row.RowId, expansion.RowId, group?.Name ?? expansion.Value.Name.ExtractText(),
                region.RowId, group?.RegionById(region.RowId)?.Name ?? region.Value.Name.ExtractText(),
                row.PlaceName.Value.Name.ExtractText());
        }
        menu.Finish();
        return _destinations = menu;
    }

    private void SyncDestinationSelection()
    {
        (_selectedExpansion, _selectedRegion) = Destinations()?.Location(_territory) ?? default;
    }

    private void DrawDestinationSelector()
    {
        var menu = Destinations();
        if (menu is null || menu.Expansions.Count == 0)
        {
            ImGui.TextDisabled(L.T("Destination list unavailable."));
            return;
        }
        if (!_destinationSelectionInitialized)
        {
            _destinationSelectionInitialized = true;
            SyncDestinationSelection();
        }

        var selectedExpansion = menu.ExpansionById(_selectedExpansion);
        var expansionName = selectedExpansion?.Name ?? L.T("Select expansion");
        var widest = ImGui.CalcTextSize(L.T("Select expansion")).X;
        foreach (var expansion in menu.Expansions) widest = MathF.Max(widest, ImGui.CalcTextSize(expansion.Name).X);
        UiWidgets.FitComboWidth(widest);
        if (ImGui.BeginCombo(L.T("Expansion"), expansionName))
        {
            foreach (var expansion in menu.Expansions)
                if (ImGui.Selectable($"{expansion.Name}##{expansion.Id}",
                        expansion.Id == _selectedExpansion) && expansion.Id != _selectedExpansion)
                {
                    selectedExpansion = expansion;
                    _selectedExpansion = expansion.Id;
                    _selectedRegion = null;
                    _territory = 0;
                    _destinationWard = 0;
                    _usePosition = false;
                }
            ImGui.EndCombo();
        }

        var selectedRegion = selectedExpansion?.RegionById(_selectedRegion);
        var regionName = selectedRegion?.Name ?? L.T("Select region");
        widest = ImGui.CalcTextSize(L.T("Select region")).X;
        foreach (var region in selectedExpansion?.Regions ?? []) widest = MathF.Max(widest, ImGui.CalcTextSize(region.Name).X);
        UiWidgets.FitComboWidth(widest);
        using (ImRaii.Disabled(_selectedExpansion is null))
            if (ImGui.BeginCombo(L.T("Region"), regionName))
            {
                foreach (var region in selectedExpansion?.Regions ?? [])
                    if (ImGui.Selectable($"{region.Name}##{region.Id}",
                            region.Id == _selectedRegion) && region.Id != _selectedRegion)
                    {
                        selectedRegion = region;
                        _selectedRegion = region.Id;
                        _territory = 0;
                        _destinationWard = 0;
                        _usePosition = false;
                    }
                ImGui.EndCombo();
            }

        var areaName = selectedRegion?.AreaName(_territory) ??
            (_territory != 0 ? TravelTerritories.TerritoryName(_territory) : L.T("Select area"));
        widest = MathF.Max(ImGui.CalcTextSize(L.T("Select area")).X, ImGui.CalcTextSize(areaName).X);
        foreach (var area in selectedRegion?.Areas ?? []) widest = MathF.Max(widest, ImGui.CalcTextSize(area.Label).X);
        UiWidgets.FitComboWidth(widest);
        using (ImRaii.Disabled(_selectedRegion is null))
            if (ImGui.BeginCombo(L.T("Area"), areaName))
            {
                foreach (var area in selectedRegion?.Areas ?? [])
                {
                    if (ImGui.Selectable($"{area.Label}##{area.Id}", area.Id == _territory))
                    {
                        if (_territory != area.Id)
                        {
                            _usePosition = false;
                            _destinationWard = 0;
                        }
                        _territory = area.Id;
                    }
                }
                ImGui.EndCombo();
            }
    }

    private Task<string>? recording;

    internal void DrawRouteActivity(TravelReport report)
    {
        var state = report.Read();
        ImGui.TextWrapped(L.Message(report.Title));
        ImGui.TextDisabled(L.F($"Requested by {report.Owner}"));
        ImGui.TextWrapped(service.Stopping ? L.T("Cancelling route") : L.Message(state.Status));
        if (!state.Active && state.Entries[^1].Detail is { } reason)
            ImGui.TextWrapped(L.Message(reason));
        if (ImGui.SmallButton(L.T("Copy route report")))
            ImGui.SetClipboardText(report.Format());
        ImGui.SameLine();
        using (ImRaii.Disabled(recording is { IsCompleted: false }))
            if (ImGui.SmallButton(L.T("Export replay ZIP")))
                recording = report.ExportAsync(System.IO.Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "replays"), ZoneMapView.ExportMap);
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Includes caller, destinations, zone maps, activity and movement from the start of this route. Review before sharing."));
        if (recording is { IsCompletedSuccessfully: true })
        {
            ImGui.TextWrapped(recording.Result);
            if (ImGui.SmallButton(L.T("Copy replay path"))) ImGui.SetClipboardText(recording.Result);
        }
        else if (recording?.Exception is { } failure) ImGui.TextWrapped(L.Message(failure.GetBaseException().Message));
        if (!ImGui.CollapsingHeader(L.T("Route activity"))) return;

        using var timeline = ImRaii.Child("##RouteActivity", new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 10), true);
        if (!timeline) return;
        var follow = ImGui.GetScrollY() >= ImGui.GetScrollMaxY() - 1f;
        if (state.Omitted > 0)
            ImGui.TextDisabled(L.F($"{state.Omitted} earlier entries omitted"));
        foreach (var entry in state.Entries)
        {
            ImGui.PushID(entry.Number);
            ImGui.TextDisabled($"{entry.Elapsed.TotalSeconds,6:F1}s");
            ImGui.SameLine();
            if (entry.Detail == null)
                ImGui.TextWrapped(L.Message(entry.Summary));
            else if (ImGui.TreeNode(L.Message(entry.Summary)))
            {
                ImGui.TextWrapped(L.Message(entry.Detail));
                ImGui.TreePop();
            }
            ImGui.PopID();
        }
        if (follow && state.Active)
            ImGui.SetScrollHereY(1f);
    }

    private void DrawRouteList(IReadOnlyList<CoreTravelStep> steps, int stepIndex)
    {
        var draw = ImGui.GetWindowDrawList();
        var width = ImGui.GetContentRegionAvail().X;
        var row = Px(22);
        var circle = Px(16);
        var line = ImGui.GetTextLineHeight();
        for (var i = 0; i < steps.Count; ++i)
        {
            var step = steps[i];
            var done = stepIndex >= 0 && i < stepIndex;
            var current = i == stepIndex;
            var pride = WorldTravelTheme.IsPride(ThemePart.Route);
            var accent = pride ? WorldTravelTheme.Rainbow[i % WorldTravelTheme.Rainbow.Length] : WorldTravelTheme.Route;
            var start = ImGui.GetCursorScreenPos();
            ImGui.PushID(i);
            ImGui.InvisibleButton("##step", new Vector2(width, row));
            ImGui.PopID();
            var hovered = ImGui.IsItemHovered();
            if (current) draw.AddRectFilled(start, start + new Vector2(width, row), WorldTravelTheme.U32(WorldTravelTheme.Field), WorldTravelTheme.Rounding);
            var center = start + new Vector2(Px(5) + circle / 2, row / 2);
            var number = (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (done)
            {
                draw.AddCircleFilled(center, circle / 2, WorldTravelTheme.U32(WorldTravelTheme.Success with { W = 0.14f }), 20);
                UiWidgets.Glyph(center, FontAwesomeIcon.Check, WorldTravelTheme.Success, Px(8));
            }
            else
            {
                if (current) draw.AddCircleFilled(center, circle / 2, WorldTravelTheme.U32(accent), 20);
                else draw.AddCircle(center, circle / 2 - Px(0.75f), WorldTravelTheme.U32(pride ? accent : WorldTravelTheme.Line2), 20, Px(1.5f));
                var size = ImGui.CalcTextSize(number) * 0.75f;
                draw.AddText(ImGui.GetFont(), ImGui.GetFontSize() * 0.75f, center - size / 2,
                    WorldTravelTheme.U32(current ? WorldTravelTheme.Ink : WorldTravelTheme.Text3), number);
            }

            var destination = service.ShardName(step) ?? TravelTerritories.TerritoryName(step.ToTerritoryId);
            var label = L.F($"{StepViaLabel(step)} to {destination}");
            var textX = start.X + Px(5) + circle + Px(7);
            var textY = start.Y + (row - line) / 2;
            var meta = current ? L.T("now") : step.GilCost > 0 ? $"{step.GilCost:N0} gil" : $"{step.Cost:F0} s";
            var metaWidth = ImGui.CalcTextSize(meta).X + (current ? Px(12) : 0);
            var metaX = start.X + width - Px(5) - metaWidth;
            draw.PushClipRect(new Vector2(textX, start.Y), new Vector2(metaX - Px(6), start.Y + row), true);
            if (current) UiWidgets.Bold(draw, new Vector2(textX, textY), WorldTravelTheme.Text, label);
            else draw.AddText(new Vector2(textX, textY), WorldTravelTheme.U32(done ? WorldTravelTheme.Text4 : WorldTravelTheme.Text), label);
            draw.PopClipRect();
            if (current)
            {
                var chip = new Vector2(metaX, start.Y + (row - Px(17)) / 2);
                draw.AddRectFilled(chip, chip + new Vector2(metaWidth, Px(17)), WorldTravelTheme.U32(accent with { W = 0.16f }), Px(8.5f));
                draw.AddText(UiWidgets.Snap(new Vector2(metaX + Px(6), textY)), WorldTravelTheme.U32(accent), meta);
            }
            else draw.AddText(new Vector2(metaX, textY), WorldTravelTheme.U32(WorldTravelTheme.Text4), meta);

            if (hovered)
            {
                var target = step.ResolveDestinationHeight ? L.F($"X {step.To.X:F1}, Z {step.To.Z:F1} (height on arrival)") : step.To.ToString();
                ImGui.SetTooltip(step.Mode == TravelMode.Walk
                    ? L.F($"{TravelTerritories.TerritoryName(step.FromTerritoryId)} {step.From} to {target}\nMovement")
                    : L.F($"{TravelTerritories.TerritoryName(step.FromTerritoryId)} {step.From} to {target}\n{StepViaLabel(step)} {step.MetadataId}"));
            }
        }
    }

    internal void DrawSettings(PreferencesPanel preferences, SetupWindow setup)
    {
        using (var column = Column("##travelLeft", 0, 2))
            if (column)
            {
                using (BeginCard(L.T("Language")))
                {
                    preferences.DrawLanguage();
                    if (ImGui.Button(L.T("Setup.Open"))) setup.Open();
                }
                using (BeginCard(L.T("Status display"))) StatusDisplay();
                TravelProfiles();
                using (BeginCard(L.T("Movement"), Svc.ClientState.IsLoggedIn ? L.T("this character") : L.T("defaults")))
                    TravelMovement();
            }
        using (var column = Column("##travelRight", 1, 2))
            if (column)
            {
                using (BeginCard(L.T("Teleports and transport"))) TravelTransport();
                using (BeginCard(L.T("Cost"))) TravelCost();
            }
    }

    internal static void StatusDisplay()
    {
        var prefs = NavigationPreferences.Current;
        if (SwitchRow(L.T("Replace status bar with DTR entry"), ref prefs.Display.UseDtrBar))
            prefs.NotifyModified();
    }

    internal void TravelProfiles(bool showHint = true)
    {
        using var card = BeginCard(L.T("Profile"));
        DrawProfiles(card, showHint);
    }

    internal unsafe void TravelMovement(bool setup = false)
    {
        var settings = WorldTravelConfig.Settings;
        var changed = false;
        changed |= SwitchRow(L.T("Use Sprint"), ref settings.UseSprint);
        using (ImRaii.Disabled(!settings.UseSprint))
            changed |= DistanceRow(L.T("Minimum sprint distance"), ref settings.MinRunDistance);
        changed |= SwitchRow(L.T("Use mount"), ref settings.UseMount);
        using (ImRaii.Disabled(!settings.UseMount))
        {
            var state = Svc.ClientState.IsLoggedIn ? PlayerState.Instance() : null;
            var selectedMount = EnglishData.Row<Mount>(settings.SelectedMountId);
            var preview = settings.SelectedMountId == 0 ? L.T("Mount Roulette") :
                state is not null && state->IsMountUnlocked(settings.SelectedMountId)
                    ? selectedMount?.Singular.ExtractText() ?? L.T("Unavailable mount")
                    : L.T("Unavailable mount");
            var row = ControlRow(L.T("Mount"), null, MathF.Min(ImGui.GetContentRegionAvail().X * 0.6f,
                ComboWidth(MathF.Max(ImGui.CalcTextSize(preview).X, ImGui.CalcTextSize(L.T("Unavailable mount")).X))));
            if (ImGui.BeginCombo("##mount", preview))
            {
                if (ImGui.Selectable(L.T("Mount Roulette"), settings.SelectedMountId == 0))
                {
                    settings.SelectedMountId = 0;
                    changed = true;
                }
                var mounts = EnglishData.Sheet<Mount>();
                if (state is not null && mounts is not null)
                    foreach (var mount in mounts)
                        if (state->IsMountUnlocked(mount.RowId) &&
                            ImGui.Selectable($"{mount.Singular.ExtractText()}##{mount.RowId}",
                                settings.SelectedMountId == mount.RowId))
                        {
                            settings.SelectedMountId = mount.RowId;
                            changed = true;
                        }
                ImGui.EndCombo();
            }
            EndSettingRow(row);
            changed |= DistanceRow(L.T("Minimum mount distance"), ref settings.MinMountDistance);
            changed |= SwitchRow(L.T("Use flying"), ref settings.UseFlight);
        }
        if (changed) WorldTravelConfig.NotifyModified(setup);
    }

    internal void TravelTransport(bool setup = false)
    {
        var settings = WorldTravelConfig.Settings;
        var changed = false;
        changed |= SwitchRow(L.T("Use aetherytes"), ref settings.UseAetherytes);
        changed |= SwitchRow(L.T("Use aethernet"), ref settings.UseAethernet);
        changed |= SwitchRow(L.T("Use warps"), ref settings.UseWarps, L.T("NPCs and objects that move you elsewhere."));
        changed |= SwitchRow(L.T("Use Chocobo Porters"), ref settings.UseChocoboPorter);
        changed |= IntRow(L.T("Minimum teleport distance"), ref settings.MinimumTeleportDistance, 0, 10000, "%d yalms",
            L.T("Skip a same-zone teleport when a complete walking or flying route to the aetheryte is shorter than this distance."));
        if (changed) WorldTravelConfig.NotifyModified(setup);
    }

    internal void TravelCost(bool setup = false)
    {
        var settings = WorldTravelConfig.Settings;
        var changed = false;
        changed |= IntRow(L.T("Keep at least"), ref settings.MinimumGilReserve, 0, 999999999, "%d gil",
            L.T("Travel does not spend gil below this amount."), ImGuiSliderFlags.Logarithmic);
        changed |= SwitchRow(L.T("Paid travel must save time"), ref settings.UsePaidTravelSavingsThreshold);
        using (ImRaii.Disabled(!settings.UsePaidTravelSavingsThreshold))
            changed |= IntRow(L.T("Minimum time saved"), ref settings.MinimumPaidTravelSavingsSeconds, 1, 600, "%d s");
        if (changed) WorldTravelConfig.NotifyModified(setup);
    }

    private static bool IntRow(string label, ref int value, int min, int max, string format, string? hint = null,
        ImGuiSliderFlags flags = ImGuiSliderFlags.None)
    {
        var row = ControlRow(label, hint);
        ImGui.PushID(label);
        var changed = ImGui.SliderInt("##value", ref value, min, max, format, flags);
        ImGui.PopID();
        EndSettingRow(row);
        return changed;
    }

    private static bool DistanceRow(string label, ref uint value)
    {
        var distance = (int)Math.Min(value, 10000u);
        if (!IntRow(label, ref distance, 0, 10000, value > 10000 ? L.F($"{value} yalms") : "%d yalms", null, ImGuiSliderFlags.Logarithmic))
            return false;
        value = (uint)distance;
        return true;
    }

    internal void DrawDebugSettings()
    {
        var settings = WorldTravelConfig.Settings;
        EnsureDataLoaded();
        ImGui.TextDisabled(L.T("TRAVEL DEBUG (SESSION ONLY)"));
        ImGui.Spacing();
        ImGui.TextDisabled(L.T("EXCLUDED AETHERYTES"));
        var aetherytes = _navigator?.GetAetherytes();
        if (aetherytes is null)
        {
            if (_loadingData)
                ImGui.TextDisabled(L.T("Loading aetherytes..."));
            else if (ImGui.Button(L.T("Retry loading aetherytes")))
                _ = LoadDataAsync();
            if (_dataError.Length > 0)
                ImGui.TextWrapped(L.Message(_dataError));
        }
        else
        {
            UiWidgets.FitCombo(L.T("Select an aetheryte..."));
            if (ImGui.BeginCombo(L.T("Add aetheryte"), L.T("Select an aetheryte...")))
            {
                foreach (var aetheryte in aetherytes.Values
                    .Where(a => a.IsAetheryte && !settings.ExcludedAetheryteIds.Contains(a.Id))
                    .OrderBy(a => a.Name))
                    if (ImGui.Selectable($"{aetheryte.Name}##{aetheryte.Id}"))
                        settings.ExcludedAetheryteIds.Add(aetheryte.Id);
                ImGui.EndCombo();
            }
        }

        using var table = ImRaii.Table("##ExcludedAetherytes", 3,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp);
        if (!table)
            return;
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 36);
        ImGui.TableSetupColumn(L.T("Aetheryte"));
        ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed, 65);
        ImGui.TableHeadersRow();
        foreach (var id in settings.ExcludedAetheryteIds.OrderBy(id => id).ToArray())
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (ImRaii.PushFont(UiBuilder.IconFont))
                if (ImGui.SmallButton($"{FontAwesomeIcon.Trash.ToIconString()}##remove{id}"))
                    settings.ExcludedAetheryteIds.Remove(id);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(aetherytes is not null && aetherytes.TryGetValue(id, out var aetheryte)
                ? aetheryte.Name : L.F($"Aetheryte {id}"));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(id.ToString());
        }
    }

    private bool UseMapFlag()
    {
        if (MapUtils.ReadMapFlag() is not { } marker) return false;
        flagTerritory = _territory = marker.Territory;
        _destinationWard = _territory == Svc.ClientState.TerritoryType && TravelTerritories.IsHousing(_territory)
            ? MappingAddressBookUI.GetHousingWard() ?? 0 : 0;
        flagPosition = _position = marker.Territory == Svc.ClientState.TerritoryType
            ? manager.FindMapDestinationFloor(marker.Position) ?? marker.Position : marker.Position;
        _usePosition = true;
        SyncDestinationSelection();
        return true;
    }

    internal static string StepViaLabel(CoreTravelStep step) => L.T(step.Mode switch
    {
        TravelMode.Walk => TravelReport.MovementLabel(step.GroundMovement),
        TravelMode.Teleport => "Aetheryte teleport",
        TravelMode.Aethernet => "Aethernet crystal",
        TravelMode.Warp when step.IsWardChange => L.F($"Select ward {step.MetadataId[5..]}"),
        TravelMode.Warp => "NPC / object",
        TravelMode.ExitRange => "Zone gate",
        TravelMode.ChocoboPorter => "Chocobo porter",
        TravelMode.Portal => "Portal",
        TravelMode.MoonTravel => "Moon travel",
        TravelMode.EventPathMove => "Scripted Ride",
        TravelMode.Return => "Return",
        _ => string.Empty,
    });

}
