using System;

namespace MappingTheRealm.Navigation.Terrain;

internal enum SprintDecision { Ready, Wait, Activate, Failed }

internal struct SprintWait
{
    private float elapsed;
    private float? activation;
    internal readonly bool Waiting => elapsed > 0 || activation.HasValue;

    internal SprintDecision Update(bool active, bool ready, float cooldown, float seconds)
    {
        if (active)
        {
            this = default;
            return SprintDecision.Ready;
        }
        elapsed += seconds;
        if (activation is { } pressed)
            return elapsed - pressed < 2.5f ? SprintDecision.Wait : SprintDecision.Failed;
        if (ready)
        {
            activation = elapsed;
            return SprintDecision.Activate;
        }
        if (cooldown > 0) lastCooldown = elapsed;
        return elapsed < 65f && elapsed - lastCooldown < 2.5f ? SprintDecision.Wait : SprintDecision.Failed;
    }

    private float lastCooldown;
}

public static class GroundMovementMath
{
    public static double NextMeanDelta(double mean, double delta) =>
        delta is > 0.002 and < 0.2 ? mean <= 0 ? delta : mean * 0.97 + delta * 0.03 : mean;

    public static float[] Rates(float frameRate) => frameRate is > 10 and < 400 ? [frameRate] : [30, 36, 60, 90];

    public static float RunSpeed(bool sprint) => sprint ? 7.8f : 6f;
}

public sealed class FrameTimeRing
{
    internal const int RefitSamples = 64;
    private readonly float[] frames = new float[256];
    private int next;
    public int Count { get; private set; }

    public void Add(float dt)
    {
        if (dt is not (> 0.002f and < 0.2f))
            return;
        frames[next] = dt;
        if (++next == frames.Length)
            next = 0;
        if (Count < frames.Length)
            Count++;
    }

    internal float[]? SnapshotForRefit() => Count < RefitSamples ? null : Snapshot();

    public float[] Snapshot()
    {
        var result = new float[Count];
        int tail = result.Length - next;
        frames.AsSpan(frames.Length - tail, tail).CopyTo(result);
        frames.AsSpan(0, next).CopyTo(result.AsSpan(tail));
        return result;
    }
}
