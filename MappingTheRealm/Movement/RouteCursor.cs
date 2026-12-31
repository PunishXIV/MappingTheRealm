using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Ground;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Navigation.Movement;

internal sealed class RouteCursor : IReadOnlyList<Waypoint>
{
    internal List<Waypoint> Source { get; }
    internal int Index { get; private set; }
    internal Vector3? Previous { get; private set; }
    internal bool IsGround { get; }
    internal bool Planar { get; init; }
    internal bool CanRetry { get; init; }
    internal bool AllowStallRetry { get; set; } = true;
    internal bool MustLand { get; init; }
    internal float? ArrivalYaw => (Source as GroundRoute)?.ArrivalYaw;
    internal Vector3? GateDestination => (Source as GroundRoute)?.GateDestination;
    internal Vector3 ReplanGoal => GateDestination ?? this[^1].Position;
    internal float Range { get; init; }
    internal bool Flat => Planar && !InVolume;
    internal bool RebuildPending { get; private set; }
    internal bool HasTransfers { get; }
    internal bool Diving { get; private set; }
    internal bool NeedsDiveReplan(Vector3 position) =>
        CanRetry && !Planar && Diving && Count > 1 && Surface < 0 &&
        this[0].Position.Y > position.Y && ReplanGoal.Y < position.Y;
    internal bool InVolume => Diving || Surface >= 0;
    internal bool GroundLeg => IsGround && !InVolume;
    internal bool PrecisionExit => GroundLeg && Index >= 2 && Count > 1 && this[0].Transfer == null &&
        Source[Index - 2].Transfer?.Plan.StandingDistance != null;
    private readonly int lastTakeoff = -1;
    internal bool NeedsJogRemoval => GroundLeg && Index <= lastTakeoff;
    internal bool RidesDrops => NeedsJogRemoval && Source is GroundRoute { Ride: true };
    internal bool RetiredGroundLeg => GroundLeg && Source is GroundRoute { Retired: true } && Count != 0;
    internal int Surface => Relative(surface);
    internal int Jump => Relative(jump);
    internal int Sprint => Relative(sprint);
    internal int HeavyDrop => heavyDrop < jump ? Relative(heavyDrop) : -1;

    internal int JumpPassage(Vector3 position, float tolerance)
    {
        if (!GroundLeg || Count < 4 || GateDestination.HasValue || ArrivalYaw.HasValue ||
            this[^2].Transfer is not { Tile: -1, Index: -1, Kind: TransferKind.Jump or TransferKind.WalkJump or TransferKind.StandingJump } ||
            Vector3.DistanceSquared(position, this[^1].Position) > tolerance * tolerance)
            return 2;
        for (var i = 2; i < Count; ++i)
            if (this[i].Type != WaypointKind.Default || i != Count - 2 && this[i].Transfer != null)
                return 2;
        return Count;
    }

    internal int DropPassage(GroundTransfer drop, Vector3 position, float tolerance)
    {
        var takeoff = Index > 0 && ReferenceEquals(Source[Index - 1].Transfer, drop) ? Index - 1 : Index;
        return takeoff + 1 < Source.Count && ReferenceEquals(Source[takeoff].Transfer, drop) &&
            Vector3.DistanceSquared(Source[takeoff + 1].Position, position) <= tolerance * tolerance
            ? takeoff + 2 - Index : 0;
    }

    private int surface, jump, heavyDrop, sprint;

    internal RouteCursor(List<Waypoint> source, bool ground)
    {
        Source = source;
        IsGround = ground;
        surface = jump = heavyDrop = sprint = source.Count;
        for (var i = source.Count - 1; i >= 0; --i)
        {
            var point = source[i];
            if (point.Type == WaypointKind.Surface) surface = i;
            if (point.Type == WaypointKind.Dive) surface = source.Count;
            if (point.Transfer is not { } transfer) continue;
            if (transfer.Plan.Kind != TransferKind.Drop || transfer.Tile == -1) HasTransfers = true;
            if (transfer.Plan.Sprint) sprint = i;
            if (i + 1 == source.Count) continue;
            if (lastTakeoff < 0 && transfer.Kind != TransferKind.Link) lastTakeoff = i;
            if (transfer.Plan.Kind != TransferKind.Drop) jump = i;
            else if (IsHeavy(i)) heavyDrop = i;
        }
    }

    private float DropDepth(int i) => Math.Max(Source[i].Transfer?.Plan.WalkOffDrop ?? 0,
        Source[i].Position.Y - Source[i + 1].Position.Y);

    internal const float HeavyDropHeight = 10;
    private bool IsHeavy(int i) => DropDepth(i) >= HeavyDropHeight;

    internal bool ExceedsDropLimit(Vector3 position, float limit)
    {
        if (!NeedsJogRemoval || float.IsPositiveInfinity(limit)) return false;
        for (var i = Index; i <= lastTakeoff && i + 1 < Source.Count; ++i)
            if (Source[i].Transfer is { Kind: not TransferKind.Link } &&
                Vector3.DistanceSquared(position, Source[i].Position) <= 9 && DropDepth(i) > limit)
                return true;
        return false;
    }
    private int Relative(int absolute) => absolute == Source.Count ? -1 : absolute - Index;
    internal ReadOnlySpan<Waypoint> Remaining => CollectionsMarshal.AsSpan(Source)[Index..];
    public int Count => Source.Count - Index;
    public Waypoint this[int index] => (uint)index < (uint)Count ? Source[Index + index] : throw new ArgumentOutOfRangeException(nameof(index));

    public IEnumerator<Waypoint> GetEnumerator()
    {
        for (var i = Index; i < Source.Count; ++i) yield return Source[i];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    internal void RecordRebuild(Vector3 from, IReadOnlyList<(Vector2 Min, Vector2 Max)> tiles)
    {
        if (CanRetry && !RebuildPending && CrossesChanges(from, tiles))
            RebuildPending = true;
    }

    internal bool ConsumeRebuild()
    {
        if (!RebuildPending) return false;
        RebuildPending = false;
        return Count != 0;
    }

    internal bool CrossesChanges(Vector3 from, IReadOnlyList<(Vector2 Min, Vector2 Max)> tiles)
    {
        if (tiles.Count == 0) return false;
        for (int i = Index; i < Source.Count; ++i)
        {
            var to = Source[i].Position;
            if (GroundRoutes.CrossesChange(from, to, tiles))
                return true;
            from = to;
        }
        return false;
    }

    internal void Advance(int count)
    {
        Previous = this[count - 1].Position;
        var end = Index + count;
        for (; Index < end; ++Index)
        {
            if (Source[Index].Type == WaypointKind.Dive)
            {
                Diving = true;
                surface = Index;
            }
            else if (Source[Index].Type == WaypointKind.Surface) Diving = false;
        }

        if (surface < Index)
        {
            surface = Index;
            while (surface < Source.Count && Source[surface].Type != WaypointKind.Surface)
            {
                if (Source[surface].Type == WaypointKind.Dive) { surface = Source.Count; break; }
                ++surface;
            }
        }
        if (sprint < Index)
        {
            sprint = Index;
            while (sprint < Source.Count && Source[sprint].Transfer is not { Plan.Sprint: true }) ++sprint;
        }
        if (jump < Index || heavyDrop < Index)
        {
            var findJump = jump < Index;
            var findDrop = heavyDrop < Index;
            if (findJump) jump = Source.Count;
            if (findDrop) heavyDrop = Source.Count;
            for (var i = Index; i + 1 < Source.Count && (findJump || findDrop); ++i)
            {
                if (Source[i].Transfer is not { } transfer) continue;
                if (transfer.Plan.Kind != TransferKind.Drop)
                {
                    if (findJump) { jump = i; findJump = false; }
                }
                else if (findDrop && IsHeavy(i)) { heavyDrop = i; findDrop = false; }
            }
        }
    }

    internal const float PreparationDistance = 10f;

    internal static float DistanceToTransfer(Vector3 position, ReadOnlySpan<Waypoint> path, float limit = float.PositiveInfinity)
    {
        var distance = 0f;
        foreach (ref readonly var point in path)
        {
            distance += Vector2.Distance(new(position.X, position.Z), new(point.Position.X, point.Position.Z));
            if (distance > limit) break;
            if (point.Transfer is { Kind: not TransferKind.Link }) return distance;
            position = point.Position;
        }
        return float.PositiveInfinity;
    }

    internal bool ShouldDismount(Vector3 position) =>
        NeedsJogRemoval && !RidesDrops && DistanceToTransfer(position, Remaining, PreparationDistance) <= PreparationDistance;

    internal bool InSprintRange(Vector3 position, out float distance)
    {
        distance = 0f;
        var index = Sprint;
        if (index < 0 || Index > 0 && Source[Index - 1].Transfer is { Plan.Kind: TransferKind.Drop }) return false;
        var previous = new Vector2(position.X, position.Z);
        foreach (ref readonly var point in Remaining[..(index + 1)])
        {
            if (point.Transfer is { Plan.Kind: TransferKind.Drop }) return false;
            var next = new Vector2(point.Position.X, point.Position.Z);
            distance += Vector2.Distance(previous, next);
            if (distance > PreparationDistance) return false;
            previous = next;
        }
        return distance <= PreparationDistance;
    }

    internal int InitialSkip(Vector3 position)
    {
        var path = Remaining;
        var passed = 0;
        while (passed + 1 < path.Length && path[passed].Type is WaypointKind.Default or WaypointKind.None or WaypointKind.Unlandable)
        {
            var a = path[passed].Position;
            var b = path[passed + 1].Position;
            var ab = new Vector2(b.X - a.X, b.Z - a.Z);
            var squared = ab.LengthSquared();
            var t = squared > 1e-6f ? Vector2.Dot(new(position.X - a.X, position.Z - a.Z), ab) / squared : 1;
            if (t <= 0) break;
            var closest = Vector3.Lerp(a, b, Math.Clamp(t, 0, 1));
            if (Vector2.Distance(new(position.X, position.Z), new(closest.X, closest.Z)) > 1.5f
                || MathF.Abs(position.Y - closest.Y) > 3) break;
            ++passed;
            if (t < 1) break;
        }
        return passed;
    }

    internal int RejoinOffset(Vector3 position, bool flat)
    {
        var path = Remaining;
        if (path.IsEmpty) return -1;

        var skip = -1;
        var best = float.MaxValue;
        var start = Previous ?? path[0].Position;
        for (var i = 0; i < path.Length; ++i)
        {
            ref readonly var end = ref path[i];
            var segment = end.Position - start;
            var delta = position - start;
            float fraction;
            if (flat)
            {
                var horizontal = new Vector2(segment.X, segment.Z);
                var squared = horizontal.LengthSquared();
                fraction = squared > 0 ? Math.Clamp(Vector2.Dot(new(delta.X, delta.Z), horizontal) / squared, 0, 1) : 0;
            }
            else
            {
                var squared = segment.LengthSquared();
                fraction = squared > 0 ? Math.Clamp(Vector3.Dot(delta, segment) / squared, 0, 1) : 0;
            }
            var offset = position - (start + fraction * segment);
            if (!flat || MathF.Abs(offset.Y) <= 3 && new Vector2(offset.X, offset.Z).Length() <= 3)
            {
                var distance = offset.Length();
                if (distance == 0) return i;
                if ((flat || distance <= 3) && distance < best) (best, skip) = (distance, i);
            }

            if (end.Transfer is { Plan.Kind: not TransferKind.Drop } or { Plan.WalkOffDrop: > 0 } ||
                end.Type is WaypointKind.Dive or WaypointKind.Surface ||
                IsGround && end.Type is WaypointKind.ClientPath or WaypointKind.ClientPathEnd) break;
            start = end.Position;
        }
        return skip;
    }

    internal Vector3 RidgeApproach(Vector3 edge, Vector2 direction)
    {
        if (Previous is not { } entry || entry.Y >= edge.Y) return edge;
        var offset = (entry - edge) with { Y = 0 };
        var forward = new Vector3(direction.X, 0, direction.Y);
        var along = offset - Vector3.Dot(offset, forward) * forward;
        return along.LengthSquared() < 0.035f * 0.035f ? edge :
            edge + Vector3.Normalize(along) * 0.025f - forward * 0.045f;
    }

    internal bool OnWalkOffApproach(Vector3 position, bool allowSlope) =>
        MathF.Abs(position.Y - this[0].Position.Y) <= 0.5f ||
        allowSlope && Previous is { } entry && DistanceToSegment(position, entry, this[0].Position) <= 0.5f;

    internal static float DistanceToSegment(Vector3 target, Vector3 current, Vector3 previous)
    {
        var segment = previous - current;
        var delta = target - current;
        if (Vector3.Dot(delta, segment) <= 0) return delta.Length();
        var length = segment.Length();
        if (length == 0) return delta.Length();
        var remaining = target - previous;
        return Vector3.Dot(remaining, segment) >= 0 ? remaining.Length() : Vector3.Cross(segment, delta).Length() / length;
    }
}
