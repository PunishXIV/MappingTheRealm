using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Ipc;
using MappingTheRealm.Navigation.Settings;

namespace MappingTheRealm.Navigation.TravelUI;

internal sealed partial class WorldTravelUI
{
    private string profileName = "";
    private readonly List<(string Name, CoreTravelStep[] Steps, string? Error)> alternatives = [];
    private string? chosen;
    private bool previewFlag;

    private void SavePreferences() => Svc.PluginInterface.SavePluginConfig(service.Shared);

    private void DrawProfiles(UiWidgets.Card card, bool showHint)
    {
        var config = service.Shared;
        var widest = 0f;
        foreach (var name in service.ProfileNames) widest = MathF.Max(widest, ImGui.CalcTextSize(name).X);
        var width = UiWidgets.ComboWidth(widest);
        var back = card.HeaderControl(width, ImGui.GetFrameHeight() / Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        ImGui.SetNextItemWidth(width);
        using (var combo = ImRaii.Combo("##profile",config.ActiveProfile))
            if (combo)
                foreach (var name in service.ProfileNames)
                    if (ImGui.Selectable(name,name == config.ActiveProfile))
                    {
                        config.ActiveProfile = name;
                        SavePreferences();
                        CancelPreviews();
                    }
        ImGui.SetCursorScreenPos(back);
        if (showHint) UiWidgets.Note(L.T("Save your current travel settings under a name. Select Current settings to use the controls below."));
        var key = profileName.Trim();
        var save = "Save current settings";
        var buttons = ImGui.CalcTextSize(save).X + ImGui.GetStyle().FramePadding.X * 2;
        var owned = config.Profiles.ContainsKey(config.ActiveProfile);
        if (owned) buttons += ImGui.CalcTextSize("Delete").X + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(MathF.Max(UiWidgets.Px(100), ImGui.GetContentRegionAvail().X - buttons - ImGui.GetStyle().ItemSpacing.X));
        ImGui.InputTextWithHint("##saveprofile","New profile name",ref profileName,48);
        ImGui.SameLine();
        using (ImRaii.Disabled(key.Length == 0 || service.ProfileNameTaken(key)))
            if (ImGui.Button(save))
            {
                var s = WorldTravelConfig.Settings;
                config.Profiles = new(config.Profiles)
                {
                    [key] = new MovementOptions
                    {
                        UseMount = s.UseMount, UseFlight = s.UseFlight, UseSprint = s.UseSprint, UseAethernet = s.UseAethernet,
                        UseAetherytes = s.UseAetherytes, UseWarps = s.UseWarps, UseChocoboPorter = s.UseChocoboPorter,
                        MinMountDistance = s.MinMountDistance, MinRunDistance = s.MinRunDistance, MountId = s.MountId,
                        UseMountRoulette = s.UseMountRoulette, MinimumGilReserve = s.MinimumGilReserve,
                        ExcludedAetheryteIds = s.ExcludedAetheryteIds.ToArray(),
                        MinimumPaidTravelSavingsSeconds = s.UsePaidTravelSavingsThreshold ? s.MinimumPaidTravelSavingsSeconds : 0
                    }
                };
                profileName = "";
                SavePreferences();
            }
        if (owned)
        {
            ImGui.SameLine();
            if (UiWidgets.Button("Delete", ButtonKind.Danger))
            {
                var copy = new Dictionary<string,MovementOptions>(config.Profiles);
                copy.Remove(config.ActiveProfile);
                config.ActiveProfile = "Current settings";
                config.Profiles = copy;
                SavePreferences();
                CancelPreviews();
            }
        }
    }

    private async Task Compare(uint territory, Vector3? point, bool flag)
    {
        using var source = preview = CancellationTokenSource.CreateLinkedTokenSource(databaseLifetime.Token);
        alternatives.Clear();
        chosen = null;
        try
        {
            foreach (var name in new[]{"Fastest","Cheapest","Balanced","Without teleport"})
            {
                _message = $"Comparing routes... {name}";
                try
                {
                    var steps = await service.PreviewFromUiAsync(territory,point,source.Token,name);
                    source.Token.ThrowIfCancellationRequested();
                    if (flag && steps.Length > 0) steps[^1] = steps[^1] with { ResolveDestinationHeight = true };
                    alternatives.Add((name,steps,steps.Length == 0 ? "No route" : null));
                }
                catch (Exception ex) when (!source.IsCancellationRequested)
                {
                    alternatives.Add((name,[],ex.GetBaseException().Message));
                }
            }
            _message = "Select a route to preview it and use it for this trip.";
        }
        catch (Exception) when (source.IsCancellationRequested) { }
        finally { if (ReferenceEquals(preview,source)) preview = null; }
    }

    internal void DrawComparison()
    {
        if (preview != null || IsPathing || _goalTerritory == 0 || _goalWard != null || TravelTerritories.IsHousing(_goalTerritory)) return;
        if (ImGui.SmallButton("Compare routes")) { _ = Compare(_goalTerritory,_goalPosition,previewFlag); return; }
        if (alternatives.Count == 0) return;
        using var table = ImRaii.Table("##compare",4,ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!table) return;
        foreach (var label in new[]{"Strategy","Estimated time","Estimated gil","Legs"}) ImGui.TableSetupColumn(label);
        ImGui.TableHeadersRow();
        foreach (var (name,steps,error) in alternatives)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (ImRaii.Disabled(error != null))
                if (ImGui.Selectable(name,chosen == name))
                {
                    chosen = name;
                    _steps = steps;
                    PreviewSelectedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    _message = $"{name} selected for this trip.";
                }
            ImGui.TableNextColumn();
            if (error != null) { ImGui.TextWrapped(error); continue; }
            ImGui.TextUnformatted($"{steps.Sum(s=>s.Cost):F0} s");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{steps.Sum(s=>(decimal)s.GilCost):N0}");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{steps.Length}");
        }
    }
}
