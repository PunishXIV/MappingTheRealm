using System;
using System.IO;
using System.Linq;
using MappingTheRealm.WorldTravel.Runtime;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using Lumina.Excel.Sheets;
using MappingTheRealm.IO;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Terrain;

namespace MappingTheRealm.Navigation;

internal sealed partial class NavigationSession
{
    private readonly CancellationTokenSource fishingLifetime = new();

    private void BindFishingEndpoints(IDalamudPluginInterface plugin)
    {
        shutdown.Append(fishingLifetime.Dispose);
        shutdown.Prepend(fishingLifetime.Cancel);
        var endpoints = new ShutdownPlan();
        shutdown.Prepend(endpoints.Dispose);
        var build = plugin.GetIpcProvider<Task<int>>("MappingTheRealm.BuildFishingSpots");
        var bodies = plugin.GetIpcProvider<uint, uint[]>("MappingTheRealm.GetFishingWaterBodies");
        var travel = plugin.GetIpcProvider<uint, uint, Task>("MappingTheRealm.TravelToFishingWaterBody");
        endpoints.PublishFunc(build, BuildFishingAsync);
        endpoints.PublishFunc(bodies, territory => FishingSpots(territory).Select(spot => spot.Id).Distinct().ToArray());
        endpoints.PublishFunc(travel, (territory, waterBody) => TravelToFishingAsync(territory, waterBody,
            travel.GetContext()?.SourcePlugin?.InternalName ?? throw new InvalidOperationException("The route caller could not be identified.")));
    }

    internal static FishingFile.Spot[] FishingSpots(uint territory) =>
        EnglishData.Row<TerritoryType>(territory) is { } row ? FishingAreas.ReadTerritorySpots(row) : [];

    internal async Task<int> BuildFishingAsync()
    {
        var token = fishingLifetime.Token;
        var territory = await Svc.Framework.RunOnFrameworkThread(() => (uint)Svc.ClientState.TerritoryType).WaitAsync(token);
        return (await WaitForFishingAsync(territory, token, refresh: true)).Length;
    }

    private async Task<FishingFile.Stand[]> WaitForFishingAsync(uint territory, CancellationToken token, bool refresh = false)
    {
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(token);
        waiting.CancelAfter(TimeSpan.FromMinutes(5));
        var waitToken = waiting.Token;
        while (true)
        {
            var pending = await Svc.Framework.RunOnFrameworkThread<Task<FishingFile.Stand[]>?>(() =>
            {
                waitToken.ThrowIfCancellationRequested();
                if (territory == 0 || territory != Svc.ClientState.TerritoryType || Svc.Objects.LocalPlayer == null)
                    throw new InvalidOperationException("The player must be in the requested territory to build its fishing spots.");
                if (!NavigationPreferences.Current.GroundMeshWanted(territory) || Ground.GenerationState == BuildState.Failed ||
                    !NavigationPreferences.Current.AutoLoad && Ground.GenerationState == BuildState.Unavailable)
                    throw new InvalidOperationException("Build or enable the ground mesh in this territory first.");
                return Ground.RequestFishing(territory, refresh);
            }).WaitAsync(waitToken);
            if (pending != null) return await pending.WaitAsync(token);
            await Task.Delay(100, waitToken);
        }
    }

    internal async Task TravelToFishingAsync(uint territory, uint waterBody, string? owner = null)
    {
        var spot = FishingSpots(territory).FirstOrDefault(candidate => candidate.Id == waterBody) ??
            throw new ArgumentException($"Fishing water body {waterBody} is not listed in territory {territory}.", nameof(waterBody));
        await Travel.TravelToFishingAsync(owner, territory, spot.Name, async (nav, token) =>
        {
            FishingFile.Stand? preferred = null;
            if (await Svc.Framework.RunOnFrameworkThread(() => Svc.ClientState.TerritoryType != territory).WaitAsync(token))
            {
                if (NavigationPreferences.Current.GroundMeshWanted(territory))
                    preferred = await Task.Run(() => CachedStand(territory, waterBody, token), token);
                TerritoryApproach? approach = preferred is { } standHint ? new(standHint.Position, 0)
                    : spot.Circle is { } circle ? new(new(circle.X, 0, circle.Z), circle.Radius, ResolveFloor: true) : null;
                await nav.PathToTerritoryAsync(territory, token, approach);
            }
            nav.RecordRouteActivity("Loading fishing stands", $"{spot.Name}, water body {waterBody}");
            var stands = (await WaitForFishingAsync(territory, token)).Where(stand => stand.SpotId == waterBody).ToArray();
            if (stands.Length == 0) throw new InvalidOperationException($"No cast-checked positions were found for {spot.Name}.");
            Random.Shared.Shuffle(stands);
            var index = preferred is { } selected ? Array.IndexOf(stands, selected) : -1;
            if (index > 0)
                (stands[0], stands[index]) = (stands[index], stands[0]);
            await ReachFishingStandAsync(nav, territory, stands[..Math.Min(8, stands.Length)], token);
        });
    }

    private async Task ReachFishingStandAsync(RealmNavigator nav, uint territory, FishingFile.Stand[] stands, CancellationToken token)
    {
        GroundRoute? route = null;
        foreach (var stand in stands)
        {
            nav.RecordRouteActivity("Selected fishing stand",
                $"{stand.Spot} (water body {stand.SpotId}), position {stand.Position}, yaw {stand.Yaw:R} rad.");
            if (!await nav.TryApproachFishingStandAsync(territory, stand.Position, token))
                continue;

            route = await Svc.Framework.RunOnTick(() =>
            {
                CheckFishingWalk(territory, token);
                return Movement.PlanFacingWalk(stand.Position, stand.Yaw, token);
            }, cancellationToken: token).WaitAsync(token);
            if (route != null) break;
            nav.RecordRouteActivity("No final walking route reached the selected position.");
        }
        if (route == null)
            throw new InvalidOperationException(stands.Length == 1 ? "Could not reach the selected fishing stand."
                : $"None of the attempted fishing stands for {stands[0].Spot} could be reached.");
        await Svc.Framework.RunOnFrameworkThread(() =>
        {
            CheckFishingWalk(territory, token);
            if (route.Retired || !Movement.FollowDirect(route, planar: true))
                throw new InvalidOperationException("The fishing route is no longer available.");
            nav.RecordRouteActivity("Walking to fishing stand and applying saved facing");
        }).WaitAsync(token);
        while (await Svc.Framework.RunOnFrameworkThread(() => Follower.Follows(route)).WaitAsync(token))
            await Task.Delay(50, token);
        if (!await Svc.Framework.RunOnFrameworkThread(() => ReferenceEquals(Follower.FinishedFacingRoute, route)).WaitAsync(token))
            throw new InvalidOperationException("Movement stopped before reaching the fishing stand.");
    }

    private FishingFile.Stand? CachedStand(uint territory, uint waterBody, CancellationToken token)
    {
        try
        {
            if (Ground.RemoteCache(territory, token) is not { } cache) return null;
            var stands = FishingPreview.LoadOrBuild(cache.Path, territory, [], null, token, out _, allowBuild: false)
                .Where(stand => stand.SpotId == waterBody).ToArray();
            return stands.Length == 0 ? null : stands[Random.Shared.Next(stands.Length)];
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            Svc.Log.Debug(ex, "Fishing stands unavailable before travel to {Territory}", territory);
            return null;
        }
    }

    private void CheckFishingWalk(uint territory, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (territory != Svc.ClientState.TerritoryType || TerritoryNavigation.InCutscene || Svc.Objects.LocalPlayer == null ||
            Svc.Condition.Any(ConditionFlag.Mounted, ConditionFlag.InFlight, ConditionFlag.Diving, ConditionFlag.Swimming))
            throw new InvalidOperationException("Start on foot on dry ground in the fishing territory to complete the walk.");
        if (Movement.TaskInProgress || Follower.Waypoints.Count != 0 || !Follower.MovementAllowed)
            throw new InvalidOperationException("Local movement is busy or disabled.");
    }
}
