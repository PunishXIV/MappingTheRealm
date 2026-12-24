using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using MappingTheRealm.Navigation.TravelUI;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GameMap = FFXIVClientStructs.FFXIV.Client.Game.UI.Map;

namespace MappingTheRealm.Navigation;

internal sealed class QuestGuideButton(GuidedTravel guide, WorldTravelUI travel)
{
    private const uint QuestLinkNode = 53;
    private static readonly uint[] MapLabelRows = [467, 670, 4039, 7018, 16932];
    private HashSet<string>? mapLabels;
    private GuideDestination[] choices = [];
    private uint selectedQuest;
    private bool openPicker, manualOnly;

    internal void CancelPending() => choices = [];

    internal unsafe void Draw()
    {
        if (!TryReadButtons(out var link))
        {
            CancelPending();
            return;
        }
        if (choices.Length != 0 && AgentQuestJournal.Instance()->SelectedQuestId != selectedQuest)
            CancelPending();

        var viewport = ImGuiHelpers.MainViewport;
        var scale = link->Transform.M11;
        var width = link->Width * scale;
        var height = link->Height * link->Transform.M22;
        var position = viewport.Pos + new Vector2(link->ScreenX + width + 3f, link->ScreenY);
        if (!(width > 0 && height > 0) || position.X + width > viewport.Pos.X + viewport.Size.X)
            return;

        ImGui.SetNextWindowPos(position, ImGuiCond.Always);
        ImGui.SetNextWindowSize(new Vector2(width, height), ImGuiCond.Always);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        var window = ImGui.Begin("##MtrQuestGuide", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoMove |
            ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoFocusOnAppearing |
            ImGuiWindowFlags.NoScrollbar);
        try
        {
            if (!window) return;
            ImGui.PushFont(UiBuilder.IconFont);
            var clicked = ImGui.Button(FontAwesomeIcon.Route.ToIconString(), new Vector2(width, height));
            ImGui.PopFont();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("Choose automatic travel or manual guidance for this quest.");
            if (clicked)
                ResolveSelected();
            DrawChoices(position + new Vector2(0, height + 2));
        }
        finally { ImGui.End(); }
    }

    internal unsafe void GuideSelected()
    {
        if (TryReadButtons(out _)) ResolveSelected(guideOnly: true);
    }

    private unsafe bool TryReadButtons(out AtkResNode* link)
    {
        link = null;
        if (!AddonHelper.TryGetAddonByName("JournalDetail", out AddonJournalDetail* addon) ||
            !AddonHelper.IsAddonReady(&addon->AtkUnitBase) ||
            AgentQuestJournal.Instance() == null || AgentQuestJournal.Instance()->SelectedQuestType is not (1 or 2))
            return false;
        var map = addon->AcceptMapButton;
        var linkButton = addon->GetComponentButtonById(QuestLinkNode);
        if (map == null || map->OwnerNode == null || !map->OwnerNode->AtkResNode.IsVisible() ||
            !map->IsEnabled || map->ButtonTextNode == null || linkButton == null || linkButton->OwnerNode == null)
            return false;
        link = &linkButton->OwnerNode->AtkResNode;
        if (!link->IsVisible()) return false;

        var labels = mapLabels ??= MapLabelRows.Select(id => Svc.Data.GetExcelSheet<Addon>().GetRowOrDefault(id)?.Text.ExtractText())
            .OfType<string>().Where(label => label.Length != 0).ToHashSet(StringComparer.Ordinal);
        return labels.Contains(map->ButtonTextNode->NodeText.ToString());
    }

    private unsafe void ResolveSelected(bool guideOnly = false)
    {
        choices = [];
        var journal = AgentQuestJournal.Instance();
        var map = GameMap.Instance();
        if (journal == null || map == null || journal->SelectedQuestId == 0) return;
        var quest = journal->SelectedQuestId & 0xFFFF;
        if (quest == 0) return;
        var leve = journal->SelectedQuestType == 2;
        var levels = Svc.Data.GetExcelSheet<Level>();
        var result = new List<GuideDestination>();
        foreach (ref var info in leve ? map->LevequestMarkers : map->QuestMarkers)
            ReadMarkers(ref info);
        if (leve && result.Count == 0) ReadMarkers(ref map->ActiveLevequestMarker);

        if (guideOnly && result.Count == 1) guide.Start(result[0]);
        else if (result.Count != 0)
        {
            selectedQuest = journal->SelectedQuestId;
            choices = result.ToArray();
            manualOnly = guideOnly;
            openPicker = true;
        }
        else Svc.Chat.Print("MappingTheRealm could not find a current objective marker for this quest.");

        void ReadMarkers(ref MarkerInfo info)
        {
            if (info.ObjectiveId == 0 || (info.ObjectiveId & 0xFFFF) != quest) return;
            foreach (var marker in info.MarkerData)
            {
                uint territory = marker.TerritoryTypeId;
                var mapId = marker.MapId;
                var point = marker.Position;
                var radius = marker.Radius;
                if (marker.LevelId != 0 && levels.GetRowOrDefault(marker.LevelId) is { } level && level.Territory.RowId != 0)
                {
                    territory = level.Territory.RowId;
                    if (level.Map.RowId != 0) mapId = level.Map.RowId;
                    point = new(level.X, level.Y, level.Z);
                    if (radius > 0 && level.Radius > 0) radius = level.Radius;
                }
                if (territory == 0 || !float.IsFinite(point.LengthSquared())) continue;
                var target = new GuideDestination(territory, mapId, point, radius);
                if (!result.Contains(target)) result.Add(target);
            }
        }
    }

    private void DrawChoices(Vector2 anchor)
    {
        const string popup = "##MtrQuestObjectives";
        if (openPicker && choices.Length != 0) ImGui.OpenPopup(popup);
        openPicker = false;
        if (!ImGui.IsPopupOpen(popup)) { choices = []; return; }
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(12, 8) * ImGuiHelpers.GlobalScale);
        ImGui.SetNextWindowPos(anchor, ImGuiCond.Appearing);
        if (!ImGui.BeginPopup(popup)) return;
        try
        {
            if (choices.Length == 0) { ImGui.CloseCurrentPopup(); return; }
            if (manualOnly) { DrawObjectives(true); return; }
            using (ImRaii.Disabled(travel.IsPathing || travel.PreviewPending))
                DrawAction("Go to", false);
            DrawAction("Guide", true);
        }
        finally { ImGui.EndPopup(); }
    }

    private void DrawAction(string label, bool manual)
    {
        if (choices.Length == 1)
        {
            if (ImGui.MenuItem(label)) Start(choices[0], manual);
        }
        else if (ImGui.BeginMenu(label))
        {
            try { DrawObjectives(manual); }
            finally { ImGui.EndMenu(); }
        }
    }

    private void DrawObjectives(bool manual)
    {
        for (var i = 0; i < choices.Length; i++)
        {
            var entry = choices[i];
            if (ImGui.MenuItem($"{TerritoryLabels.Name(entry.Territory)}   {entry.Position:F1}##{i}"))
            {
                Start(entry, manual);
                return;
            }
        }
    }

    private void Start(GuideDestination entry, bool manual)
    {
        if (manual) guide.Start(entry);
        else
        {
            guide.Stop();
            _ = travel.GoToObjectiveAsync(entry);
        }
    }
}
