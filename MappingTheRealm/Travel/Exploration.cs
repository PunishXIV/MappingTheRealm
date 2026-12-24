using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MappingTheRealm;

internal sealed partial record ExploreZone
{
    internal unsafe byte[] Missing()
    {
        var manager = MapDiscoveryManager.Instance();
        if (manager == null || Svc.Objects.LocalPlayer == null) throw new InvalidOperationException("Discovery status unavailable.");
        var ids = new List<byte>();
        foreach (var region in Regions)
            if (!manager->IsMapRegionDiscovered(MapId, region.Id)) ids.Add(region.Id);
        return ids.ToArray();
    }
}

internal sealed partial class TravelHost
{
    internal Task ExploreAsync(ExploreZone zone, byte? only = null) =>
        ExploreAsync(Task.FromResult(zone), zone.Territory, only, UiOwner);

    internal Task ExploreAsync(Task<ExploreZone> catalog, uint territory, byte? only, string owner) =>
        RunRouteAsync(owner, "Explore", TerritoryLabels.ForLog(territory), async (nav, token) =>
        {
            var zone = await catalog.WaitAsync(token);
            if (only != null && !zone.Regions.Any(r => r.Id == only))
                throw new ArgumentOutOfRangeException(nameof(only), "Unknown region ID.");
            var attempted = new HashSet<ExploreBox>();
            var character = await Svc.Framework.RunOnFrameworkThread(() => Svc.PlayerState.ContentId).WaitAsync(token);
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var next = await Svc.Framework.RunOnFrameworkThread(() =>
                {
                    if (Svc.Objects.LocalPlayer is not { } player || Svc.PlayerState.ContentId != character || character == 0)
                        throw new InvalidOperationException("Character changed during exploration.");
                    var missing = zone.Missing();
                    var remaining = zone.Regions.Where(r => (only == null || r.Id == only) && missing.Contains(r.Id)).ToArray();
                    var candidates = remaining.SelectMany(r => r.Boxes.Take(5)).Where(b => !attempted.Contains(b));
                    var here = new Vector2(player.Position.X, player.Position.Z);
                    return (remaining.Length, Box: Svc.ClientState.TerritoryType == zone.Territory
                        ? candidates.MinBy(b => Vector2.DistanceSquared(here, new(b.Center.X, b.Center.Z)))
                        : candidates.FirstOrDefault());
                }).WaitAsync(token);
                if (next.Length == 0) return;
                if (next.Box == null) throw new InvalidOperationException($"{next.Length} regions still undiscovered. No more candidate positions.");
                attempted.Add(next.Box);
                var radius = Math.Min(next.Box.Size.X, next.Box.Size.Z) * 0.75f;
                if (radius <= 0) continue;
                try
                {
                    nav.RecordRouteActivity("Exploring region", $"{zone.Name}, {next.Length} remaining");
                    await nav.PathToAreaAsync(zone.Territory, next.Box.Center, radius, includeHeight: false, token);
                }
                catch (RouteExecutor.AreaRouteNotFoundException)
                {
                    nav.RecordRouteActivity("No approach inside discovery trigger", "Checking other triggers.");
                    continue;
                }
                await Task.Delay(1200, token);
            }
        });
}
