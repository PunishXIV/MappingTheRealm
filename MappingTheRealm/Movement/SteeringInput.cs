using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Movement;

internal readonly record struct SteeringInput(float Left, float Forward, float Up)
{
    internal static Vector3 CornerAim(Vector3 position, Vector3 waypoint, Vector3 following, float lookAhead, float tolerance)
    {
        var incoming = waypoint - position;
        var distance = incoming.Length();
        if (distance >= lookAhead || distance <= tolerance) return waypoint;
        var outgoing = following - waypoint;
        var length = outgoing.Length();
        if (length < .01f || Vector3.Dot(incoming, outgoing) <= 0) return waypoint;
        var direction = outgoing / length;
        var sine = Vector3.Cross(incoming / distance, direction).Length();
        var lead = MathF.Min(lookAhead - distance, .75f * tolerance / MathF.Max(.01f, sine));
        return waypoint + direction * MathF.Min(length, lead);
    }

    internal static float StandApproachScale(Vector2 remaining, Vector2 lastStep, float seconds)
    {
        if (Vector2.Dot(remaining, lastStep) < 0) return 0;
        return FineApproachScale(remaining, lastStep, seconds);
    }

    internal static float FineApproachScale(Vector2 remaining, Vector2 lastStep, float seconds, float walkSpeed = 2.4f)
    {
        var distance = remaining.Length();
        if (Vector2.Dot(remaining, lastStep) >= 0.75f * distance * distance) return 0;
        return Math.Clamp(distance / (2 * walkSpeed * MathF.Max(seconds, 1f / 60)), 0f, 1f);
    }

    internal static SteeringInput Project(Vector3 displacement, float referenceRadians, bool flying)
    {
        float heading = MathF.Atan2(displacement.X, displacement.Z) - referenceRadians;
        float pitch = flying
            ? MathF.Atan2(displacement.Y, new Vector2(displacement.X, displacement.Z).Length())
            : 0;
        return new(MathF.Sin(heading), MathF.Cos(heading), pitch);
    }

    internal static float CameraStep(float desired, float current, float seconds)
    {
        float delta = desired - current;
        while (delta < -MathF.PI)
            delta += MathF.Tau;
        while (delta > MathF.PI)
            delta -= MathF.Tau;
        float limit = MathF.Tau * seconds;
        return Math.Clamp(delta, -limit, limit);
    }
}
