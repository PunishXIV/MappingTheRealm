using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin;
using MappingTheRealm.Ipc;
using MappingTheRealm.WorldTravel.Enums;

using Mender = (uint BaseId, string Name, uint TerritoryId, System.Numerics.Vector3 Position);

namespace MappingTheRealm;

internal sealed partial class TravelHost : IDisposable
{
    private const string UiOwner = "MappingTheRealm.UI";
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly LocalNavigation localNavigation;
    private readonly MappingPluginConfiguration configuration;
    private readonly ShutdownPlan shutdown = new();
    private Task<RealmNavigator>? navigator;
    private sealed record ActiveRoute(string Owner, CancellationTokenSource Cancellation, DateTime StartedAt);
    private ActiveRoute? activeRoute;
    private TravelReport? latestReport;
    private volatile bool disposed;


    internal MappingPluginConfiguration Shared => configuration;

    private static void SaveFailureReport(TravelReport report)
    {
        try
        {
            var directory = System.IO.Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "failures");
            System.IO.Directory.CreateDirectory(directory);
            System.IO.File.WriteAllText(System.IO.Path.Combine(directory, $"route-{DateTime.Now:yyyyMMdd-HHmmss-fff}.txt"), report.Format());
            var files = System.IO.Directory.GetFiles(directory, "route-*.txt");
            Array.Sort(files, StringComparer.Ordinal);
            for (var i = 0; i < files.Length - 50; i++)
                System.IO.File.Delete(files[i]);
        }
        catch (Exception exception)
        {
            Svc.Log.Warning(exception, "MappingTheRealm could not save the failed route report");
        }
    }
    private static MappingTheRealm.Navigation.Settings.WorldTravelSettings Settings => MappingTheRealm.Navigation.Settings.WorldTravelConfig.Settings;
    internal string? WorldVisitStatus => Volatile.Read(ref worldVisitStatus);
    internal Task VisitWorldFromUiAsync(uint id) => VisitWorldFromIpcAsync(UiOwner, id);

    internal TravelHost(IDalamudPluginInterface pluginInterface, LocalNavigation navigation, MappingPluginConfiguration configuration)
    {
        this.configuration = configuration;
        foreach (var (name, profile) in configuration.Profiles)
            if (profile?.UseConnectionCheck != null)
                configuration.Profiles[name] = profile with { UseConnectionCheck = null };
        if (configuration.ActiveProfile != "Current settings" && !configuration.Profiles.ContainsKey(configuration.ActiveProfile))
            configuration.ActiveProfile = "Current settings";
        localNavigation = navigation;
        var initialConfiguration = CurrentConfiguration();
        navigator = Task.Run(() =>
        {
            try { return new RealmNavigator(localNavigation, initialConfiguration); }
            catch (Exception exception)
            {
                Svc.Log.Error(exception, "MappingTheRealm background navigation initialization failed.");
                throw;
            }
        }, lifetime.Token);
        shutdown.Append(StopActiveRoute);
        shutdown.Append(lifetime.Cancel);
        try
        {
            BindEndpoints(pluginInterface);
            pluginInterface.ActivePluginsChanged += OnPluginsChanged;
            shutdown.Prepend(() => pluginInterface.ActivePluginsChanged -= OnPluginsChanged);
            Svc.Toasts.ErrorToast += LogRouteErrorToast;
            shutdown.Prepend(() => Svc.Toasts.ErrorToast -= LogRouteErrorToast);
        }
        catch (Exception error)
        {
            disposed = true;
            shutdown.Rollback(error);
            _ = DisposeNavigatorAsync();
            throw;
        }
    }

    private void LogRouteErrorToast(ref SeString message, ref bool isHandled)
    {
        if (IsPathing)
            Svc.Log.Warning("Error toast during route: {Toast}", message.TextValue);
    }

    private static string InteractablePosition(Vector3 position) =>
        position == Vector3.Zero ? "<lookup by ID>" : position.ToString();

    private static string WardSuffix(int? ward) => ward is { } value ? $", ward {value}" : string.Empty;

    private static string FormatIds(uint[]? ids) => ids is null ? "<null>"
        : $"[{string.Join(", ", ids.Take(16))}{(ids.Length > 16 ? $", ... ({ids.Length} total)" : "")}]";

    private static Task<string> RequestOriginAsync(CancellationToken token) =>
        Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            var territory = TerritoryLabels.ForLog(Svc.ClientState.TerritoryType);
            return Svc.Objects.LocalPlayer is { } player
                ? $"{territory} {player.Position}"
                : $"{territory} <player position unavailable>";
        }).WaitAsync(token);

    private Task RunRouteAsync(string? owner, string request, string destination,
        Func<RealmNavigator, CancellationToken, Task> run, MovementOptions? movementOptions = null) =>
        RunRouteAsync(owner, request, destination, async (nav, token) =>
        {
            await run(nav, token);
            return true;
        }, movementOptions);

    private async Task<T> RunRouteAsync<T>(string? owner, string request, string destination,
        Func<RealmNavigator, CancellationToken, Task<T>> run, MovementOptions? movementOptions)
    {
        var caller = owner ?? "<unknown>";
        var start = Stopwatch.GetTimestamp();
        var requestedAt = StopGeneration;
        var origin = await RequestOriginAsync(lifetime.Token);
        Svc.Log.Information("MappingTheRealm {Request} requested by {Caller}: from {Origin} to {Destination}",
            request, caller, origin, destination);
        try
        {
            var report = new TravelReport(request, caller, origin, destination);
            var result = await ExecuteRouteAsync(owner, run, report, requestedAt, movementOptions);
            Svc.Log.Information("MappingTheRealm {Request} completed for {Caller} in {ElapsedMs} ms: from {Origin} to {Destination}",
                request, caller, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, origin, destination);
            return result;
        }
        catch (OperationCanceledException)
        {
            Svc.Log.Information("MappingTheRealm {Request} cancelled for {Caller} after {ElapsedMs} ms: from {Origin} to {Destination}",
                request, caller, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, origin, destination);
            throw;
        }
        catch (Exception exception)
        {
            Svc.Log.Error(exception, "MappingTheRealm {Request} failed for {Caller} after {ElapsedMs} ms: from {Origin} to {Destination}. {Reason}",
                request, caller, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds, origin, destination, exception.Message);
            throw;
        }
    }

    private async Task<Mender[]> GetMendersFromIpcAsync(string? caller, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        return await WithNavigatorAsync(caller, (nav, ct) => Task.Run(() => nav.GetMenders()
                .Select(mender => (mender.BaseId, mender.Name, mender.TerritoryId, mender.Position))
                .ToArray(), ct), request.Token, needsNavmesh: false)
            .ConfigureAwait(false);
    }

    private async Task<int> FindClosestDestinationFromIpcAsync(
        string? caller, (uint TerritoryId, Vector3 Position)[] destinations, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        return await WithNavigatorAsync(caller, (nav, ct) => nav.FindClosestDestinationAsync(destinations, ct), request.Token)
            .ConfigureAwait(false);
    }

    private async Task<bool> CanReachFromIpcAsync(string? caller, uint territory, Vector3 position, CancellationToken token,
        MovementOptions? movementOptions = null)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        token = request.Token;
        var origin = await RequestOriginAsync(token);
        var destination = TerritoryLabels.ForLog(territory);
        Svc.Log.Debug("MappingTheRealm CanReach requested by {Caller}: from {Origin} to {Territory:l} {Position}",
            caller, origin, destination, position);
        try
        {
            var reachable = await WithNavigatorAsync(caller, (nav, ct) => nav.CanReachAsync(territory, position, ct), token,
                movementOptions: movementOptions);
            Svc.Log.Debug("MappingTheRealm CanReach result for {Caller}: from {Origin} to {Territory:l} {Position}, reachable={Reachable}",
                caller, origin, destination, position, reachable);
            return reachable;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Svc.Log.Warning(exception, "MappingTheRealm CanReach failed for {Caller}: from {Origin} to {Territory:l} {Position}",
                caller, origin, destination, position);
            throw;
        }
    }

    private async Task<T> ExecuteRouteAsync<T>(string? owner, Func<RealmNavigator, CancellationToken, Task<T>> run, TravelReport report,
        int requestedAt, MovementOptions? movementOptions)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new InvalidOperationException("The route caller could not be identified.");
        using var route = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var active = new ActiveRoute(owner, route, DateTime.UtcNow);
        if (Interlocked.CompareExchange(ref activeRoute, active, null) is not null)
            throw new InvalidOperationException("MappingTheRealm is already executing a route.");
        Volatile.Write(ref latestReport, report);
        try
        {
            if (requestedAt != StopGeneration) route.Cancel();
            route.Token.ThrowIfCancellationRequested();
            var ready = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                route.Token.ThrowIfCancellationRequested();
                if (localNavigation.IsPathRunning || localNavigation.IsSimplePathfindInProgress)
                    throw new InvalidOperationException("Local movement is active. Stop it before starting travel.");
                return localNavigation.IsReady;
            }).WaitAsync(route.Token);
            if (!ready)
            {
                report.Record("Waiting for the local mesh");
                Svc.Log.Information("MappingTheRealm is waiting for the local mesh before starting the route for {Caller}", owner);
            }
            var result = await WithNavigatorAsync(owner, async (nav, token) =>
            {
                nav.ActiveReport = report;
                try
                {
                    await nav.WaitForCancelledTeleportAsync(token);
                    await WaitForReadyAsync(token);
                    await nav.LogRouteSnapshotAsync("start", token);
                    var value = await run(nav, token);
                    await nav.LogRouteSnapshotAsync("arrival", token);
                    return value;
                }
                catch (Exception) when (!token.IsCancellationRequested)
                {
                    await nav.LogRouteSnapshotAsync("failure", token);
                    throw;
                }
                finally
                {
                    try
                    {
                        if (token.IsCancellationRequested && !disposed)
                            await nav.StopRouteAsync(lifetime.Token);
                    }
                    finally
                    {
                        nav.ActiveReport = null;
                    }
                }
            }, route.Token, movementOptions: movementOptions);
            route.Token.ThrowIfCancellationRequested();
            report.Finish("Route complete");
            return result;
        }
        catch (OperationCanceledException exception)
        {
            if (!route.IsCancellationRequested)
            {
                report.Finish("Route failed", "Navigation was interrupted while the route was still active.");
                throw new InvalidOperationException("Navigation was interrupted while the MappingTheRealm route was still active.", exception);
            }

            report.Finish("Route cancelled");
            Svc.Log.Information("MappingTheRealm route for {Caller} stopped because {Reason}", owner,
                lifetime.IsCancellationRequested ? "the plugin is shutting down" : "a route stop was requested");
            throw;
        }
        catch (Exception error)
        {
            report.Finish("Route failed", error.GetBaseException().Message);
            SaveFailureReport(report);
            Volatile.Write(ref lastRouteFailure, error.GetBaseException().Message);
            throw;
        }
        finally
        {
            Interlocked.CompareExchange(ref activeRoute, null, active);
        }
    }

    private async Task<T> WithNavigatorAsync<T>(string? owner, Func<RealmNavigator, CancellationToken, Task<T>> run,
        CancellationToken token, bool needsNavmesh = true, MovementOptions? movementOptions = null)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new InvalidOperationException("The navigation caller could not be identified.");
        if (needsNavmesh) await WaitForReadyAsync(token);
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (navigator is { IsFaulted: true } or { IsCanceled: true })
            {
                _ = navigator.Exception;
                navigator = null;
            }
            if (navigator == null)
            {
                var initialConfiguration = CurrentConfiguration();
                navigator = Task.Run(() => new RealmNavigator(localNavigation, initialConfiguration), lifetime.Token);
            }
            var nav = await navigator.WaitAsync(token);
            try
            {
                nav.UpdateConfiguration(Resolve(owner, movementOptions));
                return await run(nav, token);
            }
            finally
            {
                if (!disposed && (movementOptions is not null || owner == UiOwner))
                    nav.UpdateConfiguration(CurrentConfiguration());
            }
        }
        finally { gate.Release(); }
    }

    private Task WithNavigatorAsync(string owner, Func<RealmNavigator, CancellationToken, Task> run, CancellationToken token) =>
        WithNavigatorAsync(owner, async (nav, ct) => { await run(nav, ct); return true; }, token);

    private MappingConfiguration CurrentConfiguration() => new()
    {
        UseMount = Settings.UseMount,
        UseFlight = Settings.UseFlight,
        MountId = Settings.MountId,
        UseMountRoulette = Settings.UseMountRoulette,
        UseSprint = Settings.UseSprint,
        MinRunDistance = Settings.MinRunDistance,
        MinMountDistance = Settings.MinMountDistance,
        MaxWalkDistance = Settings.MaxWalkDistance,
        MinimumGilReserve = Settings.MinimumGilReserve,
        MinimumPaidTravelSavingsSeconds = Settings.UsePaidTravelSavingsThreshold
            ? Math.Max(1, Settings.MinimumPaidTravelSavingsSeconds) : 0,
        UseAetherytes = Settings.UseAetherytes,
        MinimumTeleportDistance = Math.Max(0, Settings.MinimumTeleportDistance),
        UseAethernet = Settings.UseAethernet,
        UseWarps = Settings.UseWarps,
        UseChocoboPorter = Settings.UseChocoboPorter,
        ExcludedAetheryteIds = new HashSet<uint>(Settings.ExcludedAetheryteIds),
    };

    private async Task WaitForReadyAsync(CancellationToken token)
    {
        DateTime started = default;
        while (!await Svc.Framework.RunOnFrameworkThread(() =>
        {
            if (localNavigation.IsReady) return true;
            localNavigation.CheckMeshWait(ref started);
            return false;
        }).WaitAsync(token))
            await Task.Delay(250, token);
    }

    private int stopGeneration;
    internal int StopGeneration => Volatile.Read(ref stopGeneration);

    private void OnPluginsChanged(IActivePluginsChangedEventArgs args)
    {
        if (args.Kind == PluginListInvalidationKind.Unloaded &&
            Volatile.Read(ref activeRoute) is { Owner: not UiOwner } route &&
            args.AffectedInternalNames.Contains(route.Owner))
            CancelRoute(route);
    }

    private static void CancelRoute(ActiveRoute? route)
    {
        try { route?.Cancellation.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    internal bool Stopping => Volatile.Read(ref activeRoute)?.Cancellation.IsCancellationRequested == true;
    internal string? LastRouteFailure => Volatile.Read(ref lastRouteFailure);
    private string? lastRouteFailure;

    internal bool IsPathing => Volatile.Read(ref activeRoute) is not null;
    internal TravelReport? LatestReport => Volatile.Read(ref latestReport);

    internal bool IsNavigatorReady => navigator is { IsCompletedSuccessfully: true };

    internal string? ShardName(CoreTravelStep step) =>
        step.Mode == TravelMode.Aethernet && navigator is { IsCompletedSuccessfully: true }
            ? navigator.Result.TravelData.AethernetDestination(step.ToTerritoryId, step.MetadataId) : null;

    internal bool IsNavigatorUnavailable => navigator is { IsFaulted: true } or { IsCanceled: true };

    internal string? RouteOwner => Volatile.Read(ref activeRoute)?.Owner is { } owner && owner != UiOwner ? owner : null;

    internal MappingCommand? UiCurrentCommand => IsPathing && navigator is { IsCompletedSuccessfully: true }
        ? navigator.Result.CurrentCommand : null;

    internal CoreTravelStep[] UiRouteSteps => IsPathing && navigator is { IsCompletedSuccessfully: true }
        ? navigator.Result.CurrentRouteSteps : [];

    internal int UiRouteStepIndex => IsPathing && navigator is { IsCompletedSuccessfully: true }
        ? navigator.Result.CurrentRouteStepIndex : 0;

    internal Task TravelFromUiAsync(uint territory, Vector3? position, int? ward, MovementOptions? policy = null) =>
        TravelToDestinationAsync(UiOwner, territory, position, ward, policy);

    private Task TravelToDestinationAsync(string owner, uint territory, Vector3? position, int? ward, MovementOptions? policy = null) =>
        RunRouteAsync(owner, "Travel",
            $"{TerritoryLabels.ForLog(territory)}{(position is { } point ? $", position {point}" : string.Empty)}{WardSuffix(ward)}",
            (nav, token) => ward is { } selectedWard
            ? position is { } housingPosition
                ? nav.PathToHousingAsync(territory, housingPosition, selectedWard, token)
                : nav.PathToHousingWardAsync(territory, selectedWard, token)
            : position is { } goal
                ? nav.PathToAsync(territory, goal, token)
                : nav.PathToTerritoryAsync(territory, token), policy);

    internal Task TravelToPlotFromUiAsync(uint territory, int ward, int plot) =>
        RunRouteAsync(UiOwner, "Travel to plot", $"{TerritoryLabels.ForLog(territory)}, ward {ward}, plot {plot}",
            (nav, token) => nav.PathToHousingPlotAsync(territory, ward, plot, token));

    internal Task<bool> TravelToDiscoveryFromUiAsync(MappingTheRealm.Navigation.DiscoveryDestination target, bool performEmote = false) =>
        RunRouteAsync(UiOwner, performEmote ? "Visit sightseeing vista" : "Travel to discovery", $"{target.Name} / {TerritoryLabels.ForLog(target.Territory)} {target.Position}",
            async (nav, token) =>
            {
                if (performEmote) return await nav.VisitVistaAsync(target, token);
                if (target.ObjectId == 0)
                    return await nav.PathToVistaAsync(target.Territory, target.Position, target.Radius, token);
                await nav.PathToInteractableAsync(target.Territory, target.Position, target.ObjectId, token);
                return true;
            }, movementOptions: null);

    internal Task TravelToFishingAsync(string? owner, uint territory, string name,
        Func<RealmNavigator, CancellationToken, Task> approach) =>
        RunRouteAsync(owner ?? UiOwner, "Travel to fishing spot", $"{TerritoryLabels.ForLog(territory)} / {name}", approach);

    internal Task TravelToMapFlagFromUiAsync(uint territory, Vector3 position, int? ward, MovementOptions? policy = null) =>
        TravelToFlagAsync(UiOwner, territory, position, ward, policy);

    private Task TravelToFlagAsync(string owner, uint territory, Vector3 position, int? ward, MovementOptions? policy = null) =>
        RunRouteAsync(owner, "Travel to map flag", $"{TerritoryLabels.ForLog(territory)}, X {position.X}, Z {position.Z}{WardSuffix(ward)}",
            (nav, token) => nav.PathToMapFlagAsync(territory, position, ward, token), policy);

    internal Task<bool> CanReachFromUiAsync(uint territory, Vector3 position, CancellationToken token) =>
        WithNavigatorAsync(UiOwner, (nav, ct) => nav.CanReachAsync(territory, position, ct), token);

    internal Task<bool> PreviewLandingAsync(Vector3 start, BenchmarkCase probe, CancellationToken token) =>
        WithNavigatorAsync(UiOwner, (nav, ct) => nav.PreviewLandingAsync(start, probe, ct), token);

    internal Task<CoreTravelStep[]> PreviewFromUiAsync(uint territory, Vector3? position, CancellationToken token, string? profile = null, int? ward = null) =>
        WithNavigatorAsync(UiOwner, (nav, ct) => nav.PreviewRouteAsync(territory, position, ct, ward: ward), token, movementOptions: profile == null ? null : new() { Profile = profile });

    internal Task<(TravelPlace[] Places, int Ward)> GetTravelPlacesFromUiAsync(CancellationToken token) =>
        WithNavigatorAsync(UiOwner, async (nav, ct) =>
        {
            var ward = await Svc.Framework.RunOnFrameworkThread(() => nav.CurrentHousingWard + 1).WaitAsync(ct);
            var places = await Task.Run(nav.GetTravelPlaces, ct);
            return (places, ward);
        }, token, needsNavmesh: false);

    internal Task<WorldTravel.Connection[]> NetworkAsync(uint territory) =>
        WithNavigatorAsync(UiOwner,(nav,ct)=>nav.NetworkAsync(territory,ct),lifetime.Token,needsNavmesh:false);

    internal Task<ILookup<uint, WorldTravel.NpcPlacement>> ReadNpcsAsync() =>
        WithNavigatorAsync(UiOwner, (nav, ct) => Task.Run(() => nav.TravelData.NpcCatalog(ct), ct),
            lifetime.Token, needsNavmesh: false);

    internal Task VisitNpcAsync(WorldTravel.NpcPlacement npc) =>
        RunRouteAsync(UiOwner, "Approach NPC", $"{npc.Name} ({npc.Id}) in {npc.Zone}",
            (nav, token) => nav.PathToInteractableAsync(npc.Territory, npc.Position, npc.Id, token));

    internal Task<uint[]> GetTravelDestinationsFromUiAsync(uint territory, CancellationToken token) =>
        WithNavigatorAsync(UiOwner, (nav, ct) => nav.GetTravelDestinationsAsync(territory, ct),
            token, needsNavmesh: false);

    internal Task<(WorldTravel.TravelDataTable Table, int Nodes, int Edges)> GetTravelDataFromUiAsync(
        int kind, CancellationToken token) =>
        WithNavigatorAsync(UiOwner, (nav, _) =>
        {
            return Task.Run(() =>
            {
                var (nodes, edges) = nav.GetGraphSummary();
                return (nav.TravelData.GetTravelData(kind), nodes, edges);
            }, token);
        }, token, needsNavmesh: false);

    internal Task TravelToPlaceFromUiAsync(TravelPlace place, int? ward) =>
        RunRouteAsync(UiOwner, "Travel to place", $"{TerritoryLabels.ForLog(place.TerritoryId)} {place.Position}, place ID {place.Id}{WardSuffix(ward)}",
            (nav, token) => ward is { } selectedWard
            ? nav.PathToHousingAsync(place.TerritoryId, place.Position, selectedWard, token, place.Id)
            : nav.PathToInteractableAsync(place.TerritoryId, place.Position, place.Id, token));

    internal void StopActiveRoute()
    {
        Interlocked.Increment(ref stopGeneration);
        CancelRoute(Volatile.Read(ref activeRoute));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        try { shutdown.Dispose(); }
        finally { _ = DisposeNavigatorAsync(); }
    }

    private async Task DisposeNavigatorAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (navigator is not { } task) return;
            RealmNavigator nav;
            try { nav = await task.ConfigureAwait(false); }
            catch { return; }
            await Svc.Framework.RunOnFrameworkThread(nav.Dispose).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Svc.Log.Error(exception, "MappingTheRealm navigator shutdown failed.");
        }
        finally { gate.Release(); }
    }
}
