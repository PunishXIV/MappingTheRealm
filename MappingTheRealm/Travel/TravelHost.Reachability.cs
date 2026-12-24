using MappingTheRealm.Navigation;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    internal Task<MappingNavigator> LoadNavigatorAsync() =>
        WithNavigatorAsync(UiOwner, (nav, _) => Task.FromResult(nav.TravelData), lifetime.Token, needsNavmesh: false);

    internal async Task CollectWalkReachabilityAsync(TerritoryNavigation manager, Action<int, int>? progress, CancellationToken cancellation)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        await WithNavigatorAsync(UiOwner, async (realm, token) =>
        {
            var nav = realm.TravelData;
            var territory = await Svc.Framework.Run(() => Svc.ClientState.TerritoryType);
            if (!await Svc.Framework.Run(() => manager.IsCurrentMeshReady))
                throw new InvalidOperationException("Load the current territory navmesh before collecting walk reachability.");
            var anchors = nav.MovementProviders.OfType<WalkProvider>().First().WorldAnchors.GetValueOrDefault(territory);
            var sources = anchors?.Where(node => node.Type == NodeType.PopRange).ToArray() ?? [];
            var destinations = anchors?.Where(node => node.Type != NodeType.PopRange).ToArray() ?? [];
            if (sources.Length == 0 || destinations.Length == 0)
                throw new InvalidOperationException("This territory has no walk connections to collect.");

            var results = new List<(TerritoryNode From, TerritoryNode To, float? Distance)>();
            var total = sources.Length * destinations.Length;
            var done = 0;
            foreach (var from in sources)
            foreach (var to in destinations)
            {
                token.ThrowIfCancellationRequested();
                if (!await Svc.Framework.Run(() => manager.IsCurrentMeshReady &&
                    Svc.ClientState.TerritoryType == territory))
                    throw new InvalidOperationException("The territory changed during walk reachability collection.");
                float? best = null;
                foreach (var startCandidate in WalkReachabilityData.GetSnapCandidates(from, nav))
                {
                    var start = manager.SnapToMesh(startCandidate) ?? startCandidate;
                    foreach (var endCandidate in WalkReachabilityData.GetSnapCandidates(to, nav))
                    {
                        var crystal = to.Type is NodeType.Aetheryte or NodeType.Aethernet;
                        var end = crystal ? endCandidate : manager.SnapToMesh(endCandidate) ?? endCandidate;
                        var path = await manager.QueryPathBasic(start, end, false,
                            externalCancel: token, interactionApproach: crystal);
                        if (path.Count == 0) continue;
                        var length = Vector3.Distance(start, path[0]);
                        for (var i = 1; i < path.Count; ++i)
                            length += Vector3.Distance(path[i - 1], path[i]);
                        best = MathF.Max(length, 0.01f);
                        break;
                    }
                    if (best.HasValue) break;
                }
                results.Add((from, to, best));
                progress?.Invoke(++done, total);
            }

            token.ThrowIfCancellationRequested();
            if (!await Svc.Framework.Run(() => manager.IsCurrentMeshReady && Svc.ClientState.TerritoryType == territory))
                throw new InvalidOperationException("The territory changed during walk reachability collection.");
            nav.UpdateReachability(territory, WalkReachabilityData.Collect(results));
        }, linked.Token);
    }

    internal Task FlipWalkReachabilityAsync(uint territory, TerritoryNode from, TerritoryNode to) =>
        WithNavigatorAsync(UiOwner, (realm, _) =>
        {
            var nav = realm.TravelData;
            nav.UpdateReachability(territory, nav.WalkReachability.Flip(territory, from, to));
            return Task.CompletedTask;
        }, lifetime.Token);
}
