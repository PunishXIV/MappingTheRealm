using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal sealed partial class ZonePage
{
    private readonly HashSet<uint> setupSelection = [];
    private string setupSearch = "";

    internal void DrawSetupGeneration() => DrawZonePicker(true);

    private void BuildZones()
    {
        var height = ImGui.GetFrameHeight() + UiWidgets.Px(8);
        using (var picker = ImRaii.Child("##zonePicker", new Vector2(0, -height - ImGui.GetStyle().ItemSpacing.Y)))
            if (picker) DrawZonePicker(false);
        using (ImRaii.Disabled(!SetupBatch().Any()))
            if (UiWidgets.Button(L.T("Add to queue"), ButtonKind.Primary, 0, height) && QueueSetupGeneration())
                Svc.PluginInterface.SavePluginConfig(session.Travel.Shared);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(L.T("Builds flight, ground and enabled jumps or fishing. Housing wards require a live visit."));
    }

    private void DrawZonePicker(bool setup)
    {
        EnsureInventory();
        if (catalog!.IsFaulted)
        {
            ImGui.TextWrapped(L.Message(catalog.Exception!.GetBaseException().Message));
            if (ImGui.Button(L.T("Retry"))) catalog = null;
            return;
        }
        if (!catalog.IsCompletedSuccessfully)
        {
            ImGui.TextDisabled(L.T("Reading local territory and cache data..."));
            return;
        }

        if (setup) DrawSetupPreset(ZonePreset.Visit, "Build as I travel", "Each zone builds on your first visit. Nothing is built in advance.");
        DrawSetupPreset(ZonePreset.Overworld, "Overworld (recommended)", "Cities and field zones. Everything else builds on your first visit.");
        DrawSetupPreset(ZonePreset.Duties, "Overworld and duties", "Leaves out quest battles and other duties set in copies of field zones. They take longest and are rarely visited twice.");
        ImGui.Spacing();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##setupSearch", L.T("Name, ID or layout"), ref setupSearch, 100);
        var matches = catalog.Result.Where(a => a.Category != ZoneCategory.Unused &&
            a.Search.Contains(setupSearch, StringComparison.OrdinalIgnoreCase)).ToArray();
        var batch = SetupBatch().ToArray();
        var count = batch.Length;
        ImGui.TextUnformatted(string.Format(L.T("{0} layouts selected"), count));
        if (setupSelection.Count > 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(L.T("Clear selection"))) setupSelection.Clear();
        }
        if (count > 0 && !session.MeshFolderIsActive)
            ImGui.TextWrapped(L.T("Selected layouts will queue once the new mesh folder is active."));
        var activeFolder = session.MeshFolderIsActive;
        var ground = session.Ground;
        var waiting = activeFolder && ground.QueuedZones > 0 ? ground.WaitingTerritories.ToHashSet() : null;
        DrawBuildEstimate("New builds", activeFolder ? batch.Where(a => a.Id != ground.BackgroundTerritory && waiting?.Contains(a.Id) != true) : batch,
            activeFolder && inventory is { IsCompletedSuccessfully: true } ? inventory.Result.BuildCache : null);
        var built = activeFolder && inventory is { IsCompletedSuccessfully: true } ? inventory.Result.Files : null;
        var jumps = NavigationPreferences.Current.Ground.AllowJumps;
        if (matches.Length == 0) ImGui.TextDisabled(L.T("No matching zones"));
        foreach (var categoryGroup in matches.GroupBy(a => a.Category).OrderBy(g => g.Key))
        {
            using var categoryScope = ImRaii.PushId((int)categoryGroup.Key);
            if (!DrawSetupGroup(L.T(ZoneCategories.Name(categoryGroup.Key)), categoryGroup)) continue;
            foreach (var expansionGroup in categoryGroup.GroupBy(a => a.ExpansionId).OrderBy(g => g.Key))
            {
                using var expansionScope = ImRaii.PushId((int)expansionGroup.Key);
                if (!DrawSetupGroup(expansionGroup.First().Expansion, expansionGroup)) continue;
                foreach (var kindGroup in expansionGroup.GroupBy(a => a.Kind).OrderBy(g => g.Key))
                {
                    if (!DrawSetupGroup(L.T(kindGroup.Key), kindGroup)) continue;
                    foreach (var area in kindGroup.OrderBy(a => a.Name).ThenBy(a => a.Id))
                    {
                        using var areaScope = ImRaii.PushId((int)area.Id);
                        var enabled = CanPrebuildInSetup(area);
                        var selected = enabled && setupSelection.Contains(area.Id);
                        using (ImRaii.Disabled(!enabled))
                            if (UiWidgets.SwitchLabel($"{area.Name} (T{area.Id})", ref selected))
                            {
                                if (selected) setupSelection.Add(area.Id);
                                else setupSelection.Remove(area.Id);
                            }
                        if (built != null && built.TryGetValue(area.Key, out var cached) && cached.Ground > 0 && (!jumps || cached.Jumps > 0))
                        {
                            ImGui.SameLine();
                            DestinationTable.StatusIcon(true, L.T("Cached"), inline: true);
                        }
                        if (!enabled)
                        {
                            ImGui.SameLine();
                            ImGui.TextDisabled(L.T(area.LiveOnly ? "Live visit required" : "Ground mesh disabled"));
                        }
                    }
                    ImGui.TreePop();
                }
                ImGui.TreePop();
            }
            ImGui.TreePop();
        }
    }

    private void DrawSetupPreset(ZonePreset preset, string label, string note)
    {
        var zones = catalog!.Result.Where(a => ZoneCategories.InPreset(preset, a.Category, a.Build.Kind) && CanPrebuildInSetup(a))
            .Select(a => a.Id).ToHashSet();
        if (ImGui.RadioButton(L.T(label), setupSelection.SetEquals(zones)))
        {
            setupSelection.Clear();
            setupSelection.UnionWith(zones);
        }
        using var indent = ImRaii.PushIndent();
        using var color = ImRaii.PushColor(ImGuiCol.Text, ImGui.GetColorU32(ImGuiCol.TextDisabled));
        ImGui.TextWrapped(L.T(note));
    }

    private bool DrawSetupGroup(string label, IEnumerable<Area> areas)
    {
        using var id = ImRaii.PushId(label);
        var available = areas.Where(CanPrebuildInSetup).Select(a => a.Id).ToArray();
        int selected = available.Count(setupSelection.Contains);
        var all = available.Length > 0 && selected == available.Length;
        using (ImRaii.Disabled(available.Length == 0))
            if (UiWidgets.Switch("##all", ref all))
            {
                if (all) setupSelection.UnionWith(available);
                else setupSelection.ExceptWith(available);
            }
        ImGui.SameLine();
        return ImGui.TreeNodeEx($"{label} ({selected}/{available.Length})###group",
            setupSearch.Length == 0 ? ImGuiTreeNodeFlags.None : ImGuiTreeNodeFlags.DefaultOpen);
    }

    private static bool CanPrebuildInSetup(Area area) =>
        !area.LiveOnly && NavigationPreferences.Current.GroundMeshWanted(area.Id);

    private static IEnumerable<Area> QueueableAreas(IEnumerable<Area> areas) =>
        areas.Where(a => !a.LiveOnly)
            .DistinctBy(a => (a.BuildKey, a.SupportsFlight));

    private IEnumerable<Area> SetupBatch() => catalog is { IsCompletedSuccessfully: true }
        ? QueueableAreas(catalog.Result.Where(a => setupSelection.Contains(a.Id) && CanPrebuildInSetup(a))) : [];

    internal bool QueueSetupGeneration()
    {
        var batch = SetupBatch().Select(a => a.Id).ToList();
        setupSelection.Clear();
        if (batch.Count == 0) return false;
        if (session.MeshFolderIsActive)
        {
            session.Ground.QueuePrebuild(batch);
            return false;
        }
        session.Travel.Shared.SetupPrebuild = batch;
        return true;
    }
}
