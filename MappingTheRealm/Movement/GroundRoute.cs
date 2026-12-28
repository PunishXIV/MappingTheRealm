using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Search;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace MappingTheRealm.Navigation.Movement;

public sealed class GroundRoute(int capacity) : List<Waypoint>(capacity)
{
    internal const float ArrivalHeightTolerance = 0.3f;
    internal const float TurnTolerance = .1f;
    internal const float FacingArrivalTolerance = 0.00025f;
    internal MeshSnapshot? Snapshot;
    internal object? FurnitureVersion { get; set; }
    internal float? ArrivalYaw;
    internal Vector3? GateDestination { get; set; }
    internal bool Ride { get; init; }
    internal bool SprintIsLastResort { get; set; }
    internal bool NeedsSprintWait(float cooldown)
    {
        if (cooldown <= 0) return true;
        var required = cooldown * GroundMovementMath.RunSpeed(true) + RouteCursor.PreparationDistance;
        var distance = 0f;
        for (var i = 0; i < Count; ++i)
        {
            if (i > 0)
            {
                var delta = this[i].Position - this[i - 1].Position;
                distance += new Vector2(delta.X, delta.Z).Length();
            }
            if (this[i].Transfer is { Plan.Sprint: true }) return distance < required;
        }
        return true;
    }
    private readonly CancellationToken lifetime;
    private readonly PointLocator? locator;

    internal Func<Vector3, float?>? Floor => locator is not { } mesh ? null : p =>
        mesh.Locate(p, 0.6f) is var poly && poly != PolyRef.None ? mesh.HeightAt(poly, p.X, p.Z) : null;

    internal bool Retired => lifetime.IsCancellationRequested;

    private GroundRoute(int capacity, MeshSnapshot source) : this(capacity) => (lifetime, locator) = (source.Lifetime, source.Locator);

    internal static GroundRoute FromWalk(in WalkRoute walk, MeshSnapshot snapshot, int extraCapacity = 0)
    {
        var path = new GroundRoute(walk.Points.Length + extraCapacity, snapshot);
        foreach (var point in walk.Points)
            path.Add(new(point));
        path.MarkLinks(walk.Transfers, snapshot);
        return path;
    }

    internal static GroundRoute FromPlan(in RouteResult route, MeshSnapshot snapshot, bool ride = false)
    {
        var path = new GroundRoute(route.Points.Length, snapshot) { Snapshot = snapshot, Ride = ride };
        foreach (var point in route.Points)
            path.Add(new(point));

        for (int i = 0; i < route.Transfers.Length; i++)
        {
            ref readonly var leg = ref route.Transfers[i];
            int at = leg.Takeoff;
            if (leg.Kind == TransferKind.Link || (uint)at >= (uint)path.Count || path[at].Transfer != null)
                continue;
            var transfer = new GroundTransfer(leg.Kind, route.Plans[i], route.Points[at + 1], leg.Tile, leg.Index);
            path[at] = path[at] with { Transfer = transfer };
        }
        path.MarkLinks(route.Transfers, snapshot);
        return path;
    }

    internal GroundRoute RoundTurns(MeshSnapshot mesh, int style, (Vector2 Min, Vector2 Max)[] blocked, CancellationToken token)
    {
        if (style == 0 || Count < 3 || ArrivalYaw.HasValue) return this;
        var locator = mesh.Locator;
        GroundRoute? result = null;
        int copied = 0;
        Waypoint[]? arc = null;
        for (int i = 1; i < Count - 1; ++i)
        {
            token.ThrowIfCancellationRequested();
            if (!Ordinary(i - 1) || !Ordinary(i) || !Ordinary(i + 1) || i >= 2 && !Ordinary(i - 2))
                continue;
            var corner = this[i].Position;
            var before = this[i - 1].Position - corner;
            var after = this[i + 1].Position - corner;
            var size = MathF.Min(style == 1 ? 2f : 4f, .35f * MathF.Min(before.Length(), after.Length()));
            if (size < .75f) continue;
            before = Vector3.Normalize(before);
            after = Vector3.Normalize(after);
            if (MathF.Abs(before.Y) > .3f || MathF.Abs(after.Y) > .3f ||
                Vector3.Dot(before, after) is < -.98f or > .5f) continue;
            for (; size >= .75f; size *= .6f)
            {
                var steps = 2 * (int)MathF.Ceiling(size / .7f);
                arc ??= new Waypoint[13];
                var samples = arc.AsSpan(0, steps + 1);
                if (!TryArc(samples, size, false) && !TryArc(samples, size, true)) continue;
                result ??= new(Count + steps, mesh) { Snapshot = Snapshot, Ride = Ride };
                result.AddRange(CollectionsMarshal.AsSpan(this)[copied..i]);
                result.AddRange(samples);
                copied = i + 1;
                break;
            }

            bool TryArc(Span<Waypoint> points, float trim, bool outside)
            {
                for (int j = 0; j < points.Length; ++j)
                {
                    float t = (float)j / (points.Length - 1), u = 1 - t;
                    float shift = outside ? 4 * u * u * t * t : 0;
                    var p = corner + trim * ((u * u - shift) * before + (t * t - shift) * after);
                    var poly = locator.Locate(p, .25f);
                    if (poly == PolyRef.None) return false;
                    p.Y = locator.HeightAt(poly, p.X, p.Z);
                    var last = j == 0 ? p : points[j - 1].Position;
                    if (GroundRoutes.CrossesChange(last, p, blocked)) return false;
                    int count = Math.Max(1, (int)MathF.Ceiling(Vector3.Distance(last, p) / .15f));
                    for (int k = 1; k <= count; ++k)
                    {
                        var q = Vector3.Lerp(last, p, (float)k / count);
                        if (locator.Locate(q, .15f) == PolyRef.None || !locator.ClearForTurn(q)) return false;
                    }
                    points[j] = new(p) { BlendGround = true };
                }
                return true;
            }
        }
        if (result == null) return this;
        result.AddRange(CollectionsMarshal.AsSpan(this)[copied..]);
        return result;

        bool Ordinary(int i) => this[i] is { Type: WaypointKind.Default, Transfer: null };
    }

    private void MarkLinks(PathTransfer[] transfers, MeshSnapshot snapshot)
    {
        if (snapshot.LinkAreas is not { } areas) return;
        foreach (ref readonly var leg in transfers.AsSpan())
        {
            if (leg.Kind != TransferKind.Link || !areas.TryGetValue((leg.Tile, leg.Index), out int area))
                continue;
            int at = leg.Takeoff;
            var kind = (WaypointKind)area;
            this[at] = this[at] with { Type = kind };
            this[at + 1] = this[at + 1] with { Type = kind | WaypointKind.Endpoint };
        }
    }
}

internal readonly record struct FailedTransfer(int Tile, int Index, TransferKind Kind, TransferKind PlanKind, Vector3 Takeoff,
    TransferOutcome Reason, DateTime FailedAt)
{
    internal bool Exhausted(int attempts) => attempts >= (Reason == TransferOutcome.FellBack ? 2 : 3);
}
