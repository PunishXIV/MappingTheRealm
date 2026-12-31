using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.Enums;

namespace MappingTheRealm.Navigation;

internal sealed class PerformancePage(NavigationSession session, WorldDiagnostics diagnostics) : IDisposable
{
    private static string Directory => Svc.PluginInterface.ConfigDirectory.FullName;
    private readonly List<BenchmarkCase> cases = [];
    private readonly List<BenchmarkResult> results = [];
    private readonly List<RouteSample> samples = [];
    private readonly List<double> frames = [];
    private Task<Connection[]>? network;
    private Task<DiscoveryZone[]>? vistas;
    private uint zone;
    private int repeats = 5;
    private string status = "";
    private BenchmarkRun? baseline, current;
    private CancellationTokenSource? run;
    private Task<RouteSample>? pending;
    private Task<Vector3?>? walkGoal;
    private Task<BenchmarkCase[]>? world;
    private bool worldSuite, badPositions = true;
    private Vector3 suiteOrigin;
    private bool warmup;
    private long idleStart;
    private bool Busy => session.Travel.IsPathing || session.Movement.TaskInProgress || session.Follower.Waypoints.Count != 0;
    private static int Workers => NavigationPreferences.Current.Ground.SearchWorkerCount;

    internal void Draw()
    {
        if (Svc.Objects.LocalPlayer is not { } player) return;
        var origin = player.Position;
        uint territory = Svc.ClientState.TerritoryType;
        var key = session.Territory.CurrentKey;
        ImGui.TextWrapped(L.T("Preview only. Stay still for one second of idle frames, then one warm-up and the measured runs per case. Each query has a 30 s cancellation budget."));
        if (walkGoal != null)
        {
            ImGui.TextDisabled(L.T("Checking walking destinations on the current mesh..."));
            if (ImGui.Button(L.T("Cancel"))) Cancel();
            return;
        }
        if (run != null)
        {
            UiWidgets.Progress((results.Count + samples.Count / (float)repeats) / cases.Count, $"{cases[results.Count].Name}   {(warmup ? L.T("warm-up") : $"{samples.Count + 1}/{repeats}")}");
            if (ImGui.Button(L.T("Cancel"))) Cancel();
            DrawResults(results);
            return;
        }
        if (network == null || zone != territory)
        {
            zone = territory;
            cases.Clear();
            current = null;
            network = session.Travel.NetworkAsync(zone);
            vistas ??= Task.Run(() => DiscoveryCatalog.Read(Svc.Data.GameData, DiscoveryKind.Sightseeing));
            baseline = Load(baseline: true);
            if (Load(baseline: false) is { } latest && latest.Territory == zone) current = latest;
        }
        if (world is { IsCompleted: false })
        {
            ImGui.TextDisabled(L.T("Reading destinations of all built zones..."));
            return;
        }
        if (world != null)
        {
            if (world.IsCompletedSuccessfully)
            {
                cases.Clear();
                cases.AddRange(world.Result.Where(c => c.Territory != zone));
                worldSuite = true;
                repeats = 1;
                status = cases.Count == 0 ? L.T("No other zone is built yet.") : L.T("Routes from here to every built zone, each measured without a warm-up.");
            }
            else status = L.Message(world.Exception?.GetBaseException().Message) ?? L.T("Reading destinations was cancelled.");
            world = null;
        }
        ImGui.SetNextItemWidth(160);
        ImGui.SliderInt(L.T("Runs per case"), ref repeats, 1, 30, "%d", ImGuiSliderFlags.AlwaysClamp);
        ImGui.SameLine();
        ImGui.TextDisabled(L.F($"{Workers} workers    T{zone}    {origin.X:F1}, {origin.Y:F1}, {origin.Z:F1}"));
        if (!network.IsCompleted || !vistas!.IsCompleted) { ImGui.TextDisabled(L.T("Reading destinations...")); return; }
        if ((network.Exception ?? vistas.Exception) is { } error) ImGui.TextWrapped(L.Message(error.GetBaseException().Message));
        using (ImRaii.Disabled(Busy || !session.Territory.IsCurrentMeshReady))
        {
            if (ImGui.Button(L.T("Generate suite"))) { Generate(origin); return; }
            ImGui.SameLine();
            if (ImGui.Button(L.T("Whole game"))) { world = ReadWorldAsync(); return; }
        }
        ImGui.SameLine();
        ImGui.Checkbox(L.T("Bad positions"), ref badPositions);
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T("Adds a destination 15 yalms below the ground in every zone, as a caller with a wrong position would send. Such routes can take several seconds each."));
        ImGui.SameLine();
        if (ImGui.Button(L.T("Clear"))) { cases.Clear(); worldSuite = false; }
        if (diagnostics.BenchmarkGoal is { } goal)
        {
            foreach (var mode in new[] { "Route", "Ground", "Blocked" })
            {
                if (mode != "Route" && goal.Territory != zone) continue;
                ImGui.SameLine();
                if (ImGui.Button(L.T("+ Planner ") + L.T(mode)))
                    Add(new($"{mode} T{goal.Territory} ({goal.Point.X:F0}, {goal.Point.Y:F0}, {goal.Point.Z:F0})", goal.Territory, goal.Point, mode));
            }
        }
        ImGui.TextDisabled(L.T("Pick a Route planner destination to add it. Ground includes enabled transfers. Blocked expects no ground path."));
        if (baseline != null)
        {
            ImGui.TextUnformatted(L.F($"Baseline {baseline.Started:g}   T{baseline.Territory}   {baseline.Origin:F1}   {baseline.Workers} workers"));
            var sameMap = baseline.MatchesMap(key, zone);
            using (ImRaii.Disabled(!sameMap))
                if (ImGui.Button(L.T("Load baseline cases")))
                {
                    cases.Clear();
                    cases.AddRange(baseline.Results.Select(r => r.Case));
                    worldSuite = cases.Count > LongList;
                    repeats = baseline.Results[0].Samples.Length;
                }
            if (!sameMap)
                ImGui.TextDisabled(L.T("Return to the baseline map to load its cases."));
            else if (!baseline.Matches(key, zone, origin))
                ImGui.TextWrapped(L.F($"You are {Vector3.Distance(origin, baseline.Origin):F1} yalms from the baseline start. You can run these cases here. Start within 0.5 yalms to compare timings."));
        }
        if (cases.Count > LongList) ImGui.TextUnformatted(L.F($"{cases.Count} routes to {cases.Select(c => c.Territory).Distinct().Count()} zones"));
        else for (int i = 0; i < cases.Count; i++)
        {
            if (ImGui.SmallButton($"x##case{i}")) { cases.RemoveAt(i); break; }
            ImGui.SameLine();
            ImGui.TextUnformatted($"{cases[i].Name}    {cases[i].Goal:F1}");
        }
        bool needsGround = cases.Any(c => c.Mode is "Ground" or "Blocked" or "NPC");
        bool ready = session.Territory.IsCurrentMeshReady && (!needsGround || session.Ground.GenerationState == BuildState.Ready);
        if (!ready) ImGui.TextDisabled(L.T("Waiting for the required navigation meshes."));
        using (ImRaii.Disabled(cases.Count == 0 || Busy || !ready || pending is { IsCompleted: false }))
            if (ImGui.Button(L.T("Run benchmark")))
            {
                current = new(key, zone, origin, Workers, DateTime.Now, [], 0, 0, 0);
                run = new();
                pending = null;
                warmup = !worldSuite;
                frames.Clear();
                results.Clear();
                samples.Clear();
                idleStart = Stopwatch.GetTimestamp();
                status = "";
                return;
            }
        if (status.Length > 0) ImGui.TextWrapped(status);
        if (current is not { Results.Length: > 0 } done) return;
        if (ImGui.Button(L.T("Save last run as baseline")))
        {
            try
            {
                done.Save(Directory, baseline: true);
                baseline = done;
                status = "";
            }
            catch (Exception e) { status = e.Message; }
        }
        ImGui.TextUnformatted(L.F($"Last run {done.Started:g}   {done.Workers} workers   {done.Origin:F1}"));
        ImGui.TextUnformatted(L.F($"Idle {done.IdleFrameMs:F1} ms    measured {done.FrameMs:F1} ms ({1000 / done.FrameMs:F0} FPS)    P95 {done.P95FrameMs:F1} ms"));
        if (done.Results.Length > LongList)
        {
            var times = done.Results.Select(r => r.Median).ToArray();
            ImGui.TextUnformatted(L.F($"{times.Length} routes    median {BenchmarkResult.Percentile(times, .5):F0} ms    P95 {BenchmarkResult.Percentile(times, .95):F0} ms    slowest {times.Max():F0} ms    {times.Count(t => t > 1000)} over 1 s"));
            DrawResults(done.Results.OrderByDescending(r => r.Median).ToArray());
        }
        else DrawResults(done.Results);
    }

    private const int LongList = 30;

    private async Task<BenchmarkCase[]> ReadWorldAsync()
    {
        var bad = badPositions;
        var (places, _) = await session.Travel.GetTravelPlacesFromUiAsync(CancellationToken.None).ConfigureAwait(false);
        return await Task.Run(() => BenchmarkCase.World(places.GroupBy(p => p.TerritoryId)
            .Where(g => session.Ground.RemoteCache(g.Key, CancellationToken.None) != null)
            .SelectMany(g => g).Select(p => (p.TerritoryId, p.Name, p.Position)), bad)).ConfigureAwait(false);
    }

    private BenchmarkRun? Load(bool baseline)
    {
        try { return BenchmarkRun.Load(Directory, baseline); }
        catch (Exception e) { status = e.Message; return null; }
    }

    private void Add(BenchmarkCase item)
    {
        if (!cases.Contains(item)) cases.Add(item);
    }

    private void Generate(Vector3 start)
    {
        cases.Clear();
        worldSuite = false;
        var rows = network!.IsCompletedSuccessfully ? network.Result : [];
        var local = rows.Where(r => r.From == zone && r.Available).OrderByDescending(r => Vector3.DistanceSquared(start, r.Departure)).ToArray();
        bool flight = session.Territory.CurrentMap?.Volume != null;
        bool groundReady = session.Ground.GenerationState == BuildState.Ready;
        if (flight && local.FirstOrDefault() is { } far)
            Add(new("Local flight", zone, far.Departure + Vector3.UnitY * 4, "Flight"));
        if (local.FirstOrDefault(r => r.Mode == TravelMode.Aethernet) is { } shard)
            Add(new($"Shard · {shard.Name}", zone, shard.Departure));
        if (rows.FirstOrDefault(r => r.From != zone && r.Available) is { } remote)
            Add(new($"Cross-zone · T{remote.From}", remote.From, remote.Departure));
        if (vistas!.IsCompletedSuccessfully && vistas.Result.FirstOrDefault(z => z.Territory == zone)?.Destinations.FirstOrDefault() is { } vista)
            Add(new($"Vista · {vista.Name}", zone, vista.Position));
        if (session.Ground.GetFishingPreview(zone) is { IsCompletedSuccessfully: true } fish && fish.Result.Length > 0)
        {
            var stand = fish.Result[fish.Result.Length / 2];
            Add(new($"Fishing · {stand.Spot}", zone, stand.Position));
        }
        if (Svc.Objects.Where(o => o.IsTargetable && o.ObjectKind == Dalamud.Game.ClientState.Objects.Enums.ObjectKind.EventNpc)
            .MaxBy(o => Vector3.DistanceSquared(start, o.Position)) is { } npc)
            Add(new($"NPC · {npc.Name.TextValue}", zone, npc.Position, flight && groundReady ? "NPC" : "Route", npc.HitboxRadius));
        if (!groundReady)
        {
            status = L.T("Ground checks omitted. Generate again when the ground mesh is ready.");
            return;
        }
        Add(new("Off mesh", zone, start + Vector3.UnitY * 500, "Blocked"));
        suiteOrigin = start;
        run = new(TimeSpan.FromSeconds(30));
        walkGoal = session.Territory.BenchmarkWalkGoal(start, local.Select(r => r.Departure).Distinct().ToArray(), run.Token);
        status = L.T("Generated from available connections, vistas, loaded fishing stands and visible NPCs. Automatic routes choose their own travel modes.");
    }

    public void Dispose() => Cancel();

    internal void Cancel()
    {
        if (run == null) return;
        if (walkGoal != null)
        {
            _ = walkGoal.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            walkGoal = null;
            cases.Clear();
        }
        run.Cancel();
        run.Dispose();
        run = null;
        status = L.T("Benchmark cancelled.");
    }

    internal void Tick()
    {
        if (run == null) return;
        if (walkGoal != null)
        {
            if (Busy || session.Ground.GenerationState != BuildState.Ready || Svc.ClientState.TerritoryType != zone ||
                Svc.Objects.LocalPlayer is not { } active ||
                Vector3.DistanceSquared(active.Position, suiteOrigin) > 0.25f)
            {
                Cancel();
                return;
            }
            if (!walkGoal.IsCompleted) return;
            if (walkGoal.IsCompletedSuccessfully && walkGoal.Result is { } goal)
                cases.Insert(0, new("Local walk", zone, goal, "Ground"));
            else
                status = L.Message(walkGoal.Exception?.GetBaseException().Message) ?? (walkGoal.IsCanceled
                    ? L.T("Walking check cancelled.") : L.T("Local walk omitted because no reachable departure was found."));
            walkGoal = null;
            run.Dispose();
            run = null;
            return;
        }
        if (current == null) return;
        if (Busy || Svc.Objects.LocalPlayer is not { } player || Workers != current.Workers ||
            session.Territory.CurrentMap == null || (session.Ground.GenerationState != BuildState.Ready &&
                cases.Any(c => c.Mode is "Ground" or "Blocked" or "NPC")) ||
            !current.Matches(session.Territory.CurrentKey, Svc.ClientState.TerritoryType, player.Position))
        {
            Cancel();
            status = L.T("Stopped because navigation, mesh readiness, origin, zone or worker count changed.");
            return;
        }
        if (idleStart != 0 || !warmup) frames.Add(ImGui.GetIO().DeltaTime * 1000d);
        if (idleStart != 0)
        {
            if (Stopwatch.GetElapsedTime(idleStart).TotalSeconds < 1) return;
            current = current with { IdleFrameMs = frames.Average() };
            frames.Clear();
            idleStart = 0;
        }
        if (pending is { IsCompleted: false }) return;
        if (pending != null)
        {
            if (!pending.IsCompletedSuccessfully)
            {
                Cancel();
                status = L.Message(pending.Exception?.GetBaseException().Message) ?? L.T("Query cancelled.");
                return;
            }
            if (warmup) warmup = false;
            else samples.Add(pending.Result);
            if (samples.Count == repeats)
            {
                results.Add(new(cases[results.Count], samples.ToArray()));
                samples.Clear();
                warmup = !worldSuite;
                if (results.Count == cases.Count)
                {
                    current = current with { Results = results.ToArray(), FrameMs = frames.Average(), P95FrameMs = BenchmarkResult.Percentile(frames, .95) };
                    try { current.Save(Directory, baseline: false); }
                    catch (Exception e) { status = L.F($"Could not save the latest benchmark. {e.Message}"); }
                    run.Dispose();
                    run = null;
                    pending = null;
                    return;
                }
            }
        }
        pending = Measure(current.Origin, cases[results.Count], run.Token);
    }

    private async Task<RouteSample> Measure(Vector3 origin, BenchmarkCase item, CancellationToken token)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(30));
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes();
        var metrics = new RouteMetrics();
        var previous = RouteMetrics.Current.Value;
        RouteMetrics.Current.Value = metrics;
        bool found = false;
        string mode = item.Mode;
        string? error = null;
        double eta = 0;
        ulong gil = 0;
        var start = Stopwatch.GetTimestamp();
        try
        {
            if (item.Mode == "Route")
            {
                var steps = await session.Travel.PreviewFromUiAsync(item.Territory, item.Goal, budget.Token).ConfigureAwait(false);
                found = steps.Length > 0;
                mode = string.Join(" → ", steps.Select(s => s.Mode == TravelMode.Walk ? s.GroundMovement.ToString() : s.Mode.ToString()));
                eta = steps.Sum(s => s.Cost);
                foreach (var step in steps) gil += step.GilCost;
            }
            else if (item.Mode == "NPC")
                found = await session.Travel.PreviewLandingAsync(origin, item, budget.Token).ConfigureAwait(false);
            else
            {
                var scene = session.Territory.CurrentMap!;
                bool fly = item.Mode == "Flight";
                var route = await session.Territory.QueryOwnGroundPath(origin, item.Goal, fly, cancel: budget.Token).ConfigureAwait(false);
                var path = new MeasuredPath(route, scene);
                found = fly ? WalkingPathValidation.FlightReachesDestination(path, item.Goal)
                    : WalkingPathValidation.ReachesDestination(path, origin, item.Goal);
                metrics.Search(found);
                if (!fly) mode += $" ({route.Count(w => w.Transfer != null)} transfers)";
            }
            budget.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { error = budget.IsCancellationRequested ? "Cancelled or timed out" : "Query cancelled"; }
        catch (Exception e) { error = e.Message; }
        finally { RouteMetrics.Current.Value = previous; }
        var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var allocatedBytes = GC.GetTotalAllocatedBytes() - allocated;
        var waits = metrics.SnapshotWaits();
        return new(ms, found, mode, eta, gil, (process.TotalProcessorTime - cpu).TotalMilliseconds,
            allocatedBytes, metrics.Searches, metrics.Rejected, waits.Values.Sum(), error, waits);
    }

    private void DrawResults(IReadOnlyCollection<BenchmarkResult> rows)
    {
        ImGui.TextWrapped(L.T("Milliseconds. Hover a case for routes and errors. CPU and allocations include the entire game process. Queue counts sampled framework waits."));
        using var table = ImRaii.Table("measurements", 10, ImGuiTableFlags.RowBg | ImGuiTableFlags.NoSavedSettings |
            ImGuiTableFlags.ScrollX | ImGuiTableFlags.SizingFixedFit | (rows.Count > LongList ? ImGuiTableFlags.ScrollY : 0),
            rows.Count > LongList ? new Vector2(0, ImGui.GetTextLineHeightWithSpacing() * 24) : default);
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        foreach (var label in new[] { "Case", "Pass", "Mean", "Median", "P95", "Worst", "Δ median", "CPU", "KiB", "Performance.Queue" })
            ImGui.TableSetupColumn(L.T(label));
        ImGui.TableHeadersRow();
        foreach (var r in rows)
        {
            var s = r.Samples;
            var old = current != null && baseline?.Matches(current.Map, current.Territory, current.Origin) == true
                ? baseline.Results.FirstOrDefault(b => b.Case == r.Case) : null;
            ImGui.TableNextRow();
            Cell(r.Case.Name);
            if (ImGui.IsItemHovered())
            {
                ImGui.BeginTooltip();
                ImGui.TextUnformatted(L.F($"{r.Case.Goal:F2}   {s.Average(v => v.Searches):F1} searches, {s.Average(v => v.Rejected):F1} rejected per run"));
                foreach (var line in s.Select(Describe).Distinct()) ImGui.TextUnformatted(line);
                if (old != null)
                {
                    ImGui.TextUnformatted(L.F($"Baseline   {old.Passed}/{old.Samples.Length} passed   {old.Median:F2} ms median"));
                    foreach (var line in old.Samples.Select(Describe).Distinct()) ImGui.TextUnformatted(line);
                }
                ImGui.EndTooltip();
            }
            Cell($"{r.Passed}/{s.Length}");
            Cell($"{r.Mean:F2}"); Cell($"{r.Median:F2}"); Cell($"{r.P95:F2}"); Cell($"{r.Worst:F2}");
            Cell(old == null ? "-" : $"{r.Median - old.Median:+0.00;-0.00;0}");
            Cell($"{s.Average(v => v.CpuMs):F1}"); Cell($"{s.Average(v => v.Allocated) / 1024:F0}"); Cell($"{s.Average(v => v.FrameworkMs):F2}");
        }
        static void Cell(string value) { ImGui.TableNextColumn(); ImGui.TextUnformatted(value); }
        static string Describe(RouteSample s) => L.Message(s.Error) ?? (!s.Found ? L.T("No route") : s.Seconds > 0 ? $"{s.Route}   {s.Seconds:F1} s   {s.Gil} gil" : s.Route);
    }
}
