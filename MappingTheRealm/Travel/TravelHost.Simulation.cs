using System;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    private async Task<string> SimulateAsync(string? caller, uint territory, Vector3 point, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfZero(territory);
        if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z))
            throw new ArgumentException("Expected finite coordinates.", nameof(point));
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var ct = request.Token;
        var stops = await Transport.WaitAsync(ct);
        return await WithNavigatorAsync(caller, async (nav, cancel) =>
        {
            var steps = await nav.PreviewRouteAsync(territory, point, cancel);
            return await Svc.Framework.RunOnFrameworkThread(() =>
            {
                cancel.ThrowIfCancellationRequested();
                bool here = Svc.ClientState.TerritoryType == territory && Svc.Objects.LocalPlayer is { } player &&
                    Vector3.DistanceSquared(player.Position, point) < 1;
                string status = steps.Length > 0 ? "Route" : here ? "AtDestination" : "NoRoute";
                return JsonSerializer.Serialize(new
                {
                    Status = status,
                    Reason = status == "NoRoute" ? "No route with current access, movement policy and loaded navigation data." : null,
                    EstimatedSeconds = steps.Sum(s => s.Cost),
                    Gil = steps.Sum(s => (decimal)s.GilCost),
                    Steps = steps.Select(s => new
                    {
                        s.FromTerritoryId, From = Coordinates(s.From), s.ToTerritoryId, To = Coordinates(s.PreviewDestination),
                        Mode = s.Mode == TravelMode.Walk ? s.GroundMovement.ToString() : s.Mode.ToString(),
                        s.MetadataId, Seconds = s.Cost, Gil = s.GilCost
                    }),
                    Requirements = steps.SelectMany(s => Requirements(s, stops)).Distinct().Select(r => new
                    {
                        r.Kind, r.Name, r.Territory, r.Id, r.Level, r.Quests, r.All, Unlocked = r.Unlocked()
                    })
                });
            }).WaitAsync(cancel);
        }, ct);
    }

    private static float[] Coordinates(Vector3 p) => [p.X, p.Y, p.Z];

    private static System.Collections.Generic.IEnumerable<TransportStop> Requirements(CoreTravelStep step, TransportStop[] stops)
    {
        var ids = step.MetadataId.Split(':');
        _ = uint.TryParse(ids[0], out var first);
        return step.Mode switch
        {
            TravelMode.Walk when step.GroundMovement == GroundMovementMode.Flight =>
                stops.Where(s => s.Kind == "Flight" && s.Territory == step.ToTerritoryId),
            TravelMode.Warp => stops.Where(s => s.Kind == "Passage" && s.Territory == step.FromTerritoryId && s.Id == first),
            TravelMode.Teleport => stops.Where(s => s.Kind == "Aetheryte" && s.Id == first),
            TravelMode.Aethernet when ids is [_, var id, "aetheryte" or "aethernet"] && uint.TryParse(id, out var end) =>
                stops.Where(s => s.Kind is "Aetheryte" or "Shard" && (s.Id == first || s.Id == end)),
            TravelMode.ChocoboPorter => stops.Where(s => s.Kind == "Porter" && s.Position is { } p &&
                (s.Territory == step.FromTerritoryId && Vector3.DistanceSquared(p, step.From) < 4 ||
                 s.Territory == step.ToTerritoryId && Vector3.DistanceSquared(p, step.To) < 4)),
            _ => []
        };
    }
}
