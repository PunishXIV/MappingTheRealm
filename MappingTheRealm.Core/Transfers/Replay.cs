using System.Numerics;
using System.Runtime.Intrinsics;
using System.Diagnostics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Transfers;

public enum ReplayOutcome { Landed, Blocked, NoLanding, TooDeep }

public readonly record struct ReplayFrame(Vector3 Feet, bool Airborne);

public readonly record struct ReplayResult(ReplayOutcome Outcome, Vector3 Landing, float AirSeconds, float TakeoffSpeed, int Bumps = 0,
    int NearMisses = 0)
{
    internal bool TouchdownBump { get; init; }
    internal bool HeldInAir => Bumps > (TouchdownBump ? 1 : 0);
    internal bool UnsafeNearMiss => NearMisses > 0 && !HeldInAir;
}

public sealed class Replay(BodyQueries body, BodyParams bodyParams, JumpPhysics physics)
{
    private readonly BodyQueries body = body.ForReplay();
    private readonly bool sameSpheres = body.Parameters.CenterHeight == bodyParams.CenterHeight
        && body.Parameters.Radius == bodyParams.Radius;
    private enum Phase { Ground, WindUp, Air }

    private const float MaxHang = 0.5f;
    private const float GroundReach = 0.05f;
    private const float BehindTolerance = 0.05f;
    private const float CatchDepth = 0.12f;
    private const float PeakMargin = 0.02f;
    private const float LevelTolerance = 0.01f;
    public const float NearMiss = 0.03f;
    public bool FaceLanding { get; init; }
    internal bool WalkOffLip { get; init; }
    public bool SlopeCatch { get; init; }
    internal bool BlockedOnDescent { get; private set; }
    public bool StopStalled { get; set; }
    public const int StallFrames = 5;
    public const float StallProgress = 0.01f;
    private readonly List<float> supports = [];
    private int nearMisses;
    private Vector3? faceLanding;
    private Vector3? slopeLanding;
    private float faceAir;
    private int faceBumps, faceNearMisses;
    private BuildProfile.NoLandingSample? missSample;

    public ReplayResult Simulate(Vector3 start, Vector2 direction, float startSpeed, float runSpeed, float runUp, bool jump, float dt,
        float maxDrop = 9, List<ReplayFrame>? trace = null, float? pressSpeed = null, Vector3? goal = null, float goalTolerance = 1)
        => SimulateFrames(start, direction, startSpeed, runSpeed, runUp, jump, dt, null, 0, maxDrop, trace, pressSpeed, goal, goalTolerance);

    public ReplayResult Simulate(Vector3 start, Vector2 direction, float startSpeed, float runSpeed, float runUp, bool jump,
        float[] frames, int offset, float maxDrop = 9, List<ReplayFrame>? trace = null, float? pressSpeed = null,
        Vector3? goal = null, float goalTolerance = 1)
    {
        if (frames.Length == 0) throw new ArgumentException("Frame sequence must not be empty", nameof(frames));
        return SimulateFrames(start, direction, startSpeed, runSpeed, runUp, jump, 0, frames, offset, maxDrop, trace, pressSpeed, goal, goalTolerance);
    }

    private ReplayResult SimulateFrames(Vector3 start, Vector2 direction, float startSpeed, float runSpeed, float runUp, bool jump,
        float dt, float[]? frames, int offset, float maxDrop, List<ReplayFrame>? trace, float? pressSpeed,
        Vector3? goal, float goalTolerance)
    {
        var profile = BuildProfile.Current;
        if (profile is null)
            return SimulateFramesCore(start, direction, startSpeed, runSpeed, runUp, jump, dt, frames, offset, maxDrop, trace, pressSpeed, goal, goalTolerance);
        var step = (int)profile.Phase;
        profile.Replays[step]++;
        if (profile.InHolds) profile.HoldsReplays[step]++;
        var startTicks = Stopwatch.GetTimestamp();
        profile.InReplay = true;
        missSample = null;
        if (profile.CurrentJumpTo is { } currentCall)
        {
            currentCall.AreaThisReplay = false;
            currentCall.LastFeet = start;
        }
        ReplayResult result = default;
        var completed = false;
        try
        {
            result = SimulateFramesCore(start, direction, startSpeed, runSpeed, runUp, jump, dt, frames, offset, maxDrop, trace, pressSpeed, goal, goalTolerance);
            completed = true;
            return result;
        }
        finally
        {
            var elapsed = Stopwatch.GetTimestamp() - startTicks;
            profile.InReplay = false;
            profile.ReplayTicks[step] += elapsed;
            if (completed && profile.CurrentJumpTo is not null)
                profile.RecordJumpToReplay(result, elapsed);
            if (completed && missSample is { } miss)
                profile.NoLandings.Add(miss with { Ticks = elapsed });
            if ((uint)profile.SourcePoly < (uint)profile.PieceReplayTicks.Length)
                profile.PieceReplayTicks[profile.SourcePoly] += elapsed;
        }
    }

    private ReplayResult SimulateFramesCore(Vector3 start, Vector2 direction, float startSpeed, float runSpeed, float runUp, bool jump,
        float dt, float[]? frames, int offset, float maxDrop, List<ReplayFrame>? trace, float? pressSpeed,
        Vector3? goal, float goalTolerance)
    {
        var feet = start;
        var speed = startSpeed;
        var phase = jump && (pressSpeed is { } first ? startSpeed >= first : runUp <= 0) ? Phase.WindUp : Phase.Ground;
        var bumps = 0;
        BlockedOnDescent = false;
        nearMisses = 0;
        faceLanding = null;
        slopeLanding = null;
        faceAir = -1;
        float travelled = 0, timer = 0, tau = 0, vy0 = 0, y0 = 0, takeoffSpeed = 0, air = 0, hang = 0, peak = float.MinValue;
        var fell = false;
        bool stationaryMiss = false;
        var minHeight = start.Y;
        var profile = BuildProfile.Current;
        Span<Vector3> recent = profile?.Phase == BuildProfile.Stage.NormalGap ? stackalloc Vector3[10] : default;
        Span<float> goalDistances = StopStalled && goal is not null ? stackalloc float[8] : default;
        var bumpedFrames = 0;
        var maxSeconds = MathF.Max(4, physics.FallTime(physics.JumpSpeed, -maxDrop - 1) + 1.5f);
        var frame = 0;
        var elapsed = 0f;
        for (; elapsed < maxSeconds; frame++)
        {
            if (profile is not null)
            {
                if (!recent.IsEmpty)
                {
                    minHeight = MathF.Min(minHeight, feet.Y);
                    recent[frame % recent.Length] = feet;
                }
                profile.Frames[(int)profile.Phase]++;
                if (profile.CurrentJumpTo is { } call)
                {
                    call.Observe(call.LastFeet, feet);
                    call.LastFeet = feet;
                }
            }
            var frameDt = frames is null ? dt : frames[(offset + frame) % frames.Length];
            elapsed += frameDt;
            trace?.Add(new(feet, phase == Phase.Air));
            if (phase != Phase.Air)
            {
                var launch = false;
                if (phase == Phase.WindUp)
                {
                    launch = timer >= physics.WindUp;
                    if (!launch)
                        timer += frameDt;
                }
                if (!launch)
                    speed = MathF.Min(runSpeed, speed + physics.RunAcceleration * frameDt);
                var move = direction * (speed * frameDt);
                if (launch)
                {
                    (phase, tau, vy0, y0, takeoffSpeed) = (Phase.Air, timer - physics.WindUp, physics.JumpSpeed, feet.Y, speed);
                    feet = Fly(feet, move, y0 + physics.Height(tau, vy0), ref speed, ref bumps);
                    continue;
                }
                var next = new Vector3(feet.X + move.X, feet.Y, feet.Z + move.Y);
                if (!body.SweepClear(feet, next))
                {
                    if (phase == Phase.Ground)
                        return new(ReplayOutcome.Blocked, feet, 0, speed);
                    speed *= physics.BlockedSpeedScale;
                    continue;
                }
                travelled += move.Length();
                if (body.HighestSupport(next, bodyParams.StepHeight, out var h))
                    feet = next with { Y = h };
                else if (Rolling(next) is { } rest)
                    feet = next with { Y = rest };
                else if (phase == Phase.WindUp)
                    feet = next;
                else
                {
                    speed *= physics.WalkOffSpeedScale;
                    (phase, tau, vy0, y0, takeoffSpeed, feet) = (Phase.Air, 0, 0, next.Y, speed, next);
                    continue;
                }
                if (jump && phase == Phase.Ground && (pressSpeed is { } v ? speed >= v : travelled >= runUp))
                    (phase, timer) = (Phase.WindUp, 0);
                continue;
            }

            tau += frameDt;
            air += frameDt;
            speed = MathF.Max(0, speed - physics.AirDeceleration * frameDt);
            var atPeak = !fell && vy0 - physics.Gravity * tau <= 0;
            if (atPeak)
                (fell, feet) = (true, BackOutOf(feet, direction, ref speed));
            var previous = feet;
            var bumpsBefore = bumps;
            if (!goalDistances.IsEmpty)
                goalDistances[frame & 7] = Vector2.Distance(new(feet.X, feet.Z), new(goal!.Value.X, goal.Value.Z));
            var airMove = direction * (speed * frameDt);
            var airY = y0 + physics.Height(tau, vy0);
            if (!jump && atPeak && ClearsLip(feet, airMove, airY))
            {
                feet += new Vector3(airMove.X, 0, airMove.Y);
                peak = feet.Y;
                tau = 0;
                continue;
            }
            feet = Fly(feet, airMove, airY, ref speed, ref bumps);
            peak = MathF.Max(peak, feet.Y);
            if (slopeLanding is { } caught)
                return new(y0 - caught.Y > maxDrop ? ReplayOutcome.TooDeep : ReplayOutcome.Landed,
                    caught, air, takeoffSpeed, bumps, nearMisses);
            if (faceLanding is not null && faceAir < 0)
            {
                faceAir = air;
                faceBumps = bumps;
                faceNearMisses = nearMisses;
            }
            var stalled = false;
            if (!goalDistances.IsEmpty)
            {
                bumpedFrames = bumps > bumpsBefore ? bumpedFrames + 1 : 0;
                stalled = bumpedFrames >= StallFrames && goalDistances[(frame + 1 - StallFrames) & 7]
                    - Vector2.Distance(new(feet.X, feet.Z), new(goal!.Value.X, goal.Value.Z)) < StallProgress;
            }
            if (vy0 - physics.Gravity * tau > 0)
            {
                stationaryMiss = false;
                continue;
            }
            bool stationary = !atPeak && feet.AsVector128().AsInt32() == previous.AsVector128().AsInt32();
            if (!(stationary && stationaryMiss) && LandingHeight(feet, previous.Y, peak, direction, atPeak) is { } g)
            {
                var landing = feet with { Y = g };
                return new(y0 - landing.Y > maxDrop ? ReplayOutcome.TooDeep : ReplayOutcome.Landed,
                    landing, air, takeoffSpeed, bumps, nearMisses) { TouchdownBump = bumps > bumpsBefore };
            }
            stationaryMiss = stationary;
            if (goal is { } target && faceLanding is null)
            {
                var flightY = y0 + physics.Height(tau, vy0);
                if (MathF.Max(feet.Y, flightY) + MathF.Max(bodyParams.StepHeight, CatchDepth) + 0.03f
                    < target.Y - goalTolerance)
                    return NoLanding(feet, air, y0, maxDrop, takeoffSpeed, bumps, frame + 1, elapsed, phase, minHeight, recent, goal, early: true);
                if (frames is null && feet.Y >= flightY)
                {
                    var remaining = speed * MathF.Max(0, maxSeconds - elapsed + dt);
                    var toward = new Vector2(target.X - feet.X, target.Z - feet.Z);
                    var directionLength = direction.LengthSquared();
                    var reach = directionLength > 0 ? Math.Clamp(Vector2.Dot(toward, direction) / directionLength, 0, remaining) : 0;
                    var closest = toward - direction * reach;
                    if (closest.LengthSquared() > (goalTolerance + 0.03f) * (goalTolerance + 0.03f))
                        return NoLanding(feet, air, y0, maxDrop, takeoffSpeed, bumps, frame + 1, elapsed, phase, minHeight, recent, goal, early: true);
                }
            }
            if (stalled)
                return NoLanding(feet, air, y0, maxDrop, takeoffSpeed, bumps, frame + 1, elapsed, phase, minHeight, recent, goal, early: true);
            if (y0 - feet.Y > maxDrop + 1)
                return new(ReplayOutcome.TooDeep, feet, air, takeoffSpeed);
            hang = Vector3.DistanceSquared(feet, previous) < 1e-8f ? hang + frameDt : 0;
            if (hang >= MaxHang)
                return NoLanding(feet, air, y0, maxDrop, takeoffSpeed, bumps, frame + 1, elapsed, phase, minHeight, recent, goal);
        }
        return NoLanding(feet, air, y0, maxDrop, takeoffSpeed, bumps, frame, elapsed, phase, minHeight, recent, goal);
    }

    private float? LandingHeight(Vector3 feet, float previousY, float peak, Vector2 direction, bool atPeak)
    {
        body.Supports(feet.X, feet.Z, feet.Y - 0.01f, previousY + 0.01f, supports);
        float? ground = supports.Count > 0 ? supports[^1] : null;
        if (ground == null && body.GroundSphereSupport(feet, GroundReach, out var broad, out var contact, out var face)
            && (broad <= feet.Y || (peak >= broad + PeakMargin && broad - feet.Y < CatchDepth))
            && feet.Y - broad <= bodyParams.StepHeight
            && (Vector2.Dot(new Vector2(contact.X - feet.X, contact.Z - feet.Z), direction) >= -BehindTolerance || FaceUnderFeet(feet, broad))
            && OverDrop(feet, broad) && (FaceUnderFeet(feet, broad) || !Slides(feet, broad, contact, face)))
            ground = broad;
        if (ground == null && atPeak)
            ground = LevelAtPeak(feet, peak);
        return ground;
    }

    private ReplayResult NoLanding(Vector3 feet, float air, float y0, float maxDrop, float takeoffSpeed, int bumps,
        int frames, float elapsed, Phase phase, float minHeight, Span<Vector3> recent, Vector3? goal, bool early = false)
    {
        if (faceLanding is null && BuildProfile.Current is { Phase: BuildProfile.Stage.NormalGap } profile)
        {
            var target = goal ?? profile.CurrentJumpTo?.Target ?? profile.NormalGapTarget;
            var oldest = frames > 0 ? recent[Math.Max(0, frames - 10) % recent.Length] : feet;
            missSample = new(profile.CurrentJumpTo?.CallIndex ?? -1, frames, elapsed, phase == Phase.Air, phase == Phase.Air,
                target is { } point ? feet.Y - point.Y : float.NaN,
                target is { } minPoint ? MathF.Min(minHeight, feet.Y) - minPoint.Y : float.NaN,
                target is { } horizontalPoint ? Vector2.Distance(new(feet.X, feet.Z), new(horizontalPoint.X, horizontalPoint.Z)) : float.NaN,
                Vector3.Distance(feet, oldest), bumps, early, 0);
        }
        return faceLanding is { } landing
            ? new(y0 - landing.Y > maxDrop ? ReplayOutcome.TooDeep : ReplayOutcome.Landed,
                landing, faceAir, takeoffSpeed, faceBumps, faceNearMisses) { TouchdownBump = true }
            : new(ReplayOutcome.NoLanding, feet, air, takeoffSpeed);
    }

    private float? LevelAtPeak(Vector3 feet, float peak)
    {
        var drop = bodyParams.CenterHeight - bodyParams.Radius;
        if (!body.GroundSphereSupport(feet with { Y = feet.Y + drop }, drop + bodyParams.Radius, out var plane, out _)
            || plane > peak || peak - plane > LevelTolerance)
            return null;
        return OverDrop(feet, plane) ? plane : null;
    }

    private bool Slides(Vector3 feet, float plane, Vector3 contact, Vector3 face)
    {
        if (body.SlidesPastEdge(feet, plane, face))
            return true;
        if (MathF.Abs(contact.Y - plane) <= 0.25f * Vector2.Distance(new(contact.X, contact.Z), new(feet.X, feet.Z)))
            return false;
        var held = 0;
        for (var k = 0; k < 8; k++)
        {
            var (sin, cos) = MathF.SinCos((k + 0.5f) * MathF.PI / 4);
            if (body.HasSupport(contact.X + 0.05f * cos, contact.Z + 0.05f * sin, contact.Y - 0.1f, contact.Y + 0.1f)
                && ++held == 3)
                return false;
        }
        return true;
    }

    private bool FaceUnderFeet(Vector3 feet, float plane)
    {
        return body.HasSupport(feet.X, feet.Z, plane - 0.01f, plane + 0.01f);
    }

    private bool OverDrop(Vector3 feet, float plane)
    {
        return !body.HasSupport(feet.X, feet.Z, plane - BodyQueries.BroadThreshold, plane - 0.02f);
    }

    private Vector3 BackOutOf(Vector3 feet, Vector2 direction, ref float speed)
    {
        var low = new Vector3(0, bodyParams.CenterHeight - bodyParams.Radius, 0);
        if (body.Clear(feet - low))
            return feet;
        for (var back = 0.01f; back <= bodyParams.Radius + 0.05f; back += 0.01f)
        {
            var p = new Vector3(feet.X - direction.X * back, feet.Y, feet.Z - direction.Y * back);
            if (body.Clear(p) && body.Clear(p - low))
            {
                speed = 0;
                return p;
            }
        }
        return feet;
    }

    private float? Rolling(Vector3 feet)
    {
        var probe = feet with { Y = feet.Y + 0.02f };
        if (!body.GroundSpherePlane(probe, bodyParams.StepHeight + 0.02f, out var plane, out _, ignoreHigherPlanes: WalkOffLip)
            || plane > probe.Y || feet.Y - plane > bodyParams.StepHeight)
            return null;
        return OverDrop(feet, plane) ? plane : null;
    }

    private bool ClearsLip(Vector3 feet, Vector2 move, float y)
    {
        var target = new Vector3(feet.X + move.X, y, feet.Z + move.Y);
        var low = new Vector3(0, bodyParams.CenterHeight - bodyParams.Radius, 0);
        var level = target with { Y = feet.Y };
        return body.SweepFirstHit(feet - low, target - low, 0, out _, out var normal, out var lip)
            && normal.Y > 0 && normal.X * move.X + normal.Z * move.Y > 0
            && (body.Soup.Flags[lip] & TriangleFlags.Walkable) != 0
            && body.SweepClear(feet, target, NearMiss) && body.SweepClear(feet, level, NearMiss)
            && body.SweepClearWithGround(feet, level);
    }

    private Vector3 Fly(Vector3 feet, Vector2 move, float y, ref float speed, ref int bumps)
    {
        var target = new Vector3(feet.X + move.X, y, feet.Z + move.Y);
        var low = new Vector3(0, bodyParams.CenterHeight - bodyParams.Radius, 0);
        var bodyOnly = y > feet.Y;
        if (bodyOnly)
        {
            if (body.SweepClear(feet, target, NearMiss))
                return target;
            if (body.SweepClear(feet, target))
            {
                nearMisses++;
                return target;
            }
        }
        else
        {
            var groundFrom = feet - low;
            var groundTo = target - low;
            if (low.Y >= 0 && groundFrom.Y + bodyParams.CenterHeight == feet.Y + bodyParams.CenterHeight - low.Y
                && groundTo.Y + bodyParams.CenterHeight == target.Y + bodyParams.CenterHeight - low.Y)
            {
                if (body.SweepClear(groundFrom, groundTo))
                {
                    if (body.SweepClear(feet, target, NearMiss))
                        return target;
                    if (body.SweepClearWithGround(feet, target))
                    {
                        nearMisses++;
                        return target;
                    }
                }
                else if (!sameSpheres && !body.SweepClear(feet, target, NearMiss) && body.SweepClearWithGround(feet, target))
                {
                    nearMisses++;
                    return target;
                }
            }
            else if (body.SweepClearWithGround(feet, target))
            {
                if (!body.SweepClear(feet, target, NearMiss))
                    nearMisses++;
                return target;
            }
        }
        if (!bodyOnly) BlockedOnDescent = true;
        if ((SlopeCatch || FaceLanding && faceLanding is null) && !bodyOnly && body.SweepFirstHit(feet - low, target - low, 0, out var faceGroundT, out _, out var faceTriangle, skipNormal: true)
            && (!body.SweepFirstHit(feet, target, 0, out var faceBodyT, out _, out _, skipNormal: true) || faceGroundT <= faceBodyT)
            && (body.Soup.Flags[faceTriangle] & TriangleFlags.Walkable) != 0)
        {
            var soup = body.Soup;
            var a = soup.A[faceTriangle];
            var normal = Vector3.Normalize(Vector3.Cross(soup.B[faceTriangle] - a, soup.C[faceTriangle] - a));
            if (normal.Y >= bodyParams.CosMaxSlope)
            {
                var plane = a.Y - (normal.X * (target.X - a.X) + normal.Z * (target.Z - a.Z)) / normal.Y;
                var supported = body.HasSupport(target.X, target.Z, plane - 0.01f, plane + 0.01f);
                var landing = target with { Y = plane };
                if (SlopeCatch && normal.Y < BodyQueries.MinHoldNormalY
                    && normal.X * move.X + normal.Z * move.Y < -0.0001f * move.Length())
                {
                    if (target.Y >= plane && body.SweepClear(feet, target))
                        return target;
                    if (supported && plane >= target.Y && plane - target.Y <= bodyParams.StepHeight
                        && body.Clear(landing) && body.SweepClear(feet, landing))
                    {
                        slopeLanding = landing;
                        return landing;
                    }
                }
                if (FaceLanding && faceLanding is null && supported && plane >= target.Y && plane - target.Y <= bodyParams.StepHeight
                    && body.Clear(landing) && body.SweepClear(feet, landing))
                {
                    faceLanding = landing;
                }
            }
        }
        speed *= physics.BlockedSpeedScale;
        bumps++;
        var vertical = feet with { Y = y };
        var t = 1.0;
        if (!bodyOnly && body.SweepFirstHit(feet - low, vertical - low, 0, out var groundT, out _, out _, skipNormal: true))
        {
            t = Math.Min(t, groundT);
            if (t == 0)
                return Vector3.Lerp(feet, vertical, (float)t);
        }
        if (body.SweepFirstHit(feet, vertical, 0, out var bodyT, out var above, out _, skipNormal: !bodyOnly))
            t = Math.Min(bodyT, t);
        if (bodyOnly && t < 1 && above.Y < 0.1f && new Vector2(above.X, above.Z).LengthSquared() > 0.01f)
        {
            var away = Vector2.Normalize(new Vector2(above.X, above.Z));
            for (var push = 0.005f; push <= 0.25f; push += 0.005f)
                if (vertical with { X = vertical.X + away.X * push, Z = vertical.Z + away.Y * push } is var pushed && body.Clear(pushed))
                    return pushed;
        }
        return Vector3.Lerp(feet, vertical, (float)t);
    }
}
