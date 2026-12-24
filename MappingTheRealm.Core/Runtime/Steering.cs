using System.Numerics;

namespace MappingTheRealm.Runtime;

public sealed record SteeringSettings(
    float WaypointTolerance = 0.1f,
    float VerticalTolerance = 1.5f,
    float PassRadius = 2f,
    float StuckSeconds = 1.5f,
    float StuckProgress = 0.3f,
    float LookAhead = 1f);

public enum SteerState { Idle, Moving, Arrived, Stuck }

public readonly record struct SteerOutput(SteerState State, Vector2 Direction, Vector3 Target, int Index);

public sealed class Steering(SteeringSettings settings)
{
    private Vector3[] route = [];
    private float[] legLengths = [];
    private SteerState latched = SteerState.Moving;
    private float bestRemaining;
    private double bestTime;

    public SteeringSettings Settings { get; } = settings;
    public IReadOnlyList<Vector3> Route => route;
    public int Index { get; private set; }
    public float ArrivalTolerance { get; private set; }

    public void SetRoute(IReadOnlyList<Vector3> newRoute, float arrivalTolerance, Vector3 position, double now)
        => AdoptRoute([.. newRoute], arrivalTolerance, position, now);

    internal void AdoptRoute(Vector3[] newRoute, float arrivalTolerance, Vector3 position, double now)
    {
        if (newRoute.Length == 0)
        {
            Clear();
            return;
        }

        route = newRoute;
        if (legLengths.Length < route.Length)
            legLengths = new float[route.Length];
        for (int i = 1; i < route.Length; ++i)
            legLengths[i] = Horizontal(route[i - 1], route[i]);
        ArrivalTolerance = arrivalTolerance;
        RestartLeg(route.Length > 1 ? 1 : 0, position, now);
    }

    internal void RestartLeg(int targetIndex, Vector3 position, double now)
    {
        Index = targetIndex;
        latched = SteerState.Moving;
        bestRemaining = Remaining(position);
        bestTime = now;
        Advance(position);
    }

    public void Clear()
    {
        route = [];
        legLengths = [];
        Index = 0;
        latched = SteerState.Moving;
    }

    public SteerOutput Update(Vector3 position, double now)
    {
        if (route.Length == 0)
            return new(SteerState.Idle, Vector2.Zero, default, 0);
        if (latched != SteerState.Moving)
            return new(latched, Vector2.Zero, route[Index], Index);

        Advance(position);
        var target = route[Index];
        var delta = new Vector2(target.X - position.X, target.Z - position.Z);
        var dist = delta.Length();

        if (Index == route.Length - 1 && dist <= ArrivalTolerance && MathF.Abs(target.Y - position.Y) <= Settings.VerticalTolerance)
            return new(latched = SteerState.Arrived, Vector2.Zero, target, Index);

        var remaining = Remaining(position);
        if (remaining < bestRemaining - Settings.StuckProgress)
        {
            bestRemaining = remaining;
            bestTime = now;
        }
        else if (now - bestTime >= Settings.StuckSeconds)
            return new(latched = SteerState.Stuck, Vector2.Zero, target, Index);

        var from = Index > 0 ? route[Index - 1] : position;
        var leg = new Vector2(target.X - from.X, target.Z - from.Z);
        var length = leg.Length();
        if (length > 1e-4f)
        {
            var along = Vector2.Dot(new Vector2(position.X - from.X, position.Z - from.Z), leg) / length;
            var aim = new Vector2(from.X, from.Z) + leg * (MathF.Min(length, MathF.Max(0, along) + Settings.LookAhead) / length);
            delta = aim - new Vector2(position.X, position.Z);
            dist = delta.Length();
        }
        return new(SteerState.Moving, dist < 1e-4f ? Vector2.Zero : delta / dist, target, Index);
    }

    public float Remaining(Vector3 position)
    {
        if (route.Length == 0)
            return 0;
        var sum = Horizontal(position, route[Index]);
        foreach (float length in legLengths.AsSpan(Index + 1, route.Length - Index - 1))
            sum += length;
        return sum;
    }

    private static float Horizontal(Vector3 a, Vector3 b) => new Vector2(b.X - a.X, b.Z - a.Z).Length();

    private void Advance(Vector3 p)
    {
        while (Index < route.Length - 1 && Done(Index, p))
            Index++;
    }

    private bool Done(int i, Vector3 p)
    {
        var w = route[i];
        if (MathF.Abs(w.Y - p.Y) > Settings.VerticalTolerance)
            return false;
        var dist = Horizontal(p, w);
        if (dist <= Settings.WaypointTolerance)
            return true;
        if (dist > Settings.PassRadius)
            return false;

        var a = route[i - 1];
        var seg = new Vector2(w.X - a.X, w.Z - a.Z);
        var len2 = seg.LengthSquared();
        if (len2 < 1e-8f)
            return true;
        return Vector2.Dot(new Vector2(p.X - a.X, p.Z - a.Z), seg) / len2 >= 1f;
    }
}
