using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.Ground.Search;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.Navigation;

internal sealed class RemoteMapPaths
{
    private CancellationTokenSource? source;
    private Task<RemoteWalkResult[]>? work;
    internal bool Pending => work is { IsCompleted: false };
    private IReadOnlyList<CoreTravelStep>? route;
    private uint zone;
    private object? scene;
    private AvoidanceArea[]? restrictions;
    private bool used;

    internal void EndFrame()
    {
        if (!used) Clear();
        used = false;
    }

    internal void Clear()
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
        route = null;
        scene = null;
        restrictions = null;
        work = null;
    }

    internal RemoteWalkResult[]? Get(NavigationSession session, uint territory, IReadOnlyList<CoreTravelStep> steps, bool local)
    {
        if (steps.Count == 0) return null;
        var current = local ? session.Territory.CurrentMap : null;
        if (local && current == null) return null;
        used = true;
        if (zone != territory || !ReferenceEquals(steps, route) || !ReferenceEquals(current,scene) ||
            !ReferenceEquals(restrictions,session.Territory.Restrictions))
        {
            Clear();
            zone = territory;
            route = steps;
            scene = current;
            restrictions = session.Territory.Restrictions;
            var legs = steps.ToArray();
            if (!legs.Any(Eligible)) return null;
            source = new();
            var token = source.Token;
            work = local ? LivePaths(session.Territory, legs, token) : Task.Run(() =>
            {
                var paths = new RemoteWalkResult[legs.Length];
                try
                {
                    if (session.Ground.RemoteCache(territory, token) is not { } cache) return paths;
                    var mesh = new RemoteGround(includeGeometry: true);
                    for (int i = 0; i < legs.Length; ++i)
                    {
                        token.ThrowIfCancellationRequested();
                        var leg = legs[i];
                        if (!Eligible(leg)) continue;
                        var goal = leg.PreviewDestination;
                        if (leg.ResolveDestinationHeight)
                        {
                            var floors = RemoteGround.Floors(cache.Path,cache.Header,cache.SeamTolerance,goal,token);
                            if (floors.Length != 1) continue;
                            goal = floors[0];
                        }
                        paths[i] = mesh.Measure(cache.Path,cache.Header,cache.SeamTolerance,leg.From,goal,token);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { Svc.Log.Debug(ex, "Unable to preview cached paths in T{Territory}", territory); }
                return paths;
            }, token);
        }
        return work is { IsCompletedSuccessfully: true } ? work.Result : null;

        bool Eligible(CoreTravelStep step) => step.CanPreviewPath(territory, local);

        async Task<RemoteWalkResult[]> LivePaths(TerritoryNavigation navigation, CoreTravelStep[] legs, CancellationToken token)
        {
            var paths = new RemoteWalkResult[legs.Length];
            for (int i = 0; i < legs.Length; ++i)
            {
                var leg = legs[i];
                if (!Eligible(leg)) continue;
                if (leg.WalkPreview is { } walk && walk.Matches(leg, navigation.Ground?.Current,
                    navigation.Ground?.CollisionVersion(), navigation.Restrictions, navigation.Ground?.Furniture?.Version))
                {
                    paths[i] = new(walk.Length) { Points = walk.Points };
                    continue;
                }
                var goal = leg.PreviewDestination;
                try
                {
                    uint exitId = i + 1 < legs.Length && navigation.Dive?.Divable(leg.From) == true
                        ? leg.SameZoneExitId(legs[i + 1]) : 0;
                    var waypoints = await Svc.Framework.RunOnFrameworkThread(async () =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!ReferenceEquals(current, navigation.CurrentMap)) throw new OperationCanceledException();
                        if (exitId != 0)
                            return await navigation.QueryPath(leg.From, leg.To, flying: true,
                                externalCancel: token, exitRangeId: exitId);
                        return await navigation.QueryOwnGroundPath(leg.From, goal,
                            leg.GroundMovement == GroundMovementMode.Flight, cancel: token, rideAround: leg.RideAround);
                    }).ConfigureAwait(false);
                    if (waypoints.Count == 0 || exitId == 0 && Vector3.DistanceSquared(waypoints[^1].Position, goal) > 9)
                    {
                        Svc.Log.Debug("No complete map path for leg {Leg} from {Start} to {Goal}", i, leg.From, goal);
                        continue;
                    }
                    var points = waypoints.Select(w => w.Position).Prepend(leg.From).ToArray();
                    float length = 0;
                    for (int j = 1; j < points.Length; ++j) length += Vector3.Distance(points[j-1],points[j]);
                    paths[i] = new(length) { Points = points };
                    Svc.Log.Debug("Local map leg {Leg} has {Count} points over {Length:F1} y", i, points.Length, length);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { Svc.Log.Debug(ex, "Unable to draw local route leg {Leg}", i); }
            }
            return paths;
        }
    }
}
