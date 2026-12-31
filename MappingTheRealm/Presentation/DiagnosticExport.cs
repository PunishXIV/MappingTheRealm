using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Navigation.Settings;

namespace MappingTheRealm.Navigation;

internal sealed class DiagnosticExport(NavigationSession session, FileDialogManager dialogs)
{
    private Task<bool>? saving;
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    internal void Draw()
    {
        var title = L.T("Report.Export");
        using (ImRaii.Disabled(saving is { IsCompleted: false }))
            if (ImGui.SmallButton(title))
            {
                var report = Capture();
                dialogs.SaveFileDialog(title, ".json", $"MTR-{DateTime.UtcNow:yyyyMMdd-HHmmss}", ".json",
                    (ok, path) =>
                    {
                        if (ok) saving = Save(path, report);
                    });
            }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Report.Privacy"));
        if (saving is { IsCompleted: true })
        {
            ImGui.SameLine();
            ImGui.TextWrapped(L.T(saving.Result ? "Report.Saved" : "Report.Error"));
        }
    }

    private static async Task<bool> Save(string path, object report)
    {
        try
        {
            if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) path += ".json";
            await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true);
            await JsonSerializer.SerializeAsync(file, report, Options);
            return true;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Unable to save MTR diagnostics");
            return false;
        }
    }

    private object Capture()
    {
        var prefs = NavigationPreferences.Current;
        var travel = WorldTravelConfig.Settings;
        var territory = Svc.ClientState.TerritoryType;
        var nav = session.Territory;
        var work = nav.Work;
        var mesh = session.Ground;
        var progress = mesh.Progress;
        var cursor = session.Follower.Cursor;
        var fish = mesh.FishingProgress;
        return new
        {
            Schema = 1, CapturedUtc = DateTime.UtcNow,
            Plugin = typeof(Plugin).Assembly.GetName().Version?.ToString(), Game = GameBindings.GameVersion,
            Territory = territory, Map = Svc.ClientState.MapId,
            Settings = new
            {
                prefs.AutoLoad, prefs.AutoBuild, GroundEnabled = prefs.GroundMeshWanted(territory),
                prefs.Ground.AllowJumps, prefs.Ground.AutomaticDropLimit, prefs.Ground.MaxDrop, prefs.Ground.WorkerCount,
                BuildSpeed = prefs.Ground.Speed.ToString(), prefs.Ground.JumpWorkerCount,
                prefs.Ground.AutoBuildFishing, prefs.Ground.DisableLimits, prefs.Flight.Randomness,
                prefs.Movement.Style, prefs.Movement.CancelOnInput, prefs.Movement.StopOnStall,
                prefs.Movement.MinimumSpeed, prefs.Movement.StallTimeoutMs, prefs.Movement.RetryOnStall,
                travel.UseFlight, travel.UseMount, travel.UseSprint, travel.MinRunDistance, travel.MinMountDistance,
                travel.UseAetherytes, travel.UseAethernet, travel.MinimumTeleportDistance, travel.UseWarps, travel.UseChocoboPorter
            },
            Generation = new
            {
                Flight = nav.LoadState.ToString(), nav.LoadTaskProgress, Ground = mesh.GenerationState.ToString(),
                Phase = progress.Phase.ToString(), progress.Seconds, progress.WalkReadySeconds,
                progress.Total, progress.Meshed, progress.Done, progress.Cached, progress.Polygons,
                mesh.QueuedZones, mesh.BackgroundTerritory, session.Generation.Active,
                RebuildSeconds = session.Generation.Seconds,
                Fishing = fish is { } f ? new { f.Done, f.Total, f.Finished, f.Seconds } : null
            },
            Movement = new
            {
                work.Running, work.Waiting, work.LastMilliseconds, session.Movement.TaskInProgress,
                session.Follower.MovementAllowed, cursor.Index, Remaining = cursor.Count, cursor.RebuildPending,
                Mounted = Svc.Condition[ConditionFlag.Mounted], Flying = Svc.Condition[ConditionFlag.InFlight],
                Swimming = Svc.Condition[ConditionFlag.Swimming], Diving = Svc.Condition[ConditionFlag.Diving]
            },
            Route = session.Travel.LatestReport?.Diagnostics()
        };
    }
}
