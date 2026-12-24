using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal sealed class UnlockPage(NavigationSession session)
{
    private Task<TransportStop[]>? data;
    private Task? trip;
    private static readonly string[] Kinds = ["All types", "Aetheryte", "Shard", "Porter", "Flight", "Passage"];
    private string search = "", kind = "All types";
    private bool locked, local;

    internal void Draw()
    {
        data ??= session.Travel.Transport;
        if (!data.IsCompletedSuccessfully)
        {
            ImGui.TextWrapped(data.Exception?.GetBaseException().Message ?? "Loading transport...");
            if (data.IsCompleted && ImGui.Button(L.T("Retry"))) data = null;
            return;
        }
        UiWidgets.SwitchLabel("Locked only", ref locked);
        ImGui.SameLine();
        UiWidgets.SwitchLabel(L.T("Current zone"), ref local);
        UiWidgets.FitCombo(Kinds);
        using (var combo = ImRaii.Combo("##kind",kind))
            if (combo)
                foreach (var option in Kinds)
                    if (ImGui.Selectable(option, option == kind)) kind = option;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##find","Transport, territory or zone",ref search,100);
        ImGui.TextDisabled("Passages show quest and level requirements. Travel stops at the destination for you to interact.");
        if (trip?.Exception is { } e) ImGui.TextWrapped(e.GetBaseException().Message);
        using var table = ImRaii.Table("##unlockStatus",6,DestinationTable.Flags,new Vector2(0,-1));
        if (!table) return;
        var unit = ImGui.GetFontSize();
        ImGui.TableSetupScrollFreeze(0,1);
        ImGui.TableSetupColumn(L.T("Status"), ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoHide, unit * 3.6f);
        ImGui.TableSetupColumn(L.T("Type"), ImGuiTableColumnFlags.WidthFixed, unit * 5.4f);
        ImGui.TableSetupColumn(L.T("Destination"), ImGuiTableColumnFlags.WidthStretch, 1.25f);
        ImGui.TableSetupColumn(L.T("Zone"), ImGuiTableColumnFlags.WidthStretch, 1);
        ImGui.TableSetupColumn("Requirement", ImGuiTableColumnFlags.WidthStretch, 1.25f);
        ImGui.TableSetupColumn(L.T("Actions"), ImGuiTableColumnFlags.WidthFixed, unit * 4.7f);
        ImGui.TableHeadersRow();
        int i = 0;
        foreach (var row in data.Result)
        {
            i++;
            if (local && row.Territory != Svc.ClientState.TerritoryType || kind != "All types" && row.Kind != kind ||
                !$"{row.Name} {row.Zone} T{row.Territory}".Contains(search,StringComparison.OrdinalIgnoreCase)) continue;
            var ready = row.Unlocked();
            if (locked && ready != false) continue;
            using var id = ImRaii.PushId(i);
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (row.Kind == "Passage") DestinationTable.StatusIcon(ready, "Requirements met", "Requirements unmet");
            else DestinationTable.StatusIcon(ready, "Unlocked", "Locked");
            ImGui.TableNextColumn(); ImGui.TextUnformatted(row.Kind);
            ImGui.TableNextColumn(); ImGui.TextWrapped(row.Name);
            ImGui.TableNextColumn(); ImGui.TextWrapped(row.Zone);
            ImGui.TableNextColumn();
            if (row.Level != 0) ImGui.TextUnformatted($"Level {row.Level}");
            if (row.Quests.Length == 0) ImGui.TextWrapped(row.Kind switch
            {
                "Flight" => "Aether currents", "Porter" => "Speak to porter", _ => row.TargetOnly ? "Special destination" : "Attune"
            });
            if (row.Quests.Length > 1) ImGui.TextDisabled(row.All ? "All quests" : "Any quest");
            foreach (var q in row.Quests)
            {
                using var qid = ImRaii.PushId((int)q);
                var quest = Svc.Data.GetExcelSheet<Quest>().GetRowOrDefault(q);
                ImGui.TextWrapped(quest?.Name.ExtractText() ?? $"Quest {q}");
                if (ready == false && quest?.IssuerLocation.ValueNullable is { } level && level.Territory.RowId != 0)
                {
                    using var disabled = ImRaii.Disabled(Busy);
                    if (ImGui.SmallButton(L.T("Quest start"))) trip = session.Travel.TravelFromUiAsync(level.Territory.RowId, new(level.X,level.Y,level.Z),null);
                }
            }
            ImGui.TableNextColumn();
            using (ImRaii.Disabled(Busy || row.TargetOnly))
                if (ImGui.SmallButton(row.Position == null ? "To zone" : "Travel")) trip = session.Travel.TravelFromUiAsync(row.Territory,row.Position,null);
            var mapId = Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(row.Territory)?.Map.RowId ?? 0;
            if (row.Position is { } pos && mapId != 0 && ImGui.SmallButton(L.T("Map")))
                DestinationTable.ShowOnMap(row.Territory,mapId,new(pos.X,pos.Z));
        }
    }

    private bool Busy => trip is { IsCompleted: false } || session.Travel.IsPathing || Svc.Objects.LocalPlayer == null;
}
