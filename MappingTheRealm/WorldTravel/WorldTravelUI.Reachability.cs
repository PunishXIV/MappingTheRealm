using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation.TravelUI;

internal sealed partial class WorldTravelUI
{
    private uint _reachTerritory;
    private bool _reachOnlyBlocked = true;
    private bool _reachCollecting;
    private bool _reachEditing;
    private CancellationTokenSource? _reachCollectionCancellation;
    private int _reachDone;
    private int _reachTotal;
    private string _reachSearch = string.Empty;
    private string _reachError = string.Empty;

    internal void DrawReachability()
    {
        EnsureDataLoaded();
        if (_navigator is null)
        {
            if (_loadingData) ImGui.TextDisabled(L.T("Loading travel data..."));
            else if (ImGui.Button(L.T("Retry loading travel data"))) _ = LoadDataAsync();
            if (_dataError.Length > 0) ImGui.TextWrapped(L.Message(_dataError));
            return;
        }

        var current = Svc.ClientState.TerritoryType;
        if (_reachTerritory == 0) _reachTerritory = current;
        var data = _navigator.WalkReachability;
        var provider = _navigator.MovementProviders.OfType<WalkProvider>().First();
        var anchors = provider.WorldAnchors.GetValueOrDefault(_reachTerritory) ?? [];
        var blocked = data.BlockedPairs(_reachTerritory);
        var anchorKeys = anchors.Select(node => (node.Type, node.MetadataId)).ToHashSet();
        var unmatched = blocked.Where(pair => !anchorKeys.Contains((pair.FromType, pair.FromId)) ||
            !anchorKeys.Contains((pair.ToType, pair.ToId))).ToArray();

        ImGui.TextDisabled(L.F($"{data.CollectedCount} territories collected"));
        ImGui.Text(L.F($"T{_reachTerritory}: {data.BlockedCount(_reachTerritory)} blocked pairs, ") +
            L.F($"{data.DistanceCount(_reachTerritory)} measured distances"));
        ImGui.TextDisabled(L.F($"{_navigator.Graph.BlockedWalkEdgeCount(_reachTerritory)} graph walk edges marked unreachable; ") +
            L.F($"{unmatched.Length} stored pairs have no matching anchors"));
        if (_reachError.Length > 0) ImGui.TextWrapped(_reachError);
        using (ImRaii.Disabled(_reachCollecting || _reachEditing || _reachTerritory != current || !manager.IsCurrentMeshReady))
            if (ImGui.Button(data.IsCollected(current) ? L.T("Re-collect current territory") : L.T("Collect current territory")))
                _ = CollectReachabilityAsync();
        if (_reachCollecting)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(L.F($"Collecting {_reachDone}/{_reachTotal} pairs..."));
            ImGui.SameLine();
            if (ImGui.Button(L.T("Cancel collection"))) _reachCollectionCancellation?.Cancel();
        }
        ImGui.SameLine();
        if (ImGui.Button(L.T("Current territory"))) _reachTerritory = current;

        using (var table = ImRaii.Table("##ReachabilityTerritories", 5,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerH,
            new Vector2(0, 170)))
        {
            if (table)
            {
                ImGui.TableSetupColumn(L.T("Territory"));
                ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed, 55);
                ImGui.TableSetupColumn(L.T("Collected"), ImGuiTableColumnFlags.WidthFixed, 70);
                ImGui.TableSetupColumn(L.T("Blocked"), ImGuiTableColumnFlags.WidthFixed, 65);
                ImGui.TableSetupColumn(L.T("Distances"), ImGuiTableColumnFlags.WidthFixed, 75);
                ImGui.TableHeadersRow();
                foreach (var territory in provider.WorldAnchors.Keys.Where(id => id != 0).OrderBy(id => id))
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    if (ImGui.Selectable($"{TravelTerritories.TerritoryName(territory)}##reach{territory}", territory == _reachTerritory,
                        ImGuiSelectableFlags.SpanAllColumns)) _reachTerritory = territory;
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(territory.ToString());
                    ImGui.TableNextColumn(); DestinationTable.StatusIcon(data.IsCollected(territory), L.T("Collected"), L.T("Not collected"));
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(data.BlockedCount(territory).ToString());
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(data.DistanceCount(territory).ToString());
                }
            }
        }

        ImGui.Separator();
        UiWidgets.SwitchLabel(L.T("Only blocked pairs"), ref _reachOnlyBlocked);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(160);
        ImGui.InputText(L.T("Filter IDs"), ref _reachSearch, 64);
        var sources = anchors.Where(node => node.Type == NodeType.PopRange).ToArray();
        var destinations = anchors.Where(node => node.Type != NodeType.PopRange).ToArray();
        var shown = 0;
        using (var table = ImRaii.Table("##ReachabilityPairs", 5,
            ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY | ImGuiTableFlags.BordersInnerH,
            new Vector2(0, ImGui.GetContentRegionAvail().Y - 30)))
        {
            if (table)
            {
                ImGui.TableSetupColumn(L.T("From"));
                ImGui.TableSetupColumn(L.T("To"));
                ImGui.TableSetupColumn(L.T("Status"), ImGuiTableColumnFlags.WidthFixed, 85);
                ImGui.TableSetupColumn(L.T("Straight"), ImGuiTableColumnFlags.WidthFixed, 65);
                ImGui.TableSetupColumn(L.T("Measured"), ImGuiTableColumnFlags.WidthFixed, 75);
                ImGui.TableHeadersRow();
                foreach (var from in sources)
                foreach (var to in destinations)
                {
                    var isBlocked = !data.IsReachable(_reachTerritory, from, to);
                    if (_reachOnlyBlocked && !isBlocked) continue;
                    if (_reachSearch.Length > 0 && !from.MetadataId.ToString().Contains(_reachSearch, StringComparison.OrdinalIgnoreCase) &&
                        !to.MetadataId.ToString().Contains(_reachSearch, StringComparison.OrdinalIgnoreCase)) continue;
                    if (++shown > 500) continue;
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn(); ImGui.TextUnformatted($"{from.Type} {from.MetadataId}");
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(from.Position.ToString());
                    ImGui.TableNextColumn(); ImGui.TextUnformatted($"{to.Type} {to.MetadataId}");
                    if (ImGui.IsItemHovered()) ImGui.SetTooltip(to.Position.ToString());
                    ImGui.TableNextColumn();
                    if (!data.IsCollected(_reachTerritory))
                        DestinationTable.StatusIcon(null, "", "", L.T("Assumed reachable. No measurements collected."));
                    else
                        using (ImRaii.Disabled(_reachCollecting || _reachEditing))
                            if (DestinationTable.StatusIcon(!isBlocked, L.T("Reachable. Click to block."), L.T("Blocked. Click to allow."),
                                buttonId: $"reachPair{shown}"))
                                _ = FlipReachabilityAsync(_reachTerritory, from, to);
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(Vector3.Distance(from.Position, to.Position).ToString("F0"));
                    ImGui.TableNextColumn(); ImGui.TextDisabled(data.GetDistance(_reachTerritory, from, to)?.ToString("F0") ?? "-");
                }
            }
        }
        if (shown > 500) ImGui.TextDisabled(L.F($"Showing 500 of {shown} matching pairs. Filter IDs to narrow the list."));
        if (unmatched.Length > 0)
        {
            if (ImGui.CollapsingHeader(L.F($"{unmatched.Length} stored pairs without matching anchors")))
                foreach (var pair in unmatched.Take(100))
                    ImGui.TextDisabled($"{pair.FromType} {pair.FromId} -> {pair.ToType} {pair.ToId}");
        }
    }

    private async Task CollectReachabilityAsync()
    {
        _reachCollecting = true;
        _reachDone = _reachTotal = 0;
        _reachError = string.Empty;
        using var cancellation = _reachCollectionCancellation = new CancellationTokenSource();
        try { await service.CollectWalkReachabilityAsync(manager, (done, total) => { _reachDone = done; _reachTotal = total; }, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { _reachError = L.T("Collection stopped; existing data was kept."); }
        catch (Exception exception) { _reachError = exception.Message; Svc.Log.Error(exception, "Walk reachability collection failed"); }
        finally { _reachCollectionCancellation = null; _reachCollecting = false; }
    }

    private async Task FlipReachabilityAsync(uint territory, TerritoryNode from, TerritoryNode to)
    {
        _reachEditing = true;
        _reachError = string.Empty;
        try { await service.FlipWalkReachabilityAsync(territory, from, to); }
        catch (Exception exception) { _reachError = exception.Message; Svc.Log.Error(exception, "Walk reachability edit failed"); }
        finally { _reachEditing = false; }
    }
}
