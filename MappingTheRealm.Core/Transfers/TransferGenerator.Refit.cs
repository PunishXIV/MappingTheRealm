using System.Numerics;
using MappingTheRealm.Ground;

namespace MappingTheRealm.Transfers;

public sealed partial class TransferGenerator
{
    public JumpPlan? FitFrom(Vector3 standing, Vector3 takeoff, Vector3 landing, Vector2 direction, float plannedRest, float[]? rates = null) =>
        FitFrom(standing, takeoff, landing, direction, plannedRest, rates, default);

    internal JumpPlan? FitFrom(Vector3 standing, Vector3 takeoff, Vector3 landing, Vector2 direction, float plannedRest, float[]? rates, CancellationToken cancel)
    {
        return Refit(standing, takeoff, landing, direction, plannedRest, rates ?? ValidationRates, null, 0,
            out _, SampledLandingTolerance, cancel);
    }

    private static int StandingOrder(float reach, float plannedRest, Span<int> order)
    {
        var count = 0;
        for (var i = 0; i < JumpVariants.Length; i++)
        {
            var variant = JumpVariants[i];
            if (variant.Kind != TransferKind.StandingJump || variant.FromRest > reach)
                continue;
            var distance = MathF.Abs(variant.FromRest - plannedRest);
            var at = count;
            while (at > 0 && MathF.Abs(JumpVariants[order[at - 1]].FromRest - plannedRest) > distance)
            {
                order[at] = order[at - 1];
                at--;
            }
            order[at] = i;
            count++;
        }
        return count;
    }

    public JumpPlan? FitFromSampled(Vector3 standing, Vector3 takeoff, Vector3 landing, Vector2 direction,
        float plannedRest, float[] rates, float[] frames, int samples, out float landingRate,
        float sampledLandingTolerance = SampledLandingTolerance) =>
        FitFromSampled(standing, takeoff, landing, direction, plannedRest, rates, frames, samples,
            out landingRate, sampledLandingTolerance, default);

    internal JumpPlan? FitClimb(Vector3 standing, Vector3 takeoff, Vector3 landing, Vector2 direction,
        float plannedRest, float[] rates, float[] frames, int samples, out float landingRate, CancellationToken cancel)
    {
        var plan = FitFromSampled(standing, takeoff, landing, direction, plannedRest, rates, frames, samples,
            out landingRate, SampledLandingTolerance, cancel);
        if (plan is not { Rest: > 0 } || landingRate >= 1 || landing.Y <= standing.Y ||
            body.NearestSupport(landing, Replay.NearMiss, out _) ||
            !body.GroundSphereSupport(landing, bodyParams.StepHeight, out _, out var contact) ||
            contact.Y <= landing.Y + Replay.NearMiss)
            return plan;
        var inset = landing + new Vector3(direction.X, 0, direction.Y) * bodyParams.Radius;
        if (!body.NearestSupport(inset, bodyParams.StepHeight, out var y) || y < contact.Y ||
            y - standing.Y >= physics.Apex - Replay.NearMiss)
            return plan;
        inset.Y = y;
        if (!body.Clear(inset) || !body.SweepClear(contact, inset)) return plan;
        var alternative = FitFromSampled(standing, takeoff, inset, direction, plannedRest, rates, frames, samples,
            out var rate, SampledLandingTolerance, cancel);
        if (alternative == null || alternative.Value.Rest <= plan.Value.Rest || rate <= landingRate) return plan;
        landingRate = rate;
        return alternative;
    }

    internal JumpPlan? FitFromSampled(Vector3 standing, Vector3 takeoff, Vector3 landing, Vector2 direction,
        float plannedRest, float[] rates, float[] frames, int samples, out float landingRate,
        float sampledLandingTolerance, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (rates.Length == 0) throw new ArgumentException("Rates must not be empty", nameof(rates));
        if (frames.Length == 0) throw new ArgumentException("Frame sequence must not be empty", nameof(frames));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(samples);
        return Refit(standing, takeoff, landing, direction, plannedRest, rates, frames, samples,
            out landingRate, sampledLandingTolerance, cancel);
    }

    private JumpPlan? Refit(Vector3 standing, Vector3 takeoff, Vector3 landing, Vector2 direction,
        float plannedRest, float[] rates, float[]? frames, int samples, out float landingRate,
        float sampledLandingTolerance, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        landingRate = 0;
        var reach = Vector2.Dot(new(takeoff.X - standing.X, takeoff.Z - standing.Z), direction) + PressPastTakeoff;
        if (frames is null && float.IsNaN(reach)) return null;
        Span<int> order = stackalloc int[JumpVariants.Length];
        var count = StandingOrder(reach, plannedRest, order);
        if (plannedRest == 0 && reach > PressPastTakeoff + Replay.NearMiss && UnderOverhang(takeoff, direction))
            count = Math.Min(1, count);
        if (count == 0) return null;
        _ = rates[0];
        if (!body.Clear(standing))
        {
            trace.Reset();
            return null;
        }
        Span<bool> retry = stackalloc bool[count * FitTurns.Length];
        var plan = RefitPass(validationReplay, standing, landing, direction, order[..count], retry, rates, frames,
            samples, out landingRate, sampledLandingTolerance, cancel);
        if (plan is not null || !retry.Contains(true)) return plan;
        return RefitPass(extendedReplay, standing, landing, direction, order[..count], retry, rates, frames,
            samples, out landingRate, sampledLandingTolerance, cancel);
    }

    private JumpPlan? RefitPass(Replay replay, Vector3 standing, Vector3 landing, Vector2 direction,
        ReadOnlySpan<int> order, Span<bool> retry, float[] rates, float[]? frames, int samples,
        out float landingRate, float sampledLandingTolerance, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        landingRate = 0;
        JumpPlan? best = null;
        var bestSuccesses = -1;
        var bestScore = -1;
        const int fullCredit = 4;
        var fringe = landing.Y - standing.Y >= physics.Apex - Replay.NearMiss &&
            !body.NearestSupport(landing, Replay.NearMiss, out _);
        var bestBumped = true;
        var bestContacts = int.MaxValue;
        var secondPass = ReferenceEquals(replay, extendedReplay);
        for (var i = 0; i < order.Length; i++)
        {
            var (kind, rest) = JumpVariants[order[i]];
            for (var j = 0; j < FitTurns.Length; j++)
            {
                var trial = i * FitTurns.Length + j;
                if (secondPass && !retry[trial]) continue;
                cancel.ThrowIfCancellationRequested();
                var turned = Rotate(direction, FitTurns[j]);
                if (ValidateRates(replay, kind, standing, rest, landing, turned, rates, uneven: true)
                    is not ({ } error, var bumped))
                {
                    if (!secondPass) retry[trial] = replay.BlockedOnDescent;
                    continue;
                }
                if (frames is null)
                {
                    if (!bumped) return new(kind, rest, error, turned);
                    best ??= new(kind, rest, error, turned);
                    continue;
                }
                var successes = 0;
                var score = 0;
                var contacts = 0;
                var compareContacts = bumped && bestBumped && !fringe && landing.Y > standing.Y;
                var canWinTie = best is not { } chosen || bestBumped && !bumped
                    || bestBumped == bumped && error < chosen.LandingError;
                for (var sample = 0; sample < samples; sample++)
                {
                    cancel.ThrowIfCancellationRequested();
                    var pathFrames = trace.Reset();
                    var result = replay.Simulate(standing, turned, 0, physics.RunSpeed, rest, jump: true,
                        frames, sample * frames.Length / samples, JumpDownLimit + DepthReserve, trace: pathFrames,
                        pressSpeed: PressSpeed(rest));
                    if (result.Outcome == ReplayOutcome.Landed && Vector3.Distance(result.Landing, landing) <= sampledLandingTolerance
                        && !trace.LeavesSolid(result.Landing) && !result.UnsafeNearMiss)
                    {
                        successes++;
                        score += fullCredit;
                        if (result.HeldInAir) contacts += result.Bumps;
                        if (rest > 0 && result.HeldInAir && !fringe && landing.Y > standing.Y &&
                            OvershootsWithoutContact(pathFrames, result, turned, landing, sampledLandingTolerance))
                            --score;
                        if (fringe && !CleanPeak(pathFrames, result, turned, landing, rates[0]))
                            --score;
                    }
                    var remainingBest = score + fullCredit * (samples - sample - 1);
                    if (remainingBest < bestScore || !fringe && remainingBest == bestScore && !canWinTie && !compareContacts)
                        break;
                }
                if (score == fullCredit * samples && !bumped)
                {
                    landingRate = 1;
                    return new(kind, rest, error, turned);
                }
                if (compareContacts && contacts != bestContacts)
                    canWinTie = contacts < bestContacts;
                if (score > bestScore || score == bestScore && (successes > bestSuccesses ||
                    successes == bestSuccesses && canWinTie))
                {
                    best = new(kind, rest, error, turned);
                    bestScore = score;
                    bestSuccesses = successes;
                    bestBumped = bumped;
                    bestContacts = contacts;
                }
            }
        }
        if (frames is not null && best is not null)
            landingRate = (float)bestSuccesses / samples;
        return best;
    }

    private static bool OvershootsWithoutContact(List<ReplayFrame> frames, ReplayResult result, Vector2 direction, Vector3 landing, float tolerance)
    {
        foreach (var frame in frames)
        {
            if (!frame.Airborne) continue;
            var remaining = landing - frame.Feet;
            return result.TakeoffSpeed * result.AirSeconds > Vector2.Dot(new(remaining.X, remaining.Z), direction) + tolerance;
        }
        return false;
    }

    private bool CleanPeak(List<ReplayFrame> frames, ReplayResult result, Vector2 direction, Vector3 landing, float rate)
    {
        var peak = frames[0].Feet;
        foreach (var frame in frames)
            if (frame.Feet.Y > peak.Y) peak = frame.Feet;
        var delta = peak - landing;
        var step = result.TakeoffSpeed / rate;
        var lateral = MathF.Abs(delta.X * direction.Y - delta.Z * direction.X);
        if (lateral > step) return false;
        var along = Vector2.Dot(new(delta.X, delta.Z), direction);
        if (result.Bumps > 0) return MathF.Abs(along) <= step;
        return delta.LengthSquared() <= bodyParams.Radius * bodyParams.Radius / 4;
    }
}
