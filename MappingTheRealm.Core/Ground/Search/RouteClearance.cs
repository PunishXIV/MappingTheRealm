using System.Numerics;

namespace MappingTheRealm.Ground.Search;

public static class RouteClearance
{
    private const float Room = 0.3f;
    private const float LedgeMargin = 0.9f;
    private const float CornerRadius = 0.5f;

    public static Vector3[] Apply(Vector3[] points, PathTransfer[]? transfers, PointLocator locator, float margin)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(locator);
        var moved = (Vector3[])points.Clone();
        var fixedPoints = new HashSet<int>();
        foreach (var t in transfers ?? [])
        {
            fixedPoints.Add(t.Takeoff);
            fixedPoints.Add(t.Takeoff + 1);
        }
        for (var i = 1; i + 1 < points.Length; i++)
        {
            if (fixedPoints.Contains(i))
                continue;
            var (into, outOf) = (Flat(points[i]) - Flat(points[i - 1]), Flat(points[i + 1]) - Flat(points[i]));
            if (into.LengthSquared() < 1e-6f || outOf.LengthSquared() < 1e-6f)
                continue;
            var bend = Vector2.Normalize(outOf) - Vector2.Normalize(into);
            const float minLeg = 2 * LedgeMargin;
            var longLegs = into.LengthSquared() >= minLeg * minLeg && outOf.LengthSquared() >= minLeg * minLeg;
            var ledge = longLegs && locator.AtLedge(points[i]);
            var shallow = bend.LengthSquared() < 1e-4f;
            if (bend.LengthSquared() < 1e-8f || shallow && !ledge && locator.ClearForTurn(points[i]))
                continue;
            var away = -Vector2.Normalize(bend);
            const float diameter = 2 * CornerRadius;
            if (longLegs && points[i].Y - points[i + 1].Y >= LedgeMargin && !locator.ClearForTurn(points[i]) &&
                TryRampTurn(locator, moved[i - 1], points[i], points[i + 1], away, out var turn))
            {
                moved[i] = turn;
                continue;
            }
            var clustered = i > 1 && into.LengthSquared() < diameter * diameter && !fixedPoints.Contains(i - 1)
                || i + 2 < points.Length && outOf.LengthSquared() < diameter * diameter && !fixedPoints.Contains(i + 1);
            var gentle = longLegs && !ledge && MathF.Abs(Vector3.Normalize(points[i] - points[i - 1]).Y) <= .2f &&
                MathF.Abs(Vector3.Normalize(points[i + 1] - points[i]).Y) <= .2f;
            var preferred = ledge ? MathF.Max(margin, LedgeMargin) : margin;
            if ((clustered || gentle) && !locator.ClearForTurn(points[i]))
                preferred = gentle ? 2 * margin : MathF.Max(preferred, CornerRadius);
            for (var m = preferred; m > 0 && m >= margin / 4; m = m > margin ? MathF.Max(margin, m / 2) : m / 2)
            {
                var q = points[i] with { X = points[i].X + away.X * m, Z = points[i].Z + away.Y * m };
                var beyond = points[i] with { X = points[i].X + away.X * (m + Room), Z = points[i].Z + away.Y * (m + Room) };
                var poly = locator.Locate(q, m <= margin ? 0.6f : gentle ? Room : 0.2f);
                if (poly == PolyRef.None || !OnMesh(locator, beyond))
                    continue;
                if (gentle && m > margin)
                    q.Y = locator.HeightAt(poly, q.X, q.Z);
                if (OnMesh(locator, Vector3.Lerp(points[i], q, 0.5f)) &&
                    LegOnMesh(locator, moved[i - 1], q) && LegOnMesh(locator, q, points[i + 1]))
                {
                    moved[i] = q;
                    break;
                }
            }
            if (Vector2.Distance(Flat(points[i]), Flat(moved[i])) < margin * 0.99f &&
                TryMiddle(locator, moved[i - 1], points[i], moved[i], points[i + 1], away, margin, out var middle))
                moved[i] = middle;
        }
        for (var i = points.Length - 2; i > 0; --i)
        {
            if (fixedPoints.Contains(i))
                continue;
            var rise = Flat(points[i + 1]) - Flat(points[i]);
            if (points[i + 1].Y - points[i].Y >= LedgeMargin && rise.LengthSquared() is > 1e-6f and < 1f &&
                !locator.ClearForTurn(moved[i]) &&
                TryRampTurn(locator, moved[i - 1], points[i], moved[i + 1], Vector2.Normalize(new(-rise.Y, rise.X)), out var entry))
                moved[i] = entry;
            if (points[i].Y - points[i - 1].Y < LedgeMargin || locator.ClearForTurn(moved[i]))
                continue;
            var into = Flat(points[i]) - Flat(points[i + 1]);
            var outOf = Flat(points[i - 1]) - Flat(points[i]);
            const float minLeg = 2 * LedgeMargin;
            if (into.LengthSquared() < minLeg * minLeg || outOf.LengthSquared() < minLeg * minLeg)
                continue;
            var bend = Vector2.Normalize(outOf) - Vector2.Normalize(into);
            if (bend.LengthSquared() >= 1e-8f &&
                TryRampTurn(locator, moved[i + 1], points[i], moved[i - 1], -Vector2.Normalize(bend), out var turn))
                moved[i] = turn;
        }
        return moved;
    }

    private static bool TryMiddle(PointLocator locator, Vector3 previous, Vector3 corner, Vector3 moved, Vector3 next,
        Vector2 away, float margin, out Vector3 middle)
    {
        if (!OnFloor(locator, corner, away * 0.02f, out middle)) return false;
        var width = LevelReach(locator, middle, away, margin + Room);
        if (width >= margin + Room || !OnFloor(locator, middle, away * (width / 2), out middle)) return false;
        return OnFloor(locator, moved, default, out var current) && LevelRoom(locator, middle) > LevelRoom(locator, current) &&
            LegOnMesh(locator, previous, middle) && LegOnMesh(locator, middle, next);
    }

    private static bool OnFloor(PointLocator locator, Vector3 p, Vector2 offset, out Vector3 floor)
    {
        floor = p with { X = p.X + offset.X, Z = p.Z + offset.Y };
        var poly = locator.Locate(floor, 0.6f);
        if (poly == PolyRef.None) return false;
        floor.Y = locator.HeightAt(poly, floor.X, floor.Z);
        return true;
    }

    private static float LevelRoom(PointLocator locator, Vector3 p)
    {
        var room = Room;
        for (var i = 0; i < 24; i++)
        {
            var (sin, cos) = MathF.SinCos(i * MathF.Tau / 24);
            room = LevelReach(locator, p, new(cos, sin), room);
        }
        return room;
    }

    private static float LevelReach(PointLocator locator, Vector3 p, Vector2 direction, float limit)
    {
        const float step = 0.02f, rise = 0.2f;
        var floor = p;
        for (var reach = step; reach < limit; reach += step)
        {
            var height = floor.Y;
            if (!OnFloor(locator, floor, direction * step, out floor) || MathF.Abs(floor.Y - height) > rise)
                return reach - step;
        }
        return limit;
    }

    private static bool TryRampTurn(PointLocator locator, Vector3 previous, Vector3 corner, Vector3 next,
        Vector2 away, out Vector3 entry) =>
        TryOffset(locator, previous, corner, next, away * (2 * CornerRadius), out entry) ||
        TryOffset(locator, previous, corner, next, -away * (2 * CornerRadius), out entry);

    private static bool TryOffset(PointLocator locator, Vector3 previous, Vector3 corner, Vector3 next,
        Vector2 offset, out Vector3 entry)
    {
        entry = corner with { X = corner.X + offset.X, Z = corner.Z + offset.Y };
        var poly = locator.Locate(entry, 0.6f);
        if (poly == PolyRef.None) return false;
        entry.Y = locator.HeightAt(poly, entry.X, entry.Z);
        return locator.ClearForTurn(entry) && LegOnMesh(locator, previous, entry) && LegOnMesh(locator, entry, next);
    }

    public static void BendOntoRamps(Vector3[] original, ref Vector3[] points, ref PathTransfer[]? transfers, PointLocator locator)
    {
        const float minLeg = 2 * LedgeMargin;
        for (var i = original.Length - 2; i > 0; i--)
        {
            var corner = points[i];
            if (corner != original[i] || transfers?.Any(t => i == t.Takeoff || i == t.Takeoff + 1) == true)
                continue;
            var (into, outOf) = (Flat(corner) - Flat(points[i - 1]), Flat(points[i + 1]) - Flat(corner));
            if (into.LengthSquared() < minLeg * minLeg || outOf.LengthSquared() < minLeg * minLeg || !locator.AtLedge(corner))
                continue;
            var bend = Vector2.Normalize(outOf) - Vector2.Normalize(into);
            if (bend.LengthSquared() < 1e-4f || FindBend(locator, points[i - 1], corner, points[i + 1], -Vector2.Normalize(bend)) is not { } room)
                continue;
            points = [.. points[..i], room.Entry, room.Rejoin, .. points[(i + 1)..]];
            transfers = transfers?.Select(t => t.Takeoff > i ? t with { Takeoff = t.Takeoff + 1 } : t).ToArray();
        }
    }

    private static (Vector3 Entry, Vector3 Rejoin)? FindBend(PointLocator locator, Vector3 previous, Vector3 corner, Vector3 next, Vector2 away)
    {
        var length = Vector2.Distance(Flat(corner), Flat(next));
        for (var ahead = 4f; ahead >= 1; ahead /= 2)
        {
            if (ahead > length - 0.5f) continue;
            var rejoin = Vector3.Lerp(corner, next, ahead / length);
            if (!FollowFloor(locator, corner, rejoin, out rejoin.Y) || rejoin.Y < corner.Y + 0.1f) continue;
            for (var m = CornerRadius; m >= 0.25f; m /= 2)
            {
                var entry = corner with { X = corner.X + away.X * m, Z = corner.Z + away.Y * m };
                var beyond = corner with { X = corner.X + away.X * (m + Room), Z = corner.Z + away.Y * (m + Room) };
                var poly = locator.Locate(entry, 0.6f);
                if (poly == PolyRef.None || !OnMesh(locator, beyond)) continue;
                entry.Y = locator.HeightAt(poly, entry.X, entry.Z);
                if (LegOnMesh(locator, entry, previous) && LegOnMesh(locator, entry, rejoin)) return (entry, rejoin);
            }
        }
        return null;
    }

    private static Vector2 Flat(Vector3 p) => new(p.X, p.Z);

    private static bool LegOnMesh(PointLocator locator, Vector3 a, Vector3 b) =>
        FollowFloor(locator, a, b, out var height) && MathF.Abs(height - b.Y) <= 0.6f;

    private static bool FollowFloor(PointLocator locator, Vector3 a, Vector3 b, out float height)
    {
        int samples = (int)MathF.Ceiling(Vector3.Distance(a, b) / 0.1f);
        height = a.Y;
        for (int i = 1; i < samples; i++)
        {
            var point = Vector3.Lerp(a, b, (float)i / samples) with { Y = height };
            var poly = locator.Locate(point, 0.6f);
            if (poly == PolyRef.None) return false;
            height = locator.HeightAt(poly, point.X, point.Z);
        }
        return true;
    }

    private static bool OnMesh(PointLocator locator, Vector3 p) => locator.Locate(p, 0.6f) != PolyRef.None;
}
