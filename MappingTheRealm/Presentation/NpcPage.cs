using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.GameInterop;

namespace MappingTheRealm.Navigation;

internal sealed class NpcPage(NavigationSession session)
{
    private Task<ILookup<uint, NpcPlacement>>? load;
    private Task? travel;
    private NpcPlacement? selected;
    private NpcPlacement[] rows = [];
    private string search = "";
    private (uint Id, string Label)[]? zones;
    private string zoneSearch = "";
    private uint? pickedZone;
    private uint? filterZone;
    private readonly Dictionary<NpcPlacement, string> liveNames = [];
    private long nextNames;

    private int page;
    private const int PageSize = 60;

    private string Name(NpcPlacement npc) => liveNames.GetValueOrDefault(npc, npc.Name);

    private void ReadLiveNames(IEnumerable<NpcPlacement> placements)
    {
        nextNames = Environment.TickCount64 + 2000;
        var loaded = Svc.Objects.Where(o => o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc)
            .ToLookup(o => o.BaseId);
        foreach (var npc in placements)
        {
            var actor = loaded[npc.Id].MinBy(o => Vector3.DistanceSquared(o.Position, npc.Position));
            if (actor != null && Vector3.DistanceSquared(actor.Position, npc.Position) < 100 &&
                actor.Name.TextValue is { Length: > 0 } name) liveNames[npc] = name;
        }
    }

    internal void Draw()
    {
        load ??= session.Travel.ReadNpcsAsync();
        if (!load.IsCompletedSuccessfully)
        {
            ImGui.TextWrapped(L.Message(load.Exception?.GetBaseException().Message) ?? L.T("Reading NPC placements and quest links..."));
            if (load.IsCompleted && ImGui.Button(L.T("Retry"))) load = null;
            return;
        }
        zones ??= load.Result.Select(g => (Id: g.Key, Label: $"{TravelTerritories.TerritoryName(g.Key)} (T{g.Key})"))
            .OrderBy(z => z.Label).ToArray();
        uint current = Svc.ClientState.TerritoryType;
        if (pickedZone == current) pickedZone = null;
        var currentLabel = $"{L.T("Current zone")} · {TravelTerritories.TerritoryName(current)} (T{current})";
        var widest = ImGui.CalcTextSize(currentLabel).X;
        foreach (var z in zones) widest = MathF.Max(widest, ImGui.CalcTextSize(z.Label).X);
        UiWidgets.FitComboWidth(widest);
        using (var combo = ImRaii.Combo("##npcZone", pickedZone is { } territory
            ? $"{TravelTerritories.TerritoryName(territory)} (T{territory})" : currentLabel))
        {
            if (combo)
            {
                if (ImGui.IsWindowAppearing()) { zoneSearch = ""; ImGui.SetKeyboardFocusHere(); }
                ImGui.SetNextItemWidth(-1);
                ImGui.InputTextWithHint("##zoneSearch", L.T("Zone name or territory ID"), ref zoneSearch, 100);
                if (ImGui.Selectable(currentLabel, pickedZone == null)) pickedZone = null;
                foreach (var z in zones)
                    if (z.Id != current && z.Label.Contains(zoneSearch, StringComparison.OrdinalIgnoreCase) &&
                        ImGui.Selectable(z.Label, pickedZone == z.Id)) pickedZone = z.Id;
            }
        }
        uint zone = pickedZone ?? current;
        ImGui.SetNextItemWidth(-1);
        bool changed = ImGui.InputTextWithHint("##npcFilter", L.T("NPC name, ID or quest"), ref search, 100);
        if (changed || filterZone != zone)
        {
            page = 0;
            selected = null;
        }
        bool refresh = zone == current && Environment.TickCount64 >= nextNames;
        if (filterZone != zone || refresh)
        {
            liveNames.Clear();
            if (zone == current) ReadLiveNames(load.Result[zone]);
        }
        if (changed || filterZone != zone || refresh && search.Length != 0)
        {
            filterZone = zone;
            var query = search.Trim();
            bool Match(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
            rows = load.Result[zone].Where(n => query.Length == 0 || Match(Name(n)) || Match(n.Id.ToString()) ||
                n.Quests.Any(q => Match(q.Name) || Match(q.Id.ToString()))).ToArray();
            page = Math.Min(page, Math.Max(0, (rows.Length - 1) / PageSize));
            if (selected != null && !rows.Contains(selected)) selected = null;
        }
        if (rows.Length == 0)
        {
            ImGui.TextDisabled(load.Result.Contains(zone) ? L.T("No matching NPCs.") : L.T("No NPC placements indexed for this zone."));
            return;
        }
        using (ImRaii.Disabled(page == 0)) if (ImGui.SmallButton(L.T("Previous"))) page--;
        ImGui.SameLine();
        using (ImRaii.Disabled((page+1)*PageSize >= rows.Length)) if (ImGui.SmallButton(L.T("Next"))) page++;
        ImGui.SameLine();
        ImGui.TextDisabled(L.F($"{rows.Length} placements   Page {page+1} of {Math.Max(1,(rows.Length+PageSize-1)/PageSize)}"));
        if (travel?.Exception is { } failure) ImGui.TextWrapped(L.Message(failure.GetBaseException().Message));
        using (var table = ImRaii.Table("##npcResults", 3, DestinationTable.Flags,
            new Vector2(0, selected == null ? -1 : Math.Max(135, ImGui.GetContentRegionAvail().Y * .48f))))
        {
            if (table)
            {
                ImGui.TableSetupScrollFreeze(0, 1);
                ImGui.TableSetupColumn(L.T("NPC name"), ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize()*6);
                ImGui.TableSetupColumn(L.T("Map"), ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize()*8);
                ImGui.TableHeadersRow();
                for (int i = page*PageSize; i < Math.Min(rows.Length, (page+1)*PageSize); i++)
                {
                    var n = rows[i];
                    using var id = ImRaii.PushId(i);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    if (ImGui.Selectable(Name(n), selected == n,
                        ImGuiSelectableFlags.SpanAllColumns)) selected = n;
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(n.Id.ToString());
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(DestinationTable.Location(n.Map, new(n.Position.X, n.Position.Z)));
                }
            }
        }
        if (selected is { } npc) Details(npc);
    }

    private unsafe void Details(NpcPlacement npc)
    {
        ImGui.Separator();
        var position = npc.Position;
        ImGui.TextWrapped($"{Name(npc)} · {npc.Id} · T{npc.Territory}   X {position.X:F2}   Y {position.Y:F2}   Z {position.Z:F2}");
        var live = Svc.ClientState.TerritoryType == npc.Territory ? Svc.Objects
            .Where(o => o.BaseId == npc.Id && Vector3.DistanceSquared(o.Position, position) < 100)
            .MinBy(o => (o.IsTargetable ? 0 : 1, Vector3.DistanceSquared(o.Position, position))) : null;
        int range = live?.IsTargetable == true ? ClientStructsRuntime.IsObjectInInteractRange(live.GameObjectId) : -1;
        ImGui.TextColored(DestinationTable.StatusColor(live?.IsTargetable), live == null ? L.T("No loaded match within 10 yalms of this placement") :
            !live.IsTargetable ? L.T("Loaded but untargetable") : range > 0 ? L.T("Targetable · In interaction range") :
            range == 0 ? L.T("Targetable · Out of interaction range") : L.T("Targetable · Range unknown"));
        using (ImRaii.Disabled(travel is { IsCompleted: false } || session.Travel.IsPathing || live?.IsTargetable == false))
            if (ImGui.Button(L.T("Approach NPC"))) travel = session.Travel.VisitNpcAsync(npc);
        ImGui.SameLine();
        using (ImRaii.Disabled(npc.Map == 0))
            if (ImGui.Button(L.T("Map"))) DestinationTable.ShowOnMap(npc.Territory,npc.Map,new(position.X,position.Z));
        ImGui.SameLine();
        if (ImGui.Button(L.T("Copy ID"))) ImGui.SetClipboardText(npc.Id.ToString());
        ImGui.TextWrapped(L.T("Quest links describe possible appearances. Only the live game confirms targetability."));
        var manager = QuestManager.Instance();
        if (npc.Quests.Length == 0) ImGui.TextDisabled(L.T("No indexed quest links."));
        foreach (var q in npc.Quests)
        {
            bool accepted = manager != null && manager->IsQuestAccepted(q.Id);
            var state = accepted ? L.F($"Active · sequence {QuestManager.GetQuestSequence(q.Id)}") :
                QuestManager.IsQuestComplete(q.Id) ? L.T("Completed") : L.T("Not active");
            ImGui.TextWrapped($"{q.Name} ({q.Id}) · {state}");
            if (q.SpawnSequences.Length != 0) ImGui.TextDisabled(L.F($"Visible actor sequences   {string.Join(", ", q.SpawnSequences)}"));
            foreach (var pre in q.Previous)
            {
                var name = Svc.Data.GetExcelSheet<Quest>().GetRowOrDefault(pre)?.Name.ExtractText();
                ImGui.TextColored(DestinationTable.StatusColor(QuestManager.IsQuestComplete(pre)), L.F($"  Previous quest   {name} ({pre})"));
            }
        }
    }
}
