using System;
using System.Numerics;

namespace MappingTheRealm;

internal sealed class FollowRange
{
    private readonly float min;
    private readonly float max;
    private bool pursuing;

    internal FollowRange(float min, float max)
    {
        if (!float.IsFinite(min) || min < 0) throw new ArgumentOutOfRangeException(nameof(min));
        if (!float.IsFinite(max) || max <= min) throw new ArgumentOutOfRangeException(nameof(max));
        this.min = min;
        this.max = max;
    }

    internal static bool ShouldReplan(Vector3 player, Vector3 goal, Vector3 current)
    {
        var displacement = current - goal;
        return displacement.LengthSquared() >= 4 && Vector3.Dot(goal - player, displacement) <= 0;
    }

    internal bool Pursue(float distance) =>
        pursuing = float.IsFinite(distance) && distance > (pursuing ? min : max);
}
