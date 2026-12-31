using System.Numerics;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Scene;

namespace MappingTheRealm.Transfers;

public sealed partial class TransferGenerator
{
    public static float PressSpeed(float fromRest) => MathF.Sqrt(2 * 30f * fromRest);

    private float LaunchSpeed(TransferKind kind, float fromRest)
    {
        if (kind != TransferKind.StandingJump)
            return kind == TransferKind.WalkJump ? WalkSpeed : physics.RunSpeed;
        var step = physics.RunAcceleration * Dt;
        var pressed = fromRest > 0 ? MathF.Ceiling(PressSpeed(fromRest) / step - 1e-3f) : 0;
        return MathF.Min(physics.RunSpeed, step * (pressed + MathF.Ceiling(physics.WindUp / Dt)));
    }

    private float Reach(float dh) => JumpReach(physics, bodyParams, dh);
    private float SprintReach(float dh) => JumpReach(sprintPhysics, bodyParams, dh);

    public static float JumpReach(JumpPhysics physics, BodyParams bodyParams, float dh)
    {
        var air = physics.FallTime(physics.JumpSpeed, dh);
        return air < 0 ? -1 : WindUpReach + physics.RunSpeed * air + bodyParams.Radius;
    }

    public static float JumpReachLimit(JumpPhysics physics, BodyParams bodyParams, float minimumRise)
    {
        if (!(physics.Gravity > 0 && physics.MaxFallSpeed > 0 && physics.JumpSpeed >= 0 &&
            physics.RunSpeed >= 0 && bodyParams.Radius >= 0))
            return float.PositiveInfinity;
        var cap = (physics.JumpSpeed + physics.MaxFallSpeed) / physics.Gravity;
        var terminal = cap + (physics.Height(cap, physics.JumpSpeed) - minimumRise) / physics.MaxFallSpeed;
        return WindUpReach + physics.RunSpeed * MathF.Max(cap, terminal) + bodyParams.Radius;
    }

    private static (Vector2 Point, float Height, bool Inside) Nearest(NavTile tile, int q, Vector2 p)
    {
        var n = tile.EdgeCount(q);
        var inside = true;
        (Vector2 Point, float Height) best = default;
        var bestDistance = float.MaxValue;
        for (var e = 0; e < n; e++)
        {
            int va = tile.VertexOf(q, e), vb = tile.VertexOf(q, e + 1);
            var (a, b) = (new Vector2(tile.X[va], tile.Z[va]), new Vector2(tile.X[vb], tile.Z[vb]));
            var ab = b - a;
            if (ab.X * (p.Y - a.Y) - ab.Y * (p.X - a.X) < 0)
                inside = false;
            var t = Math.Clamp(Vector2.Dot(p - a, ab) / MathF.Max(ab.LengthSquared(), 1e-12f), 0, 1);
            var c = a + ab * t;
            var distance = Vector2.DistanceSquared(p, c);
            if (distance < bestDistance)
                (bestDistance, best) = (distance, (c, tile.Y[va] + (tile.Y[vb] - tile.Y[va]) * t));
        }
        return (best.Point, best.Height, inside);
    }

    private static (Vector2 Point, float Height, float SourceY, float Distance) NearestBoundary(Vector3 from, Vector3 to, NavTile tile, int poly)
    {
        var a = new Vector2(from.X, from.Z);
        var ab = new Vector2(to.X - from.X, to.Z - from.Z);
        var abLength = MathF.Max(ab.LengthSquared(), 1e-12f);
        var best = float.MaxValue;
        var point = Vector2.Zero;
        var height = 0f;
        var sourceY = 0f;
        for (var e = 0; e < tile.EdgeCount(poly); e++)
        {
            var va = tile.VertexOf(poly, e);
            var vb = tile.VertexOf(poly, e + 1);
            var c = new Vector2(tile.X[va], tile.Z[va]);
            var cd = new Vector2(tile.X[vb] - tile.X[va], tile.Z[vb] - tile.Z[va]);
            var cdLength = MathF.Max(cd.LengthSquared(), 1e-12f);
            Consider(0, Math.Clamp(Vector2.Dot(a - c, cd) / cdLength, 0, 1));
            Consider(1, Math.Clamp(Vector2.Dot(a + ab - c, cd) / cdLength, 0, 1));
            Consider(Math.Clamp(Vector2.Dot(c - a, ab) / abLength, 0, 1), 0);
            Consider(Math.Clamp(Vector2.Dot(c + cd - a, ab) / abLength, 0, 1), 1);
            var denominator = ab.X * cd.Y - ab.Y * cd.X;
            if (MathF.Abs(denominator) > 1e-12f)
            {
                var difference = c - a;
                var s = (difference.X * cd.Y - difference.Y * cd.X) / denominator;
                var t = (difference.X * ab.Y - difference.Y * ab.X) / denominator;
                if (s is >= 0 and <= 1 && t is >= 0 and <= 1)
                    Consider(s, t);
            }

            void Consider(float s, float t)
            {
                var target = c + cd * t;
                var distance = Vector2.DistanceSquared(a + ab * s, target);
                if (distance >= best)
                    return;
                best = distance;
                point = target;
                height = tile.Y[va] + (tile.Y[vb] - tile.Y[va]) * t;
                sourceY = from.Y + (to.Y - from.Y) * s;
            }
        }
        return (point, height, sourceY, MathF.Sqrt(best));
    }

    private static Vector2 Rotate(Vector2 v, float angle)
    {
        var (sin, cos) = MathF.SinCos(angle);
        return new(v.X * cos - v.Y * sin, v.X * sin + v.Y * cos);
    }

    private static Vector2 Facing(List<Edge> edges, Vector2 at, Vector2 outward)
    {
        var sum = Vector2.Zero;
        foreach (var (_, _, a, b, normal) in edges)
        {
            var mid = new Vector2(a.X + b.X, a.Z + b.Z) * 0.5f;
            if (Vector2.DistanceSquared(mid, at) <= 1 && Vector2.Dot(normal, outward) > 0)
                sum += normal * Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
        }
        return sum.LengthSquared() > 1e-6f ? Vector2.Normalize(sum) : outward;
    }

    public bool Validate(TransferKind kind, Vector3 takeoff, Vector3 landing, Vector2 direction, float rest = 0) =>
        Error(kind, rest, takeoff, landing, direction, ValidationRates) is not null;

    public JumpPlan? Fit(TransferKind kind, float rest, Vector3 takeoff, Vector3 landing, Vector2 direction,
        float[]? rates = null, bool fromRestOnly = false)
    {
        var plan = FitCore(kind, rest, takeoff, landing, direction, rates, fromRestOnly);
        if (plan is not null)
            return plan;
        extended = true;
        try { return FitCore(kind, rest, takeoff, landing, direction, rates, fromRestOnly); }
        finally { extended = false; }
    }

    private JumpPlan? FitCore(TransferKind kind, float rest, Vector3 takeoff, Vector3 landing, Vector2 direction,
        float[]? rates, bool fromRestOnly)
    {
        rates ??= ValidationRates;
        if (kind == TransferKind.Drop && !fromRestOnly)
        {
            if (Error(kind, 0, takeoff, landing, direction, rates) is not { } dropError)
                return null;
            if (takeoff.Y - landing.Y > JumpDownLimit)
            {
                const float turn = MathF.PI / 45;
                var left = Rotate(direction, turn);
                var right = Rotate(direction, -turn);
                float[] checks = rates == ValidationRates ? rates : [.. rates, .. ValidationRates];
                var l = Error(kind, 0, takeoff, landing, left, checks);
                var r = Error(kind, 0, takeoff, landing, right, checks);
                if (l is { } leftError && r is null)
                    return new(kind, 0, leftError, left);
                if (r is { } rightError && l is null)
                    return new(kind, 0, rightError, right);
            }
            return new(kind, 0, dropError, direction);
        }
        _ = rates[0];
        (JumpPlan Plan, bool Bumped)? best = null;
        foreach (var turn in FitTurns)
        {
            var turned = Rotate(direction, turn);
            for (var variant = -1; variant < (kind == TransferKind.SprintJump ? 0 : JumpVariants.Length); variant++)
            {
                var (k, r) = variant < 0 ? (kind, rest) : JumpVariants[variant];
                if (fromRestOnly && k != TransferKind.StandingJump)
                    continue;
                if (variant >= 0 && k == kind && BitConverter.SingleToInt32Bits(r) == BitConverter.SingleToInt32Bits(rest))
                    continue;
                if (Replays(k, r, takeoff, landing, turned, rates, uneven: true) is ({ } error, var bumped)
                    && (best is not { } b || (b.Bumped && !bumped) || (b.Bumped == bumped && error < b.Plan.LandingError - 0.01f)))
                    best = (new(k == TransferKind.SprintJump ? TransferKind.Jump : k, r, error, turned,
                        Sprint: k == TransferKind.SprintJump), bumped);
            }
        }
        if (best is { Plan: var climb, Bumped: true } &&
            (climb.Kind == TransferKind.StandingJump || kind == TransferKind.WalkJump &&
                Vector2.Distance(new(takeoff.X, takeoff.Z), new(landing.X, landing.Z)) <= bodyParams.Radius) &&
            landing.Y > takeoff.Y + bodyParams.StepHeight && UnderOverhang(takeoff, climb.Direction) &&
            ClearLaunch(climb with { Kind = TransferKind.StandingJump }, takeoff, landing, rates, fromRestOnly) is { } clear)
            return clear;
        if (best?.Plan is { Kind: TransferKind.StandingJump, Rest: > 0 } uphill &&
            landing.Y - takeoff.Y < physics.Apex - BodyQueries.FringeSag &&
            body.GroundSphereSupport(takeoff, BodyQueries.FringeSag, out var support) &&
            support < takeoff.Y - Replay.NearMiss && landing.Y - support >= physics.Apex - BodyQueries.FringeSag &&
            Ground(takeoff, uphill.Direction, -uphill.Rest, held: true) is { } start &&
            body.Clear(start) && body.SweepClear(start, takeoff))
            return uphill with { StandingDistance = uphill.Rest };
        if (best?.Plan is not { Kind: TransferKind.StandingJump } jump ||
            landing.Y - takeoff.Y < physics.Apex - Replay.NearMiss || body.NearestSupport(landing, Replay.NearMiss, out _))
            return best?.Plan;

        var gap = Vector2.Distance(new(takeoff.X, takeoff.Z), new(landing.X, landing.Z));
        var launch = MathF.Min(physics.RunSpeed, gap * physics.Gravity / physics.JumpSpeed);
        var back = jump.Rest;
        foreach (var (candidate, distance) in JumpVariants)
        {
            if (candidate != TransferKind.StandingJump || distance < jump.Rest || LaunchSpeed(candidate, distance) < launch)
                continue;
            back = distance;
            break;
        }
        back += launch * MathF.Max(0, Dt - 1 / rates[0]) * 0.5f;
        return Ground(takeoff, jump.Direction, -back) is { } stop && body.Clear(stop) && body.SweepClear(stop, takeoff)
            && !WallBehind(takeoff, stop)
            ? jump with { StandingDistance = back } : jump;
    }

    private bool UnderOverhang(Vector3 feet, Vector2 direction)
    {
        var end = feet + new Vector3(direction.X, 0, direction.Y) * WindUpReach;
        return body.SweepFirstHit(feet, end, 0, out _, out var normal, out _) && normal.Y < 0;
    }

    private JumpPlan? ClearLaunch(JumpPlan plan, Vector3 takeoff, Vector3 landing, float[] rates, bool retry)
    {
        JumpPlan? first = null;
        ReadOnlySpan<float> offsets = [0.4f, 0.35f, 0.3f, 0.25f, 0.2f, 0.15f, 0.1f];
        foreach (var back in offsets)
        {
            if (Ground(takeoff, plan.Direction, -back, held: true) is not { } stop ||
                MathF.Abs(stop.Y - takeoff.Y) > Replay.NearMiss || !body.Clear(stop) || !body.SweepClear(stop, takeoff)
                || WallBehind(takeoff, stop))
                continue;
            var result = ValidateRates(ActiveReplay, plan.Kind, stop, 0, landing, plan.Direction, rates, true,
                maxError: SampledLandingTolerance);
            if (result.Error is not { } error) continue;
            var candidate = plan with { Rest = 0, StandingDistance = back, LandingError = error };
            if (!retry || first.HasValue) return candidate;
            first = candidate;
        }
        return first;
    }

    private float? Error(TransferKind kind, float rest, Vector3 takeoff, Vector3 landing, Vector2 direction, float[] rates, bool uneven = false,
        float reserve = DepthReserve) => Replays(kind, rest, takeoff, landing, direction, rates, uneven, reserve).Error;

    private (float? Error, bool Bumped) Replays(TransferKind kind, float rest, Vector3 takeoff, Vector3 landing, Vector2 direction, ReadOnlySpan<float> rates,
        bool uneven = false, float reserve = DepthReserve, float worst = 0, bool bumped = false,
        float maxError = LandingTolerance)
    {
        if (worst > maxError)
            return (null, false);
        var replay = ActiveReplay;
        if (rates.Length == 0)
            return (worst, bumped);
        if (ReplayStart(kind, takeoff, direction, rest, null, out var runUp) is not { } start)
        {
            trace.Reset();
            return (null, false);
        }
        return ValidateRates(replay, kind, start, runUp, landing, direction, rates, uneven, reserve,
            worst, bumped, maxError, kind == TransferKind.Drop ? takeoff.Y - landing.Y + reserve : null);
    }

    private (float? Error, bool Bumped) ValidateRates(Replay replay, TransferKind kind, Vector3 start, float runUp,
        Vector3 landing, Vector2 direction, ReadOnlySpan<float> rates, bool uneven, float reserve = DepthReserve,
        float worst = 0, bool bumped = false, float maxError = LandingTolerance, float? dropDepth = null)
    {
        foreach (var fps in rates)
        foreach (var frame in uneven && kind == TransferKind.StandingJump ? UnevenFrames : EvenFrames)
        {
            var result = ReplayFrom(replay, kind, start, runUp, direction, frame / fps, reserve,
                dropDepth,
                kind == TransferKind.Drop ? null : landing);
            var error = result is { Outcome: ReplayOutcome.Landed } r ? Vector3.Distance(r.Landing, landing) : float.MaxValue;
            if (error > LandingTolerance && kind == TransferKind.Drop && trace.PassesOnFoot(landing, LandingTolerance))
                error = LandingTolerance;
            if (error > maxError || trace.LeavesSolid(result.Landing) || result.UnsafeNearMiss)
                return (null, false);
            (worst, bumped) = (MathF.Max(worst, error), bumped || result.HeldInAir);
        }
        return (worst, bumped);
    }

    private ReplayResult? Simulate(Replay replay, TransferKind kind, Vector3 takeoff, Vector2 direction, float dt, float reserve = 0, float rest = 0,
        Vector3? standing = null, float? dropDepth = null, Vector3? goal = null)
    {
        if (ReplayStart(kind, takeoff, direction, rest, standing, out var runUp) is { } start)
            return ReplayFrom(extended ? extendedReplay : replay, kind, start, runUp, direction, dt, reserve, dropDepth, goal);
        trace.Reset();
        return null;
    }

    private Vector3? ReplayStart(TransferKind kind, Vector3 takeoff, Vector2 direction, float rest, Vector3? standing, out float runUp)
    {
        if (kind == TransferKind.StandingJump)
        {
            runUp = rest;
            return (standing ?? (rest > 0 ? Ground(takeoff, direction, -rest, held: true) : takeoff)) is { } from && body.Clear(from)
                && !WallBehind(takeoff, from) ? from : null;
        }
        var start = Ground(takeoff, direction, -RunUp);
        runUp = RunUp;
        if (extended && kind is (TransferKind.Jump or TransferKind.SprintJump) && start is null)
        {
            start = Ground(takeoff, direction, -0.4f);
            runUp = 0.4f;
        }
        if ((start ?? (kind == TransferKind.Drop ? takeoff : null)) is not { } runStart || !body.Clear(runStart)
            || WallBehind(takeoff, runStart))
            return null;
        return runStart;
    }

    // Walls block from the front only, so a run-up that starts behind one passes through it and the jump falls back
    // to the far side. Nobody at the takeoff can walk to such a start.
    private bool WallBehind(Vector3 takeoff, Vector3 start) => !GroundLimits.Disabled && body.WallBetween(takeoff, start);

    private ReplayResult ReplayFrom(Replay replay, TransferKind kind, Vector3 runStart, float runUp, Vector2 direction,
        float dt, float reserve, float? dropDepth, Vector3? goal)
    {
        var pathFrames = trace.Reset();
        return kind switch
        {
            TransferKind.StandingJump => replay.Simulate(runStart, direction, 0, physics.RunSpeed, runUp, jump: true, dt,
                JumpDownLimit + reserve, trace: pathFrames, pressSpeed: PressSpeed(runUp), goal: goal, goalTolerance: LandingTolerance),
            TransferKind.Drop => replay.Simulate(runStart, direction, physics.RunSpeed, physics.RunSpeed, 0, jump: false, dt,
                dropDepth ?? DropDepthToCollisionFloor(runStart.Y) + DepthReserve, trace: pathFrames),
            TransferKind.WalkJump => replay.Simulate(runStart, direction, WalkSpeed, WalkSpeed, RunUp, jump: true, dt, JumpDownLimit + reserve, trace: pathFrames,
                goal: goal, goalTolerance: LandingTolerance),
            TransferKind.SprintJump => replay.Simulate(runStart, direction, JumpPhysics.SprintSpeed, JumpPhysics.SprintSpeed,
                runUp, jump: true, dt, JumpDownLimit + reserve, trace: pathFrames, goal: goal, goalTolerance: LandingTolerance),
            _ => replay.Simulate(runStart, direction, physics.RunSpeed, physics.RunSpeed, runUp, jump: true, dt, JumpDownLimit + reserve, trace: pathFrames,
                goal: goal, goalTolerance: LandingTolerance),
        };
    }

    private (int, Vector3, Vector3, long, Vector2, TransferKind, float, float)? Drop(Replay replay, PointLocator locator, int poly, Vector3 takeoff,
        Vector2 direction, bool aimed = false)
    {
        if (BuildProfile.Current is { } profile) { profile.DropCalls++; profile.DropByStage[(int)profile.Phase]++; profile.SourcePoly = poly; }
        if (!(aimed || Below(takeoff, direction)) || Simulate(replay, TransferKind.Drop, takeoff, direction, Dt) is not { } result)
            return null;
        if (result.Outcome != ReplayOutcome.Landed || takeoff.Y - result.Landing.Y < MinDrop)
            return null;
        return Keep(locator, poly, takeoff, result.Landing, direction, TransferKind.Drop, DropPenalty, 0) is { } kept && !trace.LeavesSolid(result.Landing)
            ? kept : null;
    }

    private (int, Vector3, Vector3, long, Vector2, TransferKind, float, float)? Jump(Replay replay, PointLocator locator, int poly, Vector3 takeoff,
        Vector2 direction, EdgeKind kind, TransferKind jumpKind, float rest, float back, bool slope = false)
    {
        if (BuildProfile.Current is { } profile) { profile.JumpCalls++; profile.JumpByStage[(int)profile.Phase]++; profile.JumpKindCalls[(int)jumpKind]++; profile.SourcePoly = poly; }
        var (windUp, penalty) = jumpKind switch
        {
            TransferKind.WalkJump => (WalkSpeed * physics.WindUp, WalkJumpPenalty),
            TransferKind.StandingJump => (MathF.Sqrt(2 * physics.RunAcceleration * rest) * physics.WindUp, StandingJumpPenalty),
            TransferKind.SprintJump => (JumpPhysics.SprintSpeed * physics.WindUp, SprintJumpPenalty),
            _ => (WindUpReach, JumpPenalty),
        };
        var behind = (kind == EdgeKind.Ledge ? 0 : windUp) + back;
        var trigger = behind > 0 ? Ground(takeoff, direction, -behind, slope: slope) ?? (back > 0 ? Ground(takeoff, direction, -back, slope: slope) : takeoff) : takeoff;
        if (trigger is not { } from || Simulate(replay, jumpKind, from, direction, Dt, 0, rest) is not { Outcome: ReplayOutcome.Landed } result
            || result.Landing.Y - from.Y > JumpUpLimit)
            return null;
        return Keep(locator, poly, from, result.Landing, direction, jumpKind, penalty, rest) is { } kept && !trace.LeavesSolid(result.Landing)
            ? kept : null;
    }

    private static float[] Backs(TransferKind kind, EdgeKind edge, bool toward) => kind != TransferKind.StandingJump ? Straight
        : edge == EdgeKind.Ledge || !toward ? ShortBacks : LongBacks;

    public static bool PressedInWater(BodyQueries body, TransferKind kind, Vector3 takeoff)
    {
        ArgumentNullException.ThrowIfNull(body);
        return kind is not (TransferKind.Drop or TransferKind.Link) && InWater(body, takeoff);
    }

    public static bool InWater(BodyQueries body, Vector3 feet)
    {
        ArgumentNullException.ThrowIfNull(body);
        return MaterialRules.Swims(body.Soup.MaterialBits) && body.StandingTriangle(feet, 0.3f, out var triangle) &&
            MaterialRules.Swims(body.Soup.Material[triangle]);
    }

    public Vector3? DropLanding(Vector3 takeoff, Vector2 direction, float maxDrop, float fps) =>
        Simulate(ActiveReplay, TransferKind.Drop, takeoff, direction, 1 / fps, dropDepth: maxDrop)
            is { Outcome: ReplayOutcome.Landed, UnsafeNearMiss: false } result && !trace.LeavesSolid(result.Landing)
            ? result.Landing : null;

    private (int, Vector3, Vector3, long, Vector2, TransferKind, float, float)? Keep(PointLocator locator, int poly, Vector3 takeoff, Vector3 landing,
        Vector2 direction, TransferKind kind, float penalty, float rest)
    {
        if (PressedInWater(body, kind, takeoff) || body.Soup.Limits?.LeavesExit(takeoff, landing) == true)
            return null;
        var landingRef = locator.Locate(landing, 0.3f);
        if (landingRef == PolyRef.None && locator.Nearest(landing, new(0.6f, 0.6f), 0.3f, out var near, out var point))
            (landingRef, landing) = (near, point);
        var horizontal = Vector2.Distance(new(takeoff.X, takeoff.Z), new(landing.X, landing.Z));
        if (landingRef == PolyRef.None || landingRef == PolyRef.Make(0, poly) || (horizontal < 0.3f && landing.Y - takeoff.Y <= bodyParams.StepHeight))
            return null;
        return (poly, takeoff, landing, landingRef, direction, kind, horizontal + penalty, rest);
    }

    private Vector3? Ground(Vector3 from, Vector2 direction, float distance, bool held = false, bool slope = false)
    {
        var p = new Vector3(from.X + direction.X * distance, from.Y, from.Z + direction.Y * distance);
        return body.HighestSupport(p, bodyParams.StepHeight, out var h)
            || (slope && body.NearestSupport(p, bodyParams.StepHeight + MathF.Abs(distance) * (float)Math.Tan(bodyParams.MaxSlope), out h))
            || (held && body.HeldPastEdge(p, scratch, out h)) ? p with { Y = h } : null;
    }

    private Vector3? Inside(Vector3 edgePoint, Vector2 outward)
    {
        foreach (var inset in Insets)
        {
            var inside = new Vector3(edgePoint.X - outward.X * inset, edgePoint.Y, edgePoint.Z - outward.Y * inset);
            if (body.HighestSupport(inside, bodyParams.StepHeight, out var h) && body.Clear(inside with { Y = h }))
                return inside with { Y = h };
        }
        foreach (var inset in HeldInsets)
        {
            var inside = new Vector3(edgePoint.X - outward.X * inset, edgePoint.Y, edgePoint.Z - outward.Y * inset);
            if (body.HeldPastEdge(inside, scratch, out var h) && body.Clear(inside with { Y = h }))
                return inside with { Y = h };
        }
        return null;
    }

    private bool GroundInReach(Vector3 at, Vector2 direction)
    {
        body.Supports(at.X + direction.X * 0.75f, at.Z + direction.Y * 0.75f, at.Y - MinDrop, at.Y + JumpUpLimit, scratch);
        foreach (var h in scratch)
            if (h > at.Y + bodyParams.StepHeight)
                return true;
        for (var d = 1.5f; d <= 4.5f; d += 0.75f)
            if (body.HasSupport(at.X + direction.X * d, at.Z + direction.Y * d, at.Y - MinDrop, at.Y + JumpUpLimit))
                return true;
        return false;
    }

    private bool Below(Vector3 at, Vector2 direction)
    {
        var depth = DropDepthToCollisionFloor(at.Y);
        if (depth < MinDrop) return false;
        var reach = RunUp + physics.RunSpeed * physics.FallTime(0, -depth) + bodyParams.Radius;
        for (var d = 0.75f; d <= reach; d += 0.75f)
            if (body.GroundSphereSupport(new(at.X + direction.X * d, at.Y - MinDrop, at.Z + direction.Y * d), depth - MinDrop, out var h)
                && h <= at.Y - MinDrop)
                return true;
        return false;
    }
}
