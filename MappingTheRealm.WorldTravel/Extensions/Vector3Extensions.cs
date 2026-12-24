using System.Numerics;

namespace MappingTheRealm.WorldTravel.Extensions;

internal static class Vector3Extensions
{
    private static readonly Random s_random = new();

    public static Vector3 GetPositionInFront(this Vector3 position, float rotationY, float distance = 3.2f, float variance = 1f)
    {
        float lateralOffset = (s_random.NextSingle() - 0.5f) * 2f * variance;
        return new Vector3(
            position.X + MathF.Sin(rotationY) * distance + MathF.Cos(rotationY) * lateralOffset,
            position.Y,
            position.Z + MathF.Cos(rotationY) * distance - MathF.Sin(rotationY) * lateralOffset);
    }
}
