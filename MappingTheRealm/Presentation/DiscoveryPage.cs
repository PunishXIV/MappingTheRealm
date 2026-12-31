using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using PlayerState = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState;

namespace MappingTheRealm.Navigation;

internal sealed partial class DiscoveryPage(TravelHost travel, DiscoveryKind kind)
{
    private Task<DiscoveryZone[]>? catalog;
    private uint? expansionFilter;
    private string currentSearch = "";
    private CurrentRow[]? currents;
    private sealed record CurrentRow(DiscoveryZone Zone, DiscoveryDestination Entry, string Location, string Search)
    {
        internal bool? Collected;
    }
    private Task<bool>? trip;
    private DiscoveryDestination? visiting;
    private bool incompleteOnly = kind == DiscoveryKind.Sightseeing;
    private bool currentZoneOnly;

    internal unsafe void Draw()
    {
        var data = catalog ??= Task.Run(() => DiscoveryCatalog.Read(Svc.Data.GameData, kind));
        if (!data.IsCompletedSuccessfully)
        {
            ImGui.TextWrapped(L.Message(data.Exception?.GetBaseException().Message) ?? L.T("Loading destinations…"));
            return;
        }
        var player = Svc.Objects.LocalPlayer;
        var state = PlayerState.Instance();
        var territory = (uint)Svc.ClientState.TerritoryType;
        bool? Completed(DiscoveryDestination entry) => player == null || state == null ? null : kind switch
        {
            DiscoveryKind.AetherCurrent => state->IsAetherCurrentUnlocked(entry.Id),
            _ => state->IsAdventureComplete(entry.Id & 0xFFFF),
        };

        if (trip is { IsFaulted: true })
            ImGui.TextWrapped(L.Message(trip.Exception!.GetBaseException().Message));
        else if (batchStatus is { } status && trip is { IsCanceled: false }) ImGui.TextWrapped(L.Message(status));
        else if (trip is { IsCompletedSuccessfully: true, Result: true } && visiting is { } vista)
            ImGui.TextWrapped(Completed(vista) == true
                ? L.F($"{vista.Name} is in your sightseeing log. Performed {vista.Emote}.")
                : L.F($"Performed {vista.Emote} at {vista.Name}. Log credit unconfirmed. Check the time and weather."));
        else if (trip is { IsCompletedSuccessfully: true })
            ImGui.TextWrapped(trip.Result ? L.T("Arrived.") : L.T("Reached a nearby point. Use Map to mark the destination and continue on foot."));
        else if (trip is { IsCanceled: true }) ImGui.TextDisabled(L.T("Travel cancelled."));

        UiWidgets.SwitchLabel(kind == DiscoveryKind.AetherCurrent ? L.T("Uncollected only") : L.T("Unfinished only"), ref incompleteOnly);
        ImGui.SameLine();
        UiWidgets.SwitchLabel(L.T("Current zone"), ref currentZoneOnly);
        if (kind == DiscoveryKind.Sightseeing)
        {
            ImGui.SameLine();
            UiWidgets.SwitchLabel(L.T("Open now"), ref openOnly);
            ImGui.SameLine();
            UiWidgets.SwitchLabel(L.T("Time or weather limited"), ref restrictedOnly);
        }

        var busy = travel.IsPathing || trip is { IsCompleted: false } || player == null;
        if (kind == DiscoveryKind.Sightseeing)
        {
            DrawSightseeing(data.Result, territory, Completed, busy, player != null);
            return;
        }
        DrawCurrents(data.Result, territory, Completed, busy, player?.Position);
    }

    private void DrawCurrents(DiscoveryZone[] zones, uint territory, Func<DiscoveryDestination, bool?> completed,
        bool busy, Vector3? position)
    {
        currents ??= zones.SelectMany(zone => zone.Destinations.Select(entry =>
        {
            var location = MapLocation(entry);
            return new CurrentRow(zone, entry, location, $"{zone.ExpansionName} {zone.Name} T{zone.Territory} {location}");
        })).ToArray();
        foreach (var row in currents) row.Collected = completed(row.Entry);
        var nearest = position is { } origin ? currents.Where(row => row.Zone.Territory == territory && row.Collected == false)
            .MinBy(row => Vector3.DistanceSquared(origin, row.Entry.Position)) : null;
        ImGui.SameLine();
        using (ImRaii.Disabled(busy || nearest == null))
            if (ImGui.Button(L.T("Travel to nearest uncollected")) && nearest != null) StartTrip(nearest.Entry);

        DestinationTable.ExpansionFilter(zones.Select(z => (z.Expansion, z.ExpansionName)), ref expansionFilter);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##currentSearch", L.T("Zone, territory ID or coordinates"), ref currentSearch, 128);
        bool Matches(CurrentRow row) => (!currentZoneOnly || row.Zone.Territory == territory) &&
            (expansionFilter == null || expansionFilter == row.Zone.Expansion) &&
            (!incompleteOnly || row.Collected != true) && row.Search.Contains(currentSearch, StringComparison.CurrentCultureIgnoreCase);
        int shown = currents.Count(Matches);
        ImGui.TextUnformatted(L.F($"{shown} shown     {currents.Count(row => row.Collected == true)}/{currents.Length} collected overall"));
        if (shown == 0)
        {
            ImGui.TextDisabled(L.T("No aether currents match these filters."));
            return;
        }
        var unit = ImGui.GetFontSize();
        using var table = ImRaii.Table("##currents", 6, DestinationTable.Flags, new Vector2(0, -1));
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn(L.T("Zone"), ImGuiTableColumnFlags.WidthStretch, 1.4f);
        ImGui.TableSetupColumn(L.T("Expansion"), ImGuiTableColumnFlags.WidthStretch, 1);
        ImGui.TableSetupColumn(L.T("Location"), ImGuiTableColumnFlags.WidthFixed, unit * 8);
        ImGui.TableSetupColumn(L.T("Distance"), ImGuiTableColumnFlags.WidthFixed, unit * 5);
        ImGui.TableSetupColumn(L.T("Status"), ImGuiTableColumnFlags.WidthFixed, unit * 3.6f);
        ImGui.TableSetupColumn(L.T("Actions"), ImGuiTableColumnFlags.WidthFixed, unit * 7);
        ImGui.TableHeadersRow();
        int rowIndex = 0;
        foreach (var group in currents.GroupBy(row => row.Zone))
        {
            var collected = group.Count(row => row.Collected == true);
            foreach (var row in group)
            {
                rowIndex++;
                if (!Matches(row)) continue;
                using var id = ImRaii.PushId(rowIndex);
                ImGui.TableNextRow();
                if (ImGui.TableNextColumn())
                {
                    ImGui.TextWrapped(row.Zone.Name);
                    ImGui.TextDisabled(L.F($"T{row.Zone.Territory}   {collected}/{row.Zone.Destinations.Length} collected"));
                }
                if (ImGui.TableNextColumn()) ImGui.TextWrapped(row.Zone.ExpansionName);
                if (ImGui.TableNextColumn()) ImGui.TextUnformatted(row.Location);
                if (ImGui.TableNextColumn())
                {
                    if (row.Zone.Territory == territory && position is { } here)
                        ImGui.TextUnformatted($"{Vector3.Distance(here, row.Entry.Position):F0} y");
                    else ImGui.TextDisabled("—");
                }
                if (ImGui.TableNextColumn())
                {
                    DestinationTable.StatusIcon(row.Collected, L.T("Collected"), L.T("Uncollected"));
                }
                if (ImGui.TableNextColumn()) DrawActions(row.Entry, busy, position.HasValue, inline: true);
            }
        }
    }

    private void DrawActions(DiscoveryDestination entry, bool busy, bool loggedIn, bool inline)
    {
        var visit = kind == DiscoveryKind.Sightseeing;
        using (ImRaii.Disabled(busy))
            if (ImGui.SmallButton(visit ? L.T("Visit") : L.T("Travel"))) StartTrip(entry);
        if (visit && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(L.F($"Travel to the vista, dismount and perform {entry.Emote}.\nDoes not wait for time or weather."));
        if (inline) ImGui.SameLine();
        using (ImRaii.Disabled(!loggedIn || entry.Map == 0))
            if (ImGui.SmallButton(L.T("Map"))) DestinationTable.ShowOnMap(entry.Territory, entry.Map, new(entry.Position.X, entry.Position.Z));
    }

    private void StartTrip(DiscoveryDestination target)
    {
        batchStatus = null;
        visiting = kind == DiscoveryKind.Sightseeing ? target : null;
        trip = travel.TravelToDiscoveryFromUiAsync(target, performEmote: visiting != null);
    }

    private static string FormatTime(ushort time) => $"{time / 100:D2}:{time % 100:D2}";

    private static string MapLocation(DiscoveryDestination entry) =>
        DestinationTable.Location(entry.Map, new(entry.Position.X, entry.Position.Z));
}
