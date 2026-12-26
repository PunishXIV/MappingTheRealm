using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation.Movement;

internal sealed class StallRetries
{
    internal const int Limit = 3;
    private const float SamePlace = 3;
    private readonly List<(Vector3 Place, int Count)> places = [];

    internal void Reset() => places.Clear();

    internal bool TryAgain(Vector3 position)
    {
        var i = places.FindIndex(p => Vector3.DistanceSquared(p.Place, position) <= SamePlace * SamePlace);
        if (i < 0)
        {
            places.Add((position, 1));
            return true;
        }
        if (places[i].Count >= Limit) return false;
        places[i] = (places[i].Place, places[i].Count + 1);
        return true;
    }
}

internal struct WalkOscillation
{
    private Vector2 last;
    private int reversals;

    internal bool Observe(Vector3 step)
    {
        var current = new Vector2(step.X, step.Z);
        if (current.LengthSquared() >= .05f * .05f)
        {
            if (Vector2.Dot(current, last) < 0) reversals++;
            last = current;
        }
        return reversals >= 6;
    }
}

internal struct StallTimer
{
    internal const int BoardingTimeoutMs = 3000;
    private int milliseconds;

    internal void Reset() => milliseconds = 0;

    internal void Accept(RouteCursor previous, bool retry)
    {
        if (!retry || previous.Count == 0) Reset();
    }

    internal bool Observe(Vector3 position, Vector3 previous, TimeSpan delta, float minimumSpeed, int timeout,
        WaypointKind next, bool riding)
    {
        if (riding)
        {
            Reset();
            return false;
        }
        return Observe(position, previous, delta, minimumSpeed,
            next == WaypointKind.ClientPath ? Math.Max(timeout, BoardingTimeoutMs) : timeout);
    }

    internal bool Observe(Vector3 position, Vector3 previous, TimeSpan delta, float minimumSpeed, int timeout)
    {
        var elapsed = delta.Milliseconds;
        var speed = Vector3.Distance(position, previous) / (elapsed / 1000f);
        milliseconds = speed <= minimumSpeed ? milliseconds + elapsed : 0;
        return milliseconds >= timeout;
    }
}
