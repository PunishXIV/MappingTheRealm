using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.Navigation.NavVolume;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal sealed partial class ZonePage(NavigationSession session, Action inspectGround, Action inspectFlight, FishingMapWindow fishingMap) : IDisposable
{
    private sealed record Files(string? Ground, string? Flight, BuildState GroundState, BuildState FlightState);
    private sealed record Sizes(string Ground, string Jumps, string Flight, string? Fishing, string? States);
    private Files? files;
    private object? flightOwner, groundOwner;
    private CancellationTokenSource? reading;
    private Task<Sizes>? sizes;
    private Task<string>? validation;
    private Task<int>? fishingBuild;
    private string? notice;
    private string name = "";
    private uint territory;

    public void Dispose()
    {
        catalogLifetime.Cancel();
        catalogLifetime.Dispose();
        StopReading();
    }

    private void StopReading()
    {
        reading?.Cancel();
        reading?.Dispose();
        reading = null;
    }

    private static void StatesRow(string size)
    {
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(L.T("Saved states"));
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Tiles saved for other states of this zone, such as open or closed doors, so they load without rebuilding."));
        ImGui.TableNextColumn();
        ImGui.TextDisabled("-");
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(size);
        ImGui.TableNextColumn();
    }

    private static string Size(string? file, string? extra = null)
    {
        if (file == null) return "-";
        try
        {
            long length = new FileInfo(file).Length;
            if (extra != null && File.Exists(extra)) length += new FileInfo(extra).Length;
            return $"{length / 1048576d:N2} MB";
        }
        catch (FileNotFoundException) { return L.T("Missing"); }
        catch (Exception) { return L.T("Unavailable"); }
    }

    private void Refresh(Files next)
    {
        StopReading();
        files = next;
        validation = null;
        reading = new();
        sizes = Task.Run(() =>
        {
            var fishing = next.Ground + "fishing";
            string?[] states = [next.Ground + "variants", next.Flight == null ? null : FlightVariants.FileFor(next.Flight)];
            states = states.Where(File.Exists).ToArray();
            return new Sizes(Size(next.Ground, next.Ground + "tiles"),
                Size(next.Ground == null ? null : next.Ground + "jumps", next.Ground + "waves"),
                Size(next.Flight, Path.ChangeExtension(next.Flight, ".colliders")),
                next.Ground != null && File.Exists(fishing) ? Size(fishing, fishing + "stands") : null,
                states.Length > 0 ? Size(states[0], states.ElementAtOrDefault(1)) : null);
        });
    }

    private static string Validate(GroundArchive? archive, string flight, int version, string? hash, CancellationToken token)
    {
        try
        {
            archive?.Validate(token);
            token.ThrowIfCancellationRequested();
            using var reader = new BinaryReader(GroundTiles.OpenShared(flight));
            var map = TerritoryMap.Deserialize(reader, version);
            token.ThrowIfCancellationRequested();
            TerritoryNavigation.ValidateColliderFile(flight);
            if (map.VolumeHash() != hash) return L.T("Flight data differs from the loaded map.");
            return archive == null ? L.T("Territory cache verified. No active ground archive.") :
                L.F($"Territory and {archive.ExpectedTiles:N0} ground tiles verified.") +
                (archive.WithJumps ? L.T(" Jump dependencies verified.") : L.T(" Jumps disabled."));
        }
        catch (OperationCanceledException) { return L.T("Validation stopped."); }
        catch (Exception error) { return L.F($"Cache validation failed. {error.Message}"); }
    }

    internal bool? SelectQueue;

    internal void Draw()
    {
        DrawQueue();
        using var tabs = ImRaii.TabBar("##zones");
        if (!tabs) return;
        if (Svc.ClientState.IsLoggedIn)
        using (var tab = ImRaii.TabItem(L.T("Current zone"), SelectQueue == false ? ImGuiTabItemFlags.SetSelected : 0))
            if (tab) CurrentZone();
        using (var tab = ImRaii.TabItem(L.T("Build zones")))
            if (tab) BuildZones();
        using (var tab = ImRaii.TabItem(L.T("All zones"), SelectQueue == true ? ImGuiTabItemFlags.SetSelected : 0))
            if (tab) AllZones();
        SelectQueue = null;
    }

    private readonly record struct ComponentStatus(BuildState State, string Text);

    private readonly record struct CurrentStatus(GroundStatistics Stats, MeshProgress Progress, bool Enabled, BuildState State, BuildState FlightState)
    {
        internal bool GroundMiss { get; init; }
        internal bool FlightMiss { get; init; }

        internal MeshWork FlightWork { get; init; }

        private static ComponentStatus Status(BuildState state, bool miss, MeshWork work) => new(state, state switch
        {
            BuildState.Busy => L.T(work.ToString()),
            _ when miss => L.T("Needs build"),
            BuildState.Unavailable => L.T("Not loaded"),
            _ => L.T(state.ToString())
        });

        private static ComponentStatus Disabled => new(BuildState.Unavailable, L.T("Disabled"));
        internal ComponentStatus Ground => !Enabled ? Disabled :
            State != BuildState.Failed && Progress.WalkReadySeconds >= 0 ? new(BuildState.Ready, L.T("Walkable")) : Status(State, GroundMiss, Progress.Work);
        internal ComponentStatus Jumps => !Enabled || !Stats.WithJumps && !NavigationPreferences.Current.Ground.AllowJumps ? Disabled : Status(State, GroundMiss, Progress.Work);
        internal ComponentStatus Flight => Status(FlightState, FlightMiss, FlightWork);
    }

    private CurrentStatus ReadCurrentZone(uint id) => new(session.Ground.Statistics, session.Ground.Progress,
        NavigationPreferences.Current.GroundMeshWanted(id), session.Ground.GenerationState, session.Territory.LoadState)
        {
            GroundMiss = session.Ground.CacheMiss,
            FlightMiss = session.Territory.FlightCacheMiss,
            FlightWork = session.Territory.FlightWork
        };

    private void CurrentZone()
    {
        var nav = session.Territory;
        var ground = session.Ground;
        var generation = session.Generation;
        var id = Svc.ClientState.TerritoryType;
        if (territory != id)
        {
            territory = id;
            name = TravelTerritories.TerritoryName(id);
            notice = null;
            fishingBuild = null;
        }
        if (fishingBuild is { IsCompleted: true } completed)
        {
            notice = completed.IsCompletedSuccessfully ? null : L.Message(completed.Exception?.GetBaseException().Message) ?? L.T("Fishing build stopped.");
            fishingBuild = null;
            files = null;
        }
        var current = ReadCurrentZone(id);
        var (stats, progress, enabled, state, flightState) = current;
        if (files == null || !ReferenceEquals(groundOwner, ground.GenerationId) ||
            !ReferenceEquals(flightOwner, nav.LoadOwner) || files.GroundState != state || files.FlightState != flightState)
        {
            groundOwner = ground.GenerationId;
            flightOwner = nav.LoadOwner;
            Refresh(new(stats.File, nav.FlightFile, state, flightState));
        }

        var bytes = sizes is { IsCompletedSuccessfully: true } ? sizes.Result : null;
        bool active = generation.Active != null;
        bool busy = active || flightState == BuildState.Busy || state == BuildState.Busy;
        bool canCheck = !busy && flightState == BuildState.Ready &&
            (!enabled || ground.HasArchive) && validation is not { IsCompleted: false };

        ImGui.TextUnformatted($"{name}   /   T{id}");
        var loadLabel = L.T("Load or build zone data");
        if (!NavigationPreferences.Current.AutoLoad && nav.CurrentKey.Length == 0)
            ImGui.TextWrapped(L.F($"Automatic loading is off. Select “{loadLabel}” or use /mtr reload."));
        else if (nav.CacheMiss)
            ImGui.TextWrapped(L.F($"Zone data is missing or outdated. Select “{loadLabel}” or use /mtr reload."));
        ImGui.TextDisabled(L.F($"Ground builder {BuilderHash.Version}    Flight format {TerritoryMap.Version}"));
        if (ImGui.CollapsingHeader(L.T("Layout and cache keys")))
        {
            ImGui.TextWrapped(nav.CurrentKey);
            ImGui.TextWrapped(stats.File ?? L.T("No ground archive"));
            ImGui.TextWrapped(nav.FlightFile ?? L.T("No territory archive"));
        }
        ImGui.Spacing();
        using (var table = ImRaii.Table("##components", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
        {
            if (table)
            {
                ImGui.TableSetupColumn(L.T("Component"));
                ImGui.TableSetupColumn(L.T("State"));
                ImGui.TableSetupColumn(L.T("Cache"), ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize() * 6);
                ImGui.TableSetupColumn(L.T("Actions"), ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize() * 11);
                ImGui.TableHeadersRow();
                Row(L.T("Ground"), current.Ground,
                    bytes?.Ground, RebuildScope.Ground, inspectGround, busy || !enabled);
                if (bytes?.States is { } saved) StatesRow(saved);
                Row(L.T("Jumps and drops"), current.Jumps,
                    bytes?.Jumps, RebuildScope.Jumps, inspectGround, busy || !enabled || !stats.WithJumps);
                FishingRow(id, name, bytes?.Fishing, busy);
                Row(flightState == BuildState.Ready && nav.Map?.Volume == null ? L.T("Layout") : L.T("Flight"), current.Flight,
                    bytes?.Flight, RebuildScope.Flight, inspectFlight, busy);
            }
        }
        ImGui.Spacing();
        ImGui.TextUnformatted(L.F($"{progress.Total:N0} tiles    {progress.Polygons:N0} polygons    {stats.Reused:N0} reused    {stats.Rebuilt:N0} rebuilt"));
        ImGui.TextDisabled(L.F($"{stats.TransfersOnly:N0} tiles with new transfers    {stats.Failed:N0} failed    Territory load {nav.LoadSeconds:F2} s"));
        if (stats.WithJumps && stats.Transfers is { } t)
        {
            ImGui.TextUnformatted(L.F($"{t.Jumps:N0} jumps    {t.Drop:N0} drops    {t.Links:N0} links"));
            ImGui.TextDisabled(L.F($"Running {t.Jump:N0}    Walking {t.Walk:N0}    Standing {t.Standing:N0}    Sprint {t.Sprint:N0}"));
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted(L.T("Generation activity"));
        if (generation.Status.Length > 0) ImGui.TextWrapped($"{L.Message(generation.Status)}   {generation.Seconds:F1} s");
        if (nav.LoadTaskProgress >= 0) UiWidgets.Progress(nav.LoadTaskProgress, L.T("Territory and flight"));
        if (enabled)
        {
            ImGui.TextWrapped(L.Message(ground.Status));
            if (state == BuildState.Busy && progress.Total > 0)
            {
                bool walking = progress.WalkReadySeconds >= 0;
                var fraction = walking ? progress.TransferFraction : (float)progress.Meshed / progress.Total;
                var label = progress.Finalizing ? L.T("Finalizing") : !walking ? L.F($"Ground   {progress.Meshed:N0} / {progress.Total:N0}")
                    : L.F($"Transfers   {progress.TransferDone:N0} / {progress.TransferTotal:N0}") + (progress.WaveCompleted.HasValue ? L.T(" polygons") : "");
                UiWidgets.Progress(fraction, label);
            }
            ImGui.TextDisabled(L.F($"{stats.Workers} workers    {progress.Seconds:F1} s elapsed    {progress.Rate:F1} tiles/s"));
        }
        DrawFishingProgress(ground.FishingProgress);
        ImGui.Spacing();
        using (ImRaii.Disabled(busy))
        {
            using (ImRaii.Disabled(!enabled || state == BuildState.Unavailable || flightState != BuildState.Ready))
                if (ImGui.Button(L.T("Refresh changed ground tiles"))) notice = generation.RefreshGround();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L.T("Rescan ground geometry and reuse matching tiles and jump jobs. Flight data stays unchanged."));
            if (ImGui.Button(L.T("Rebuild zone from scratch"))) Start(RebuildScope.All);
            NextButton(loadLabel);
            if (ImGui.Button(loadLabel)) notice = generation.Reload();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L.T("Use matching cached data and build what is missing or outdated, even when automatic building is off."));
        }
        if (active)
        {
            NextButton(L.T("Cancel rebuild"));
            if (ImGui.Button(L.T("Cancel rebuild"))) { generation.Cancel(); notice = null; }
        }
        using (ImRaii.Disabled(!canCheck))
            if (ImGui.Button(L.T("Validate cache")) && nav.Map is { } map && nav.FlightFile is { } path)
            {
                Refresh(files!);
                var token = reading!.Token;
                var archive = ground.Archive;
                var hash = nav.FlightHash;
                validation = Task.Run(() => Validate(archive, path, map.CustomizationVersion, hash, token));
                notice = null;
            }
        ImGui.SameLine();
        if (ImGui.Button(L.T("Open cache folder")))
        {
            try { Process.Start(new ProcessStartInfo(nav.CacheDirectory) { UseShellExecute = true }); }
            catch (Exception error) { notice = error.Message; }
        }
        if (validation != null) ImGui.TextWrapped(validation.IsCompletedSuccessfully ? validation.Result : L.T("Verifying files..."));
        if (notice != null) ImGui.TextWrapped(L.Message(notice));
    }

    private static void DrawFishingProgress(FishingBuildActivity.Snapshot? progress, bool background = false)
    {
        if (progress is not { } fishing) return;
        var stage = background ? $"T{fishing.Territory} · {L.T(fishing.Stage)}" : L.T(fishing.Stage);
        if (fishing.Finished)
        {
            ImGui.TextWrapped($"{stage}   {fishing.Seconds:F2} s");
            return;
        }

        var units = fishing.Total > 0 ? L.F($"   {fishing.Done:N0} / {fishing.Total:N0} tiles") : "";
        var fraction = fishing.Total > 0 ? (float)fishing.Done / fishing.Total : -(float)ImGui.GetTime();
        UiWidgets.Progress(fraction, $"{stage}{units}   {fishing.Seconds:F1} s");
    }

    private void Start(RebuildScope scope)
    {
        string result = session.Generation.Start(scope);
        notice = session.Generation.Active == null ? result : null;
    }

    private void FishingRow(uint id, string name, string? size, bool busy)
    {
        var preview = session.Ground.GetFishingPreview(id);
        var building = fishingBuild is { IsCompleted: false } || preview is { IsCompleted: false };
        var ready = preview is { IsCompletedSuccessfully: true } && preview.Result.Length > 0;
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(L.T("Ground fishing"));
        ImGui.TableNextColumn();
        if (building) ImGui.TextUnformatted(L.T("Building"));
        else DestinationTable.StatusIcon(ready, L.T("Ready"), L.T("No preview"));
        ImGui.TableNextColumn();
        using (ImRaii.Disabled(busy || building || !session.Ground.HasArchive || session.Ground.GenerationState != BuildState.Ready))
            if (ImGui.SmallButton(L.T("Build"))) fishingBuild = session.BuildFishingAsync();
        ImGui.SameLine();
        ImGui.TextUnformatted(size ?? "-");
        ImGui.TableNextColumn();
        if (fishingMap.IsOpen && fishingMap.Territory == id)
        {
            if (ImGui.SmallButton(L.T("Hide map"))) fishingMap.IsOpen = false;
        }
        else
        {
            using (ImRaii.Disabled(!ready))
                if (ImGui.SmallButton(L.T("Show map"))) fishingMap.Open(id, name);
        }
    }

    private void Row(string label, ComponentStatus status, string? size, RebuildScope scope, Action inspect, bool disabled)
    {
        using var id = ImRaii.PushId(label);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(label);
        ImGui.TableNextColumn();
        if (status.State == BuildState.Busy) ImGui.TextUnformatted(status.Text);
        else
        {
            var ready = status.State == BuildState.Ready;
            DestinationTable.StatusIcon(ready, status.Text, status.Text, inline: !ready);
            if (!ready)
            {
                ImGui.SameLine();
                ImGui.TextUnformatted(status.Text);
            }
        }
        ImGui.TableNextColumn();
        ImGui.TextUnformatted(size ?? "...");
        ImGui.TableNextColumn();
        if (ImGui.SmallButton(L.T("Inspect"))) inspect();
        ImGui.SameLine();
        using (ImRaii.Disabled(disabled))
            if (ImGui.SmallButton(L.T("Rebuild"))) Start(scope);
    }
}
