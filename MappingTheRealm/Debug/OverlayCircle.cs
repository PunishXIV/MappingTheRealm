using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal static class OverlayCircle
{
    private const int MaxSegments = 512;
    private static readonly Vector2[]?[] rings = new Vector2[MaxSegments / 2 + 1][];

    public static int Segments(float radius, float error)
    {
        float half = MathF.Acos(1 - MathF.Min(error / radius, 1));
        int count = (int)MathF.Ceiling(MathF.Tau / (2 * half));
        return Math.Clamp(count + (count & 1), 4, MaxSegments);
    }

    internal static ReadOnlySpan<Vector2> WorldRing(float radius)
    {
        int count = Segments(radius, 0.1f);
        return rings[count / 2] ??= Build(count);
    }

    private static Vector2[] Build(int count)
    {
        var directions = new Vector2[count];
        for (int i = 1; i <= count; i++)
        {
            float angle = (i * 360f / count) * (MathF.PI / 180);
            directions[i - 1] = new(MathF.Sin(angle), MathF.Cos(angle));
        }
        return directions;
    }
}
