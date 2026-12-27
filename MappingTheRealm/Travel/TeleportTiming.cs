using System;
using System.Numerics;

namespace MappingTheRealm;

internal static class TeleportTiming
{
    private const uint AlreadyUnderwayMessageId = 1665;
    private static readonly uint[] OccupiedMessageIds = [7725, 7730, 7731, 7732, 7733, 7735, 7738, 7739, 7750, 7771];
    internal static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(10);
    internal static readonly TimeSpan RestrictionConfirmation = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan CastHandoffGrace = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan ArrivalTimeout = TimeSpan.FromMinutes(1);

    internal static bool VesperTicketArrival(Vector3 position, int before, int after) =>
        after < before && Vector3.DistanceSquared(position, new(-394.465f, 23f, -351.01f)) < 15 * 15;

    internal static Exception? MeshWaitFailure(ref DateTime started, DateTime now, bool failed, bool building, string? destination = null, bool manualLoad = false)
    {
        if (failed) return new InvalidOperationException("The local mesh failed to load.");
        if (building)
        {
            started = default;
            return null;
        }
        if (manualLoad)
            return new InvalidOperationException("Automatic zone loading is off. Use /mtr reload or enable \"Automatically load cached zone data\".");
        if (started == default) started = now;
        var timeout = destination == null ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30);
        if (now - started < timeout) return null;
        return new TimeoutException(destination == null ? "Timed out waiting for the local mesh."
            : $"The destination mesh did not become ready for the {destination}.");
    }

    internal static bool IsRestrictionConfirmed(ref DateTime firstDenial, DateTime now)
    {
        if (firstDenial == default)
            firstDenial = now;
        return now - firstDenial >= RestrictionConfirmation;
    }

    internal static bool IsHandoffSettled(ref DateTime idleSince, DateTime now, bool busy)
    {
        if (busy)
        {
            idleSince = default;
            return false;
        }

        if (idleSince == default)
            idleSince = now;
        return now - idleSince >= CastHandoffGrace;
    }

    internal static bool WasCastInterrupted(float current, float total, bool acknowledged) =>
        !acknowledged && current >= 0f && total - current > 0.5f;

    internal static bool IsUnexpectedArrival(uint current, uint origin, uint destination) =>
        current != 0 && current != origin && current != destination;

    internal static bool WasRejectedWhileOccupied(bool occupiedRejection, bool sawCast, bool sawTransition, bool sawTicketPrompt) =>
        occupiedRejection && !sawCast && !sawTransition && !sawTicketPrompt;

    internal static bool CanRetrySilentRequest(bool retried, bool sawCast, bool sawTransition, bool sawTicketPrompt, bool sawGameError) =>
        !retried && !sawCast && !sawTransition && !sawTicketPrompt && !sawGameError;

    internal static bool IsBelowMinimumDistance(float? length, int minimum)
        => minimum > 0 && length is >= 0f && length < minimum;

    internal static bool IsRetryableStartRejection(string message, TimeSpan sinceRequest, Func<uint, string?> getLogMessage)
    {
        if (sinceRequest < TimeSpan.Zero || sinceRequest >= StartTimeout)
            return false;

        return string.Equals(message, getLogMessage(AlreadyUnderwayMessageId), StringComparison.Ordinal) ||
               sinceRequest <= TimeSpan.FromSeconds(1) &&
               Array.Exists(OccupiedMessageIds, id => string.Equals(message, getLogMessage(id), StringComparison.Ordinal));
    }

    internal static string? GetFailure(TimeSpan elapsed, TimeSpan idle, bool sawCast, bool sawTransition, bool ticketPromptOpen)
    {
        if (sawTransition)
            return elapsed >= ArrivalTimeout ? "The teleport started zoning, but the destination did not become ready in time." : null;
        if (ticketPromptOpen)
            return elapsed >= ArrivalTimeout ? "The teleport ticket confirmation was not answered in time." : null;
        if (idle < StartTimeout && elapsed < ArrivalTimeout)
            return null;
        return sawCast ? "The teleport cast started, but no zone transition followed."
            : "The teleport request was submitted, but no teleport cast or zone transition started.";
    }
}
