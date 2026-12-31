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
        var settings = WorldTravelConfig.Settings;
        var active = config.Profiles.GetValueOrDefault(settings.ActiveProfile);
        var edited = active != null && !settings.Matches(active);
        var label = active == null ? L.T("Current settings") : edited ? $"{settings.ActiveProfile} *" : settings.ActiveProfile;
        var widest = ImGui.CalcTextSize(label).X;
        foreach (var name in config.Profiles.Keys) widest = MathF.Max(widest, ImGui.CalcTextSize(name).X);
        var width = UiWidgets.ComboWidth(widest);
        var back = card.HeaderControl(width, ImGui.GetFrameHeight() / Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
        ImGui.SetNextItemWidth(width);
        using (ImRaii.Disabled(config.Profiles.Count == 0))
        using (var combo = ImRaii.Combo("##profile",label))
            if (combo)
                foreach (var (name, profile) in config.Profiles)
                    if (ImGui.Selectable(name,active != null && name == settings.ActiveProfile))
                    {
                        settings.LoadProfile(name, profile);
                        WorldTravelConfig.NotifyModified();
                        CancelPreviews();
                    }
        if (edited && ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Changed since this profile was loaded. Select it again to restore the saved values."));
        ImGui.SetCursorScreenPos(back);
        if (showHint) UiWidgets.Note(L.T("Save your current travel settings under a name. Selecting a profile replaces this character's travel settings with the saved values."));
        var key = profileName.Trim();
        var save = L.T("Save current settings");
        var buttons = ImGui.CalcTextSize(save).X + ImGui.GetStyle().FramePadding.X * 2;
        if (active != null) buttons += ImGui.CalcTextSize(L.T("Delete")).X + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(MathF.Max(UiWidgets.Px(100), ImGui.GetContentRegionAvail().X - buttons - ImGui.GetStyle().ItemSpacing.X));
        ImGui.InputTextWithHint("##saveprofile",L.T("New profile name"),ref profileName,48);
        ImGui.SameLine();
        using (ImRaii.Disabled(key.Length == 0 || service.ProfileNameTaken(key)))
            if (ImGui.Button(save))
            {
                config.Profiles = new(config.Profiles) { [key] = settings.ToProfile() };
                settings.ActiveProfile = key;
                profileName = "";
                SavePreferences();
                WorldTravelConfig.NotifyModified();
            }
        if (active != null)
        {
            ImGui.SameLine();
            if (UiWidgets.Button(L.T("Delete"), ButtonKind.Danger))
            {
                var copy = new Dictionary<string,MovementOptions>(config.Profiles);
                copy.Remove(settings.ActiveProfile);
                settings.ActiveProfile = "Current settings";
                config.Profiles = copy;
                SavePreferences();
                WorldTravelConfig.NotifyModified();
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
                _message = L.F($"Comparing routes... {L.T(name)}");
                try
                {
                    var steps = await service.PreviewFromUiAsync(territory,point,source.Token,name);
                    source.Token.ThrowIfCancellationRequested();
                    if (flag && steps.Length > 0) steps[^1] = steps[^1] with { ResolveDestinationHeight = true };
                    alternatives.Add((name,steps,steps.Length == 0 ? L.T("No route") : null));
                }
                catch (Exception ex) when (!source.IsCancellationRequested)
                {
                    alternatives.Add((name,[],L.Message(ex.GetBaseException().Message)));
                }
            }
            _message = L.T("Select a route to preview it and use it for this trip.");
        }
        catch (Exception) when (source.IsCancellationRequested) { }
        finally { if (ReferenceEquals(preview,source)) preview = null; }
    }

    internal void DrawComparison()
    {
        if (preview != null || IsPathing || _goalTerritory == 0 || _goalWard != null || TravelTerritories.IsHousing(_goalTerritory)) return;
        if (ImGui.SmallButton(L.T("Compare routes"))) { _ = Compare(_goalTerritory,_goalPosition,previewFlag); return; }
        if (alternatives.Count == 0) return;
        using var table = ImRaii.Table("##compare",4,ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp);
        if (!table) return;
        foreach (var label in new[]{"Strategy","Estimated time","Estimated gil","Legs"}) ImGui.TableSetupColumn(L.T(label));
        ImGui.TableHeadersRow();
        foreach (var (name,steps,error) in alternatives)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            using (ImRaii.Disabled(error != null))
                if (ImGui.Selectable(L.T(name),chosen == name))
                {
                    chosen = name;
                    _steps = steps;
                    PreviewSelectedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    _message = L.F($"{L.T(name)} selected for this trip.");
                }
            ImGui.TableNextColumn();
            if (error != null) { ImGui.TextWrapped(error); continue; }
            ImGui.TextUnformatted($"{steps.Sum(s=>s.Cost):F0} s");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{steps.Sum(s=>(decimal)s.GilCost):N0}");
            ImGui.TableNextColumn(); ImGui.TextUnformatted($"{steps.Length}");
        }
    }
}
