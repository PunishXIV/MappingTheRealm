using System.Numerics;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Scene;

public static class FishingCast
{
    private const float CastForward = 40;
    private const float CastDown = 80;
    private const float SkipDistance = 0.01f;
    public const float RodHeight = 2;
    public const float HorizontalReach = 2 + 2 * CastForward + SkipDistance;
    public const float MaximumHeightAboveWater = 2 * CastDown - RodHeight + SkipDistance;
    private static readonly float CastLength = MathF.Sqrt(CastDown * CastDown + CastForward * CastForward);

    public static float HorizontalReachAtHeight(float heightAboveWater) =>
        Math.Clamp(2 + (heightAboveWater + RodHeight) * CastForward / CastDown, 0, HorizontalReach);

    public static bool TryHit(BodyQueries collision, BodyQueries water, Vector3 feet, Vector3 forward, out Vector3 hit) =>
        TryHit(collision, water, feet, forward, out hit, out _);

    public static bool TryHit(BodyQueries collision, BodyQueries water, Vector3 feet, Vector3 forward,
        out Vector3 hit, out int waterTriangle)
    {
        hit = default;
        waterTriangle = -1;
        var origin = feet + Vector3.UnitY * RodHeight + forward * 2;
        var direction = (forward * CastForward - Vector3.UnitY * CastDown) / CastLength;
        if (!water.Raycast(origin, direction, 2 * CastLength + SkipDistance, out var waterDistance, out _) ||
            !collision.Raycast(origin, direction, MathF.Min(CastLength, waterDistance + 0.001f), out var distance, out var triangle))
            return false;

        var castHit = origin + direction * distance;
        if (collision.Soup.Material[triangle] == 0x2000)
        {
            origin = castHit + direction * SkipDistance;
            if (!collision.Raycast(origin, direction, CastLength, out distance, out triangle))
                return false;
            castHit = origin + direction * distance;
        }
        if (!MaterialRules.InWaterSoup(collision.Soup.Material[triangle]))
            return false;

        var chest = feet + Vector3.UnitY * 0.87f;
        var toRod = forward * 2 + Vector3.UnitY * (RodHeight - 0.87f);
        if (collision.Raycast(chest, Vector3.Normalize(toRod), toRod.Length(), out _, out _, 0x4000))
            return false;
        hit = castHit;
        waterTriangle = triangle;
        return true;
    }
}
