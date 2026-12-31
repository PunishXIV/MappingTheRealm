using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Ground.Search;
using MappingTheRealm.Navigation.TravelUI;

namespace MappingTheRealm.Navigation;

internal sealed partial class MapTools
{
    private enum MapAction { None, Travel, Preview, Save, Inspect, Draw }

    private sealed record MapSelection(MapAction Action, uint Territory, uint Map, Vector3 Point,
        Vector2 Anchor, uint PlayerTerritory, bool FromMap, int? Ward);

    private MapSelection? selection, shownSelection;
    private CancellationTokenSource? floorRequest;
    private Task<Vector3[]>? floorLookup;
    private Vector3[] choices = [];
    private uint visibleMap;
    private int chosenWard;
    private bool openPicker, pickerVisible;

    private static string ActionLabel(MapAction action) => L.T(action switch
    {
        MapAction.Travel => "Travel",
        MapAction.Preview => "Preview",
        _ => "Save address"
    });

    private void Select(uint zone, uint mapId, Vector2 location, MapAction action, bool fromMap = false)
    {
        CancelSelection();
        if (action is MapAction.Travel or MapAction.Preview && Busy)
        {
            Svc.Chat.Print(L.T("[MTR] Navigation is busy. Stop the current route or wait for the preview."));
            return;
        }

        var current = Svc.ClientState.TerritoryType;
        var target = new Vector3(location.X, 0, location.Y);
        int? housing = TravelTerritories.IsHousing(zone)
            ? current == zone ? MappingAddressBookUI.GetHousingWard() ?? 0 : 0 : null;
        selection = new(action, zone, mapId, target, ImGui.GetMousePos(), current, fromMap, housing);
        if (action == MapAction.Inspect)
        {
            ResetInspector();
            via.Clear();
            territory = zone;
            map = mapId;
            ward = housing ?? 0;
            point = target;
            floors = [];
            cachedFloors = false;
            status = "";
            name = AddressName(selection);
            Size = new(470, 520);
            SizeCondition = ImGuiCond.FirstUseEver;
            IsOpen = true;
            BringToFront();
        }

        if (zone == current)
        {
            var hits = new List<(long Poly, Vector3 Point)>();
            if (session.Ground.WalkSnapshot(session.Territory.CurrentKey) is { } mesh && mesh.Territory == zone)
                mesh.Locator.Floors(target with { Y = float.MaxValue }, 0, hits);
            CompleteSelection(hits.Where(h => Vector2.DistanceSquared(new(h.Point.X, h.Point.Z), location) < .001f)
                .Select(h => h.Point), cached: false);
            return;
        }

        floorRequest = new();
        var token = floorRequest.Token;
        floorLookup = Task.Run(() =>
        {
            try
            {
                if (session.Ground.RemoteCache(zone, token) is { } cache)
                    return RemoteGround.Floors(cache.Path, cache.Header, cache.SeamTolerance, target, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex) { Svc.Log.Debug(ex, "Unable to inspect cached floors in T{Territory}", zone); }
            return [];
        }, token);
    }

    private void CompleteSelection(IEnumerable<Vector3> elevations, bool cached)
    {
        if (selection is not { } target) return;
        choices = elevations.OrderByDescending(p => p.Y).DistinctBy(p => MathF.Round(p.Y, 1)).ToArray();
        if (choices.Length == 0 && target.FromMap && target.Territory == target.PlayerTerritory &&
            target.Action is MapAction.Travel or MapAction.Preview)
        {
            if (session.Territory.FindMapDestinationFloor(target.Point) is not { } nearby)
            {
                var message = session.Ground.WalkSnapshot(session.Territory.CurrentKey) is null
                    ? L.T("The ground mesh for this map is unavailable.")
                    : L.T("No walkable floor near the clicked point.");
                Svc.Chat.Print($"[MTR] {message}");
                CancelSelection();
                return;
            }
            choices = [nearby];
        }
        if (target.Action == MapAction.Inspect)
        {
            floors = choices;
            cachedFloors = cached && floors.Length > 0;
            if (floors.Length > 0) point = floors[0];
            CancelSelection();
        }
        else if (target.Action == MapAction.Save && choices.Length == 0)
        {
            Svc.Chat.Print(L.T("[MTR] Saving an address needs a ground height. Open this zone and build its ground mesh first."));
            CancelSelection();
        }
        else if (choices.Length > 1 || target.Ward is < 1 or > 30)
        {
            chosenWard = target.Ward ?? 0;
            openPicker = true;
        }
        else
            ApplyShortcut(target, choices.Length == 0 ? target.Point : choices[0], target.Ward);
    }

    private static string AddressName(MapSelection target) =>
        $"{TravelTerritories.TerritoryName(target.Territory)} {DestinationTable.Location(target.Map, new(target.Point.X, target.Point.Z))}";

    private void ApplyShortcut(MapSelection target, Vector3 location, int? housingWard)
    {
        var resolveHeight = choices.Length == 0;
        CancelSelection();
        if (target.Action is MapAction.Travel or MapAction.Preview && Busy)
        {
            Svc.Chat.Print(L.T("[MTR] Navigation is busy. Stop the current route or wait for the preview."));
            return;
        }
        switch (target.Action)
        {
            case MapAction.Travel:
                Run(travel.TravelAsync(target.Territory, location, housingWard, flag: resolveHeight));
                break;
            case MapAction.Preview:
                EnablePreview();
                Run(travel.PreviewAsync(target.Territory, location, planner: true, flag: resolveHeight, ward: housingWard));
                break;
            case MapAction.Save:
                SaveAddress(AddressName(target), target.Territory, location, housingWard);
                Svc.Chat.Print(L.T("[MTR] Saved to address book."));
                break;
        }
    }

    private void CancelSelection()
    {
        floorRequest?.Cancel();
        floorRequest?.Dispose();
        floorRequest = null;
        floorLookup = null;
        selection = null;
        choices = [];
        openPicker = false;
    }

    internal void DrawSelection()
    {
        if (selection is { Action: not MapAction.Inspect } target &&
            (target.PlayerTerritory != Svc.ClientState.TerritoryType || target.FromMap && target.Map != visibleMap ||
             escapePressed))
            CancelSelection();
        if (floorLookup is { IsCompleted: true } lookup)
        {
            floorLookup = null;
            floorRequest?.Dispose();
            floorRequest = null;
            if (lookup.IsCompletedSuccessfully) CompleteSelection(lookup.Result, cached: true);
            else CancelSelection();
        }
        if (!openPicker && !pickerVisible) return;

        const string popup = "##MtrMapElevation";
        using var theme = WorldTravelTheme.Push();
        using var font = UiFonts.PushText();
        ImGui.SetNextWindowPos(ImGui.GetMainViewport().WorkPos);
        ImGui.SetNextWindowSize(Vector2.One);
        ImGui.Begin("##MtrMapPopupHost", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs |
            ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing);
        try
        {
            if (openPicker && selection is { } pending)
            {
                shownSelection = pending;
                ImGui.OpenPopup(popup);
                var viewport = ImGui.GetMainViewport();
                var limit = Vector2.Min(viewport.WorkSize, new(UiWidgets.Px(240), UiWidgets.Px(230)));
                var available = viewport.WorkPos + viewport.WorkSize - pending.Anchor;
                var height = MathF.Min(limit.Y, ImGui.GetFrameHeightWithSpacing() *
                    (Math.Max(1, choices.Length) + (pending.Ward is < 1 or > 30 ? 4 : 2)));
                var pivot = new Vector2(available.X < limit.X ? 1 : 0, available.Y < height ? 1 : 0);
                var anchor = pending.Anchor + (Vector2.One - pivot * 2) * UiWidgets.Px(8);
                ImGui.SetNextWindowPos(anchor, ImGuiCond.Appearing, pivot);
                ImGui.SetNextWindowSizeConstraints(new Vector2(MathF.Min(limit.X, UiWidgets.Px(150)), 0), limit);
            }
            openPicker = false;
            pickerVisible = ImGui.IsPopupOpen(popup);
            if (!pickerVisible)
            {
                if (ReferenceEquals(selection, shownSelection)) CancelSelection();
                shownSelection = null;
                return;
            }
            if (!ImGui.BeginPopup(popup)) return;
            try
            {
                if (selection is { } picked && ReferenceEquals(picked, shownSelection)) DrawChoices(picked);
                else ImGui.CloseCurrentPopup();
            }
            finally { ImGui.EndPopup(); }
        }
        finally { ImGui.End(); }
    }

    private void DrawChoices(MapSelection target)
    {
        ImGui.TextUnformatted(ActionLabel(target.Action));
        if (target.Ward is < 1 or > 30)
        {
            ImGui.SetNextItemWidth(UiWidgets.Px(96));
            ImGui.InputInt(L.T("Ward"), ref chosenWard);
            ImGui.TextDisabled(L.T("Ward 1–30"));
        }
        ImGui.Separator();
        int? housingWard = target.Ward.HasValue ? chosenWard : null;
        using var disabled = ImRaii.Disabled(housingWard is < 1 or > 30);
        for (int i = 0; i < choices.Length; i++)
        {
            var floor = choices[i];
            if (!ImGui.Selectable($"{L.T("Elevation")} {floor.Y:F1}##floor{i}")) continue;
            ImGui.CloseCurrentPopup();
            ApplyShortcut(target, floor, housingWard);
            return;
        }
        if (choices.Length == 0 && ImGui.Selectable(L.T("Resolve elevation on arrival")))
        {
            ImGui.CloseCurrentPopup();
            ApplyShortcut(target, target.Point, housingWard);
        }
    }
}
