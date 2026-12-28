using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal sealed partial class ZonePage(NavigationSession session, Action inspectGround, Action inspectFlight, FishingMapWindow fishingMap) : IDisposable
{
    private sealed record Files(string? Ground, string? Flight, BuildState GroundState, BuildState FlightState);
    private sealed record Sizes(string Ground, string Jumps, string Flight, string? Fishing);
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

    private static string Size(string? file, string? extra = null, string? variants = null)
    {
        if (file == null) return "-";
        try
        {
            long length = new FileInfo(file).Length;
            if (extra != null && File.Exists(extra)) length += new FileInfo(extra).Length;
            if (variants != null && File.Exists(variants)) length += new FileInfo(variants).Length;
            return $"{length / 1048576d:N2} MB";
        }
        catch (FileNotFoundException) { return "Missing"; }
        catch (Exception) { return "Unavailable"; }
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
            return new Sizes(Size(next.Ground, next.Ground + "tiles", next.Ground + "variants"),
                Size(next.Ground == null ? null : next.Ground + "jumps", next.Ground + "waves"),
                Size(next.Flight, Path.ChangeExtension(next.Flight, ".colliders")),
                next.Ground != null && File.Exists(fishing) ? Size(fishing, fishing + "stands") : null);
        });
    }

    private static string Validate(GroundArchive? archive, string flight, int version, string? hash, CancellationToken token)
    {
        try
        {
            archive?.Validate(token);
            token.ThrowIfCancellationRequested();
            using var reader = new BinaryReader(File.OpenRead(flight));
            var map = TerritoryMap.Deserialize(reader, version);
            token.ThrowIfCancellationRequested();
            TerritoryNavigation.ValidateColliderFile(flight);
            if (map.VolumeHash() != hash) return "Flight data differs from the loaded map.";
            return archive == null ? "Territory cache verified. No active ground archive." :
                $"Territory and {archive.ExpectedTiles:N0} ground tiles verified." +
                (archive.WithJumps ? " Jump dependencies verified." : " Jumps disabled.");
        }
        catch (OperationCanceledException) { return "Validation stopped."; }
        catch (Exception error) { return $"Cache validation failed. {error.Message}"; }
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
            _ => state.ToString()
        });

        private static ComponentStatus Disabled => new(BuildState.Unavailable, "Disabled");
        internal ComponentStatus Ground => !Enabled ? Disabled :
            State != BuildState.Failed && Progress.WalkReadySeconds >= 0 ? new(BuildState.Ready, "Walkable") : Status(State, GroundMiss, Progress.Work);
        internal ComponentStatus Jumps => !Enabled || !NavigationPreferences.Current.Ground.AllowJumps ? Disabled : Status(State, GroundMiss, Progress.Work);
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
            notice = completed.IsCompletedSuccessfully ? null : completed.Exception?.GetBaseException().Message ?? "Fishing build stopped.";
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
            ImGui.TextWrapped($"Automatic loading is off. Select “{loadLabel}” or use /mtr reload.");
        else if (nav.CacheMiss)
            ImGui.TextWrapped($"Zone data is missing or outdated. Select “{loadLabel}” or use /mtr reload.");
        ImGui.TextDisabled($"Ground builder {BuilderHash.Version}    Flight format {TerritoryMap.Version}");
        if (ImGui.CollapsingHeader("Layout and cache keys"))
        {
            ImGui.TextWrapped(nav.CurrentKey);
            ImGui.TextWrapped(stats.File ?? "No ground archive");
            ImGui.TextWrapped(nav.FlightFile ?? "No territory archive");
        }
        ImGui.Spacing();
        using (var table = ImRaii.Table("##components", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Component");
                ImGui.TableSetupColumn(L.T("State"));
                ImGui.TableSetupColumn("Cache", ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize() * 6);
                ImGui.TableSetupColumn(L.T("Actions"), ImGuiTableColumnFlags.WidthFixed, ImGui.GetFontSize() * 11);
                ImGui.TableHeadersRow();
                Row(L.T("Ground"), current.Ground,
                    bytes?.Ground, RebuildScope.Ground, inspectGround, busy || !enabled);
                Row(L.T("Jumps and drops"), current.Jumps,
                    bytes?.Jumps, RebuildScope.Jumps, inspectGround, busy || !enabled || !stats.WithJumps);
                FishingRow(id, name, bytes?.Fishing, busy);
                Row(flightState == BuildState.Ready && nav.Map?.Volume == null ? L.T("Layout") : L.T("Flight"), current.Flight,
                    bytes?.Flight, RebuildScope.Flight, inspectFlight, busy);
            }
        }
        ImGui.Spacing();
        ImGui.TextUnformatted($"{progress.Total:N0} tiles    {progress.Polygons:N0} polygons    {stats.Reused:N0} reused    {stats.Rebuilt:N0} rebuilt");
        ImGui.TextDisabled($"{stats.TransfersOnly:N0} tiles with new transfers    {stats.Failed:N0} failed    Territory load {nav.LoadSeconds:F2} s");
        if (stats.WithJumps && stats.Transfers is { } t)
        {
            ImGui.TextUnformatted($"{t.Jumps:N0} jumps    {t.Drop:N0} drops    {t.Links:N0} links");
            ImGui.TextDisabled($"Running {t.Jump:N0}    Walking {t.Walk:N0}    Standing {t.Standing:N0}    Sprint {t.Sprint:N0}");
        }
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted("Generation activity");
        if (generation.Status.Length > 0) ImGui.TextWrapped($"{generation.Status}   {generation.Seconds:F1} s");
        if (nav.LoadTaskProgress >= 0) UiWidgets.Progress(nav.LoadTaskProgress, "Territory and flight");
        if (enabled)
        {
            ImGui.TextWrapped(ground.Status);
            if (state == BuildState.Busy && progress.Total > 0)
            {
                bool walking = progress.WalkReadySeconds >= 0;
                var fraction = walking ? progress.TransferFraction : (float)progress.Meshed / progress.Total;
                var label = progress.Finalizing ? "Finalizing" : !walking ? $"Ground   {progress.Meshed:N0} / {progress.Total:N0}"
                    : $"Transfers   {progress.TransferDone:N0} / {progress.TransferTotal:N0}" + (progress.WaveCompleted.HasValue ? " polygons" : "");
                UiWidgets.Progress(fraction, label);
            }
            ImGui.TextDisabled($"{stats.Workers} workers    {progress.Seconds:F1} s elapsed    {progress.Rate:F1} tiles/s");
        }
        DrawFishingProgress(ground.FishingProgress);
        ImGui.Spacing();
        using (ImRaii.Disabled(busy))
        {
            using (ImRaii.Disabled(!enabled || state == BuildState.Unavailable || flightState != BuildState.Ready))
                if (ImGui.Button(L.T("Refresh changed ground tiles"))) notice = generation.RefreshGround();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Rescan ground geometry and reuse matching tiles and jump jobs. Flight data stays unchanged.");
            if (ImGui.Button(L.T("Rebuild zone from scratch"))) Start(RebuildScope.All);
            NextButton(loadLabel);
            if (ImGui.Button(loadLabel)) notice = generation.Reload();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Use matching cached data and build what is missing or outdated, even when automatic building is off.");
        }
        if (active)
        {
            NextButton("Cancel rebuild");
            if (ImGui.Button("Cancel rebuild")) { generation.Cancel(); notice = null; }
        }
        using (ImRaii.Disabled(!canCheck))
            if (ImGui.Button("Validate cache") && nav.Map is { } map && nav.FlightFile is { } path)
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
        if (validation != null) ImGui.TextWrapped(validation.IsCompletedSuccessfully ? validation.Result : "Verifying files...");
        if (notice != null) ImGui.TextWrapped(notice);
    }

    private static void DrawFishingProgress(FishingBuildActivity.Snapshot? progress, bool background = false)
    {
        if (progress is not { } fishing) return;
        var stage = background ? $"T{fishing.Territory} · {fishing.Stage}" : fishing.Stage;
        if (fishing.Finished)
        {
            ImGui.TextWrapped($"{stage}   {fishing.Seconds:F2} s");
            return;
        }

        var units = fishing.Total > 0 ? $"   {fishing.Done:N0} / {fishing.Total:N0} tiles" : "";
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
        ImGui.TextUnformatted("Ground fishing");
        ImGui.TableNextColumn();
        if (building) ImGui.TextUnformatted(L.T("Building"));
        else DestinationTable.StatusIcon(ready, "Ready", "No preview");
        ImGui.TableNextColumn();
        using (ImRaii.Disabled(busy || building || !session.Ground.HasArchive || session.Ground.GenerationState != BuildState.Ready))
            if (ImGui.SmallButton(L.T("Build"))) fishingBuild = session.BuildFishingAsync();
        ImGui.SameLine();
        ImGui.TextUnformatted(size ?? "-");
        ImGui.TableNextColumn();
        if (fishingMap.IsOpen && fishingMap.Territory == id)
        {
            if (ImGui.SmallButton("Hide map")) fishingMap.IsOpen = false;
        }
        else
        {
            using (ImRaii.Disabled(!ready))
                if (ImGui.SmallButton("Show map")) fishingMap.Open(id, name);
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
        if (ImGui.SmallButton("Inspect")) inspect();
        ImGui.SameLine();
        using (ImRaii.Disabled(disabled))
            if (ImGui.SmallButton("Rebuild")) Start(scope);
    }
}
