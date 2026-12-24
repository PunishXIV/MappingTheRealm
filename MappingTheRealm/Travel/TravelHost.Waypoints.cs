using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.Ground.Search;
using MappingTheRealm.WorldTravel.Enums;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    internal Task TravelViaAsync(uint territory, Vector3[] stops, int? ward) =>
        RunRouteAsync(UiOwner, "Travel via waypoints", $"{TerritoryLabels.ForLog(territory)} {stops[^1]}", async (nav, token) =>
        {
            for (int i = 0; i < stops.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                nav.RecordRouteActivity($"Stop {i + 1} of {stops.Length}", stops[i].ToString());
                if (ward is { } number) await nav.PathToHousingAsync(territory, stops[i], number, token);
                else await nav.PathToAsync(territory, stops[i], token);
            }
        });

    internal Task<(CoreTravelStep[] Steps, int[] Ends)> PreviewViaAsync(uint territory, Vector3[] stops, CancellationToken token, int? ward) =>
        WithNavigatorAsync(UiOwner, async (nav, ct) =>
        {
            var start = await Svc.Framework.RunOnFrameworkThread(() => (
                Local: Svc.ClientState.TerritoryType == territory,
                Position: Svc.Objects.LocalPlayer?.Position ?? throw new InvalidOperationException("Player unavailable."))).WaitAsync(ct);
            var steps = new List<CoreTravelStep>();
            var ends = new int[stops.Length];
            var mesh = new RemoteGround();
            for (int i = 0; i < stops.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var to = stops[i];
                var from = i == 0 ? start.Position : stops[i - 1];
                if (i == 0 || start.Local || ward.HasValue)
                {
                    var leg = await nav.PreviewRouteAsync(territory, to, ct, i == 0 ? null : from, ward);
                    if (leg.Length == 0 && (i == 0 && !start.Local || Vector3.DistanceSquared(from, to) >= 1))
                        throw new InvalidOperationException($"No route to stop {i + 1}.");
                    steps.AddRange(leg);
                }
                else
                {
                    var measured = await Task.Run(() => localNavigation.Ground?.RemoteCache(territory, ct) is { } cache
                        ? mesh.Measure(cache.Path, cache.Header, cache.SeamTolerance, from, to, ct).Length : null, ct);
                    if (measured == null) throw new InvalidOperationException($"No cached walk to stop {i + 1}. Recheck after entering this zone.");
                    steps.Add(new(territory, from, territory, to, null, TravelMode.Walk, measured.Value / 6f, ""));
                }
                ends[i] = steps.Count;
            }
            return (steps.ToArray(), ends);
        }, token);
}
