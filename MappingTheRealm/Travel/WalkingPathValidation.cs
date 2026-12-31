using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Object;

namespace MappingTheRealm;

internal static class WalkingPathValidation
{
    private static readonly uint[] InteractionRangeErrorMessageIds = [648, 1249, 1310, 1316, 1317];

    internal const float ScriptedShardApproachRange = 3f;
    internal const float CloseInteractionRange = 2f;
    internal const float MapClickSnapRadius = 0.75f;
    internal const float ApproachHeight = 2f;
    internal const float RaisedObjectHeight = 4.5f;

    internal static bool IsNearMapClick(Vector3 click, Vector3 floor) =>
        HorizontalSquared(floor - click) <= MapClickSnapRadius * MapClickSnapRadius;

    internal static bool CanSkipShardApproach(Vector3 delta) =>
        HorizontalSquared(delta) <= ScriptedShardApproachRange * ScriptedShardApproachRange;

    internal static bool NeedsShardApproach(bool inRange, bool rangeRejected) => rangeRejected || !inRange;

    internal static bool PrefersCloseInteraction(ObjectKind kind, Vector3 delta) =>
        kind == ObjectKind.EventObj &&
        delta.LengthSquared() > CloseInteractionRange * CloseInteractionRange;

    internal static bool IsMeasuredInteractionApproach(Vector3 delta, float requestedRange, bool insideNormalRange,
        bool eventObject = false) =>
        delta.Y >= -ApproachHeight && delta.Y <= (eventObject ? RaisedObjectHeight : ApproachHeight) && (requestedRange > 0
            ? delta.LengthSquared() <= requestedRange * requestedRange
            : insideNormalRange);

    internal static bool IsRecentInteractionRangeError(string text, TimeSpan sinceInteraction, Func<uint, string?> getMessage) =>
        sinceInteraction >= TimeSpan.Zero && sinceInteraction <= TimeSpan.FromSeconds(1) &&
        InteractionRangeErrorMessageIds.Any(id => string.Equals(text, getMessage(id), StringComparison.Ordinal));

    internal static bool CheckVistaLandings(bool? reachable, float? walkLength, float walkThreshold, uint mountDistance) =>
        reachable != true || walkLength > Math.Max(walkThreshold, mountDistance);

    internal static bool FlightBeatsGround(Vector3 delta, float? interactionRange, float flightLength) =>
        WorldTravel.MappingNavigator.TravelCostModel.FlightTravelCost(flightLength, false) <
        (MathF.Sqrt(HorizontalSquared(delta)) - (interactionRange is { } range ? UnloadedApproachRadius(range) : 0)) /
        WorldTravel.MappingNavigator.TravelCostModel.MountGroundSpeed2;

    internal static float UnloadedApproachRadius(float requestedRange) => requestedRange > 0 ? requestedRange : 7f;

    internal static float InteractionSearchRadius(float range, bool npc, bool submergedObject) =>
        npc || submergedObject ? MathF.Min(UnloadedApproachRadius(range), npc ? 6f : 3f) : 0f;

    internal static Vector3 PreferredApproach(Vector3 position, float radius, Vector3? partialEnd) =>
        partialEnd is { } end && Vector3.DistanceSquared(end, position) <= radius * radius ? end : position;

    internal static bool IsInteractionApproachFloor(Vector3 floor, Vector3 target, float range, float groundHeight,
        float? aetheryteCombinedRadius = null) =>
        MathF.Abs(floor.Y - groundHeight) <= 2f &&
        (aetheryteCombinedRadius is { } radius
            ? IsInsideInteractionRange(target - floor, ObjectKind.Aetheryte, radius)
            : Vector3.DistanceSquared(floor, target) <= range * range);

    internal static bool IsWithinInteractionGroundingGrace(TimeSpan elapsed) => elapsed < TimeSpan.FromSeconds(2);

    internal static bool WaitForInteractionTarget(DateTime now, ref DateTime started, float distanceSquared)
    {
        if (distanceSquared > 1.5f * 1.5f)
        {
            started = default;
            return false;
        }
        if (started == default) started = now;
        return now - started < TimeSpan.FromSeconds(5);
    }

    internal static float AetheryteApproachRange(float combinedRadius) => ApplyInteractionMargin(combinedRadius + AetheryteRange);

    internal static float AetheryteProbeRadius(float combinedRadius) => AetheryteApproachRange(combinedRadius) - 0.5f;

    internal static float InteractionCorrectionDistance(float distance, float? aetheryteCombinedRadius)
    {
        var step = aetheryteCombinedRadius is { } radius ? MathF.Max(1.5f, distance - AetheryteProbeRadius(radius)) : 1.5f;
        return MathF.Min(step, distance);
    }

    private const float AetheryteRange = 8.5f;

    private static float ApplyInteractionMargin(float reach) => reach - MathF.Min(0.5f, reach * 0.5f);

    internal static bool MeetsInteractionRange(Vector3 delta, float requestedRange, int? nativeResult,
        bool insideNormalRange) => requestedRange > 0
        ? delta.LengthSquared() <= requestedRange * requestedRange
        : nativeResult is > 0 && insideNormalRange;

    internal static bool IsInsideInteractionRange(Vector3 delta, ObjectKind kind, float combinedRadius,
        bool isGimmick = false, sbyte extraRange = 0, bool diving = false)
    {
        var reach = combinedRadius + (kind switch
        {
            ObjectKind.Aetheryte => AetheryteRange,
            ObjectKind.GatheringPoint => diving ? 3.5f : 3f,
            ObjectKind.EventObj => (isGimmick ? 2.1f : 3.6f) + extraRange,
            _ => 6f,
        });
        var approachRange = ApplyInteractionMargin(reach);
        return approachRange >= 0 && HorizontalSquared(delta) <= approachRange * approachRange;
    }

    internal const float InteractionDescentHeight = 2f;
    internal const float InteractionHoverHeight = 0.25f;
    internal const float NpcLandingHoverHeight = 1.75f;

    internal static bool IsGentleLandingFloor(Vector3 floor, Func<Vector3, Vector3?> under)
    {
        const float reach = 0.5f, steepest = 0.6f;
        float? Rise(Vector3 side) => under(floor + side) is { } a && under(floor - side) is { } b
            ? MathF.Max(MathF.Abs(a.Y - floor.Y), MathF.Abs(b.Y - floor.Y)) / reach : null;
        return Rise(Vector3.UnitX * reach) is { } x && Rise(Vector3.UnitZ * reach) is { } z && x * x + z * z <= steepest * steepest;
    }

    internal static bool AtSwimDismount(Vector3 player, Vector3 surface) =>
        player.Y - surface.Y <= InteractionDescentHeight &&
        (StaysOverInteractionFloor(player, surface) || IsJustBelowInteractionFloor(player, surface));

    internal static bool IsNpcLandingFloor(Vector3 offset) =>
        HorizontalSquared(offset) >= 1.5f * 1.5f && MathF.Abs(offset.Y) <= 2f;

    internal static bool CanApproachEventObject(Vector3 delta, float requestedRange)
    {
        if (delta.Y <= ApproachHeight)
            return IsMeasuredInteractionApproach(delta, requestedRange, IsInsideInteractionRange(delta, ObjectKind.EventObj, 0));
        var reach = MathF.Min(UnloadedApproachRadius(requestedRange), 3f);
        return delta.LengthSquared() <= reach * reach;
    }

    internal static bool CanInteractFromNpcLanding(Vector3 delta, float requestedRange, float combinedRadius) =>
        IsNpcLandingFloor(delta) && IsMeasuredInteractionApproach(delta, requestedRange,
            IsInsideInteractionRange(delta, ObjectKind.EventNpc, combinedRadius));

    internal static bool IsMatchingLandingSurface(Vector3 meshFloor, Vector3 collisionFloor)
    {
        var offset = collisionFloor - meshFloor;
        return MathF.Abs(offset.Y) <= 0.75f && HorizontalSquared(offset) <= 0.25f * 0.25f;
    }

    internal static Vector3 NpcLandingFloor(Vector3 under, Vector3 target, Func<Vector3?> beside, Func<Vector3?> collision) =>
        !IsNpcLandingFloor(under - target) && beside() is { } near && collision() is { } solid &&
        IsNpcLandingFloor(solid - target) && IsMatchingLandingSurface(near, solid) ? solid : under;

    internal static bool IsAboveInteractionFloor(Vector3 player, Vector3 floor, Vector3 target, float range, float? groundHeight = null)
    {
        var descent = player - floor;
        return descent.Y >= -0.25f && HorizontalSquared(descent) <= 0.25f * 0.25f &&
               IsInteractionApproachFloor(floor, target, range, groundHeight ?? target.Y);
    }

    internal static bool IsInteractionLandingPoint(Vector3 player, Vector3 floor, Vector3 target, float range, float? groundHeight = null) =>
        player.Y - floor.Y <= InteractionDescentHeight && IsAboveInteractionFloor(player, floor, target, range, groundHeight);

    internal static bool StaysOverInteractionFloor(Vector3 player, Vector3 floor)
    {
        var offset = player - floor;
        return offset.Y is >= -0.5f and <= InteractionDescentHeight + 0.5f &&
               HorizontalSquared(offset) <= 0.5f * 0.5f;
    }

    internal static bool CanRecheckInteractionLandingFloor(Vector3 player, Vector3 originalFloor)
    {
        var offset = player - originalFloor;
        return offset.Y is >= -0.5f and <= InteractionDescentHeight + 0.5f &&
               HorizontalSquared(offset) <= 1.5f * 1.5f;
    }

    internal enum BelowFloorAction { None, Wait, Recover }

    internal static BelowFloorAction CheckBelowFloor(Vector3 player, Vector3 floor, TimeSpan elapsed) =>
        !IsJustBelowInteractionFloor(player, floor) ? BelowFloorAction.None :
        IsWithinInteractionGroundingGrace(elapsed) ? BelowFloorAction.Wait : BelowFloorAction.Recover;

    internal static bool IsJustBelowInteractionFloor(Vector3 player, Vector3 floor)
    {
        var offset = player - floor;
        return offset.Y is >= -0.75f and < -0.5f && HorizontalSquared(offset) <= 0.5f * 0.5f;
    }

    internal static bool ReachesDestination(IReadOnlyList<Vector3> path, Vector3 start, Vector3 destination,
        float snapTolerance = 2.5f)
    {
        var endIndex = LastMeasuredIndex(path, destination);
        if (endIndex < 0)
            return false;

        var end = path[endIndex];
        var offset = end - destination;
        if (!(MathF.Abs(offset.Y) <= snapTolerance && HorizontalSquared(offset) <= snapTolerance * snapTolerance))
            return false;

        if (path is IWalkingEndpoint { HasMeasuredGroundEnd: true, EndsWithTransfer: true })
            return true;
        var previous = endIndex > 0 ? path[endIndex - 1] : start;
        var finalLeg = end - previous;
        return MathF.Abs(finalLeg.Y) <= MathF.Max(12f, 1.5f * MathF.Sqrt(HorizontalSquared(finalLeg)));
    }

    internal static int LastMeasuredIndex(IReadOnlyList<Vector3> path, Vector3 destination)
    {
        var endIndex = path.Count - 1;
        if (path is IWalkingEndpoint { HasMeasuredGroundEnd: true })
            return endIndex;

        return endIndex >= 0 && Vector3.DistanceSquared(path[endIndex], destination) < 0.01f ? endIndex - 1 : endIndex;
    }

    internal static bool FlightReachesDestination(IReadOnlyList<Vector3> path, Vector3 destination)
    {
        var index = LastMeasuredIndex(path, destination);
        return index >= 0 && Vector3.DistanceSquared(path[index], destination) <= 25f;
    }

    internal static bool MakesPartialProgress(Vector3 start, Vector3 endpoint, Vector3 destination) =>
        Vector3.Distance(start, endpoint) > 1.5f &&
        Vector3.Distance(endpoint, destination) + 1.5f < Vector3.Distance(start, destination);

    internal static bool TryGetExitApproach(IReadOnlyList<Vector3> path, Vector3 destination, out Vector3 approach)
    {
        approach = default;
        var index = LastMeasuredIndex(path, destination);
        if (index < 0 || index != path.Count - 2)
            return false;

        approach = path[index];
        return CanStepIntoExit(approach, destination);
    }

    internal static bool CanStepIntoExit(Vector3 approach, Vector3 destination)
    {
        var gap = destination - approach;
        return MathF.Abs(gap.Y) <= 2f && HorizontalSquared(gap) <= 12f * 12f;
    }

    internal static IEnumerable<Vector3> CenteredExitApproaches(Vector3 start, Vector3 trigger)
    {
        var towardPlayer = start - trigger;
        towardPlayer.Y = 0f;
        var distance = towardPlayer.Length();
        if (distance < 1f)
            yield break;

        var direction = towardPlayer / distance;
        var approach = trigger + direction * MathF.Min(6f, distance / 2f);
        var lateral = new Vector3(direction.Z, 0f, -direction.X) * 1.5f;
        yield return approach;
        yield return approach + lateral;
        yield return approach - lateral;
    }

    private static float HorizontalSquared(Vector3 delta) => delta.X * delta.X + delta.Z * delta.Z;
}
