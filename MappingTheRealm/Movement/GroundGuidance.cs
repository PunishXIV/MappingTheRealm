using MappingTheRealm.Ground;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Transfers;
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace MappingTheRealm.Navigation.Movement;

internal sealed class GroundGuidance
{
    private readonly GroundSteering steering = new();
    private Vector3[] points = [];
    private int firstIndex;
    private int expectedIndex = -1;

    internal void Reset() => expectedIndex = -1;

    internal (Vector3 Aim, int Passed) Target(RouteCursor route, Vector3 position, GroundTransferController transfer)
    {
        if (!route.GroundLeg || route.Count == 0) return default;
        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        if (expectedIndex != route.Index)
        {
            Anchor(route, position, now);
            expectedIndex = route.Index;
        }

        if (transfer.HeavyDropInFlight) return (transfer.HeavyLandingAim, 0);
        if (transfer.Active || IsTransition(route[0].Type)) return (route[0].Position, 0);

        if (route.PrecisionExit && route.Previous is { } previous)
        {
            var corner = route[0].Position;
            var remaining = (corner - position) with { Y = 0 };
            if (remaining.LengthSquared() > Replay.NearMiss * Replay.NearMiss &&
                Vector3.Dot(remaining, corner - previous) > 0)
                return (corner, 0);
        }
        var (passed, aim) = steering.Update(position, now);
        var protect = route.Jump >= 0 && !transfer.IsExpired(route[route.Jump].Transfer);
        var limit = Math.Min(passed, protect ? route.Jump : route.Count - 1);
        var count = 0;
        while (count < limit && !IsTransition(route[count].Type) && route[count].Transfer is not { Plan.WalkOffDrop: > 0 }) ++count;
        if (count > 0) expectedIndex = protect ? -1 : route.Index + count;
        var index = route.Index + count;
        if (index > 0 && route.Source[index].Transfer?.Plan.Kind != TransferKind.Drop &&
            route.Source[index - 1].Transfer?.Plan.Kind == TransferKind.Drop)
            --index;
        var edge = route.Source[index];
        var approaching = index == route.Index + count;
        var radius = approaching ? 0.35f : 0.6f;
        if (index + 1 < route.Source.Count && edge.Transfer is { Plan.Kind: TransferKind.Drop, Plan.WalkOffDrop: 0 } drop &&
            edge.Position.Y - drop.Landing.Y > TransferGenerator.JumpDownLimit &&
            MathF.Abs(position.Y - edge.Position.Y) <= 0.6f &&
            Vector2.DistanceSquared(new(position.X, position.Z), new(edge.Position.X, edge.Position.Z)) <= radius * radius)
        {
            if (approaching)
            {
                ++count;
                expectedIndex = -1;
            }
            var direction = drop.Plan.Direction;
            aim = new(position.X + direction.X, drop.Landing.Y, position.Z + direction.Y);
        }
        return (aim, count);
    }

    private void Anchor(RouteCursor route, Vector3 position, double now)
    {
        var remaining = route.Remaining;
        var anchor = route.Previous ?? position;
        var offset = route.Index - firstIndex;
        var matches = (uint)offset < (uint)points.Length && Same(points[offset], anchor);
        var length = 0;
        foreach (ref readonly var point in remaining)
        {
            ++length;
            matches = matches && offset + length < points.Length && Same(points[offset + length], point.Position);
            if (point.Type == WaypointKind.Dive || point.Transfer is { Plan.WalkOffDrop: > 0 }) break;
        }
        if (matches && offset + length == points.Length - 1)
        {
            steering.ResumeAt(offset + 1, position, now);
            return;
        }

        firstIndex = route.Index;
        points = new Vector3[length + 1];
        points[0] = anchor;
        for (var i = 0; i < length; ++i) points[i + 1] = remaining[i].Position;
        steering.ResetAnchored(points, position, now);
    }

    private static bool Same(Vector3 a, Vector3 b) => a.AsVector128().AsInt32() == b.AsVector128().AsInt32();

    private static bool IsTransition(WaypointKind kind) => kind is WaypointKind.ClientPath
        or WaypointKind.ClientPathEnd or WaypointKind.Dive or WaypointKind.Surface;
}
