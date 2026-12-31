using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace MappingTheRealm.Navigation;

internal sealed class ExplorationPage(NavigationSession session)
{
    private uint? expansion;
    private string search = "";
    private bool incomplete, local;
    private Task? trip;
    private readonly Dictionary<uint, byte[]> missing = [];
    private long refresh;
    private uint selected;

    internal void Draw()
    {
        var task = session.Exploration;
        if (!task.IsCompletedSuccessfully || Svc.Objects.LocalPlayer == null)
        {
            ImGui.TextWrapped(L.Message(task.Exception?.GetBaseException().Message) ?? L.T("Waiting for map data and character..."));
            return;
        }
        var zones = task.Result;
        if (Environment.TickCount64 >= refresh)
        {
            missing.Clear();
            foreach (var zone in zones) missing[zone.MapId] = zone.Missing();
            refresh = Environment.TickCount64 + 1000;
        }
        if (missing.Count == 0) return;
        UiWidgets.SwitchLabel(L.T("Incomplete only"), ref incomplete);
        ImGui.SameLine();
        UiWidgets.SwitchLabel(L.T("Current zone"), ref local);
        ImGui.SameLine();
        if (UiWidgets.SwitchLabel(L.T("Undiscovered areas on game map"), ref NavigationPreferences.Current.Display.ShowExploration))
            NavigationPreferences.Current.NotifyModified();
        DestinationTable.ExpansionFilter(zones.Select(z => (z.Expansion, z.ExpansionName)), ref expansion);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##zone", L.T("Zone or territory ID"), ref search, 100);
        if (trip?.Exception is { } e) ImGui.TextWrapped(L.Message(e.GetBaseException().Message));
        else if (trip is { IsCompletedSuccessfully: true }) ImGui.TextUnformatted(L.T("Discovery confirmed."));
        else if (trip is { IsCanceled: true }) ImGui.TextDisabled(L.T("Exploration stopped."));
        else if (trip is { IsCompleted: false }) ImGui.TextDisabled(L.T("Exploring..."));
        var busy = session.Travel.IsPathing || trip is { IsCompleted: false };
        var total = zones.Sum(z => z.Regions.Length);
        ImGui.TextDisabled(L.F($"{total - missing.Values.Sum(a => a.Length)} / {total} field regions discovered. Select a zone to see individual regions."));
        using var table = ImRaii.Table("##explore", 5, DestinationTable.Flags, new Vector2(0,-1));
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0,1);
        foreach (var s in new[]{"Zone", "Expansion", "Discovered", "Remaining", "Actions"}) ImGui.TableSetupColumn(L.T(s));
        ImGui.TableHeadersRow();
        foreach (var zone in zones)
        {
            var ids = missing[zone.MapId];
            if (incomplete && ids.Length == 0 || local && Svc.ClientState.TerritoryType != zone.Territory ||
                expansion != null && expansion != zone.Expansion ||
                !$"{zone.Name} T{zone.Territory}".Contains(search, StringComparison.OrdinalIgnoreCase)) continue;
            using var id = ImRaii.PushId((int)zone.MapId);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (ImGui.Selectable(zone.Name, zone.MapId == selected)) selected = selected == zone.MapId ? 0 : zone.MapId;
            ImGui.TableNextColumn(); ImGui.TextWrapped(zone.ExpansionName);
            ImGui.TableNextColumn();
            var n = zone.Regions.Length;
            DestinationTable.StatusIcon(ids.Length == 0, L.T("Fully explored"), L.T("Regions remaining"), inline: true);
            ImGui.SameLine();
            UiWidgets.Progress((n-ids.Length)/(float)n, $"{n-ids.Length} / {n}");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{ids.Length}");
            ImGui.TableNextColumn();
            var pending = zone.Regions.Where(r => ids.Contains(r.Id)).ToArray();
            using (ImRaii.Disabled(busy || pending.Length == 0))
                if (ImGui.SmallButton(L.T("Explore"))) trip = session.Travel.ExploreAsync(zone);
            ImGui.SameLine();
            Map(zone, pending.FirstOrDefault() ?? zone.Regions[0]);
            if (selected != zone.MapId) continue;
            foreach (var region in pending)
            {
                using var rid = ImRaii.PushId(region.Id);
                ImGui.TableNextRow();
                ImGui.TableNextColumn(); ImGui.TextDisabled(L.F($"    Region {region.Id}"));
                ImGui.TableNextColumn();
                if (region.Boxes.FirstOrDefault() is { } box)
                    ImGui.TextUnformatted(DestinationTable.Location(zone.MapId, new(box.Center.X, box.Center.Z)));
                ImGui.TableNextColumn(); ImGui.TableNextColumn(); ImGui.TableNextColumn();
                using (ImRaii.Disabled(busy || region.Boxes.Length == 0))
                    if (ImGui.SmallButton(L.T("Travel"))) trip = session.Travel.ExploreAsync(zone, region.Id);
                ImGui.SameLine();
                Map(zone, region);
            }
        }
    }

    private static void Map(ExploreZone zone, ExploreRegion region)
    {
        using var disabled = ImRaii.Disabled(region.Boxes.Length == 0);
        if (ImGui.SmallButton(L.T("Map")) && region.Boxes.FirstOrDefault() is { } box)
            DestinationTable.ShowOnMap(zone.Territory, zone.MapId, new(box.Center.X,box.Center.Z));
    }
}
