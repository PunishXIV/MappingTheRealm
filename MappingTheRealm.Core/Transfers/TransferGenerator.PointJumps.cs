using System.Numerics;
using System.Runtime.InteropServices;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;

namespace MappingTheRealm.Transfers;

public sealed partial class TransferGenerator
{
    private record struct JumpSpot(float X, float Z, long Poly, float MinY, float MaxY, float Distance)
    {
        internal uint RejectedSpeeds;
    }

    private static readonly IComparer<JumpSpot> SpotOrder =
        Comparer<JumpSpot>.Create(static (x, y) => x.Distance.CompareTo(y.Distance));

    private const int OnDemandTakeoffs = 3;
    private readonly List<JumpSpot> jumpSpots = [];

    #pragma warning disable CA1068
    public (Vector3 Takeoff, long Poly, JumpPlan Plan)? JumpTo(NavWorld world, long start, Vector3 target, float tolerance,
        float[] rates, int budget, CancellationToken cancel = default, bool runningOnly = false)
    {
        var component = world.PolygonComponents.Pieces;
        var piece = component[PolyRef.Tile(start)][PolyRef.Poly(start)];
        _ = rates[0];
        jumpSpots.Clear();
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var tile = world.Tiles[t];
            for (var p = 0; p < tile.PolyCount; p++)
            {
                if ((p & 255) == 0) cancel.ThrowIfCancellationRequested();
                if (component[t][p] != piece)
                    continue;
                var n = tile.EdgeCount(p);
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                for (var e = 0; e < n; e++)
                {
                    var v = tile.VertexOf(p, e);
                    (minX, maxX, minZ, maxZ) = (MathF.Min(minX, tile.X[v]), MathF.Max(maxX, tile.X[v]), MathF.Min(minZ, tile.Z[v]), MathF.Max(maxZ, tile.Z[v]));
                }
                AddJumpSpots(tile, PolyRef.Make(t, p), target, minX, maxX, minZ, maxZ);
            }
        }
        return SearchPointJump(target, tolerance, rates, budget, runningOnly, cancel);
    }
    #pragma warning restore CA1068

    private (Vector3 Takeoff, long Poly, JumpPlan Plan)? JumpAcrossGap(NavTile tile, Bounds[] bounds,
        int[] component, int source, Vector3 target, bool normalGap, CancellationToken cancel)
    {
        int piece = component[source];
        jumpSpots.Clear();
        for (int p = 0; p < tile.PolyCount; ++p)
        {
            if ((p & 255) == 0) cancel.ThrowIfCancellationRequested();
            if (component[p] != piece)
                continue;
            ref readonly var box = ref bounds[p];
            AddJumpSpots(tile, PolyRef.Make(0, p), target, box.MinX, box.MaxX, box.MinZ, box.MaxZ);
        }
        jumpSpots.Sort(SpotOrder);
        return TryJumpSpots(target, LandingTolerance, GenerationRates, 1000, true, false, normalGap, cancel);
    }

    public (Vector3 Takeoff, long Poly, JumpPlan Plan)? JumpTo(NavWorld world, PointLocator locator, List<long> polygons,
        Vector3 target, float tolerance, float[] rates, int budget, bool runningOnly, CancellationToken cancel,
        bool requireFooting = false)
    {
        _ = rates[0];
        jumpSpots.Clear();
        foreach (var poly in polygons)
        {
            cancel.ThrowIfCancellationRequested();
            var t = PolyRef.Tile(poly);
            var (minX, maxX, minZ, maxZ) = locator.PolygonBounds(t, PolyRef.Poly(poly));
            AddJumpSpots(world.Tiles[t], poly, target, minX, maxX, minZ, maxZ);
        }
        return SearchPointJump(target, tolerance, rates, budget, runningOnly, cancel, requireFooting);
    }

    private (Vector3 Takeoff, long Poly, JumpPlan Plan)? SearchPointJump(Vector3 target, float tolerance, float[] rates,
        int budget, bool runningOnly, CancellationToken cancel, bool requireFooting = false)
    {
        jumpSpots.Sort(SpotOrder);
        var normal = TryJumpSpots(target, tolerance, rates, budget, false, runningOnly, false, cancel, requireFooting);
        if (normal.HasValue) return normal;

        extended = true;
        try { return TryJumpSpots(target, tolerance, rates, budget, false, runningOnly, false, cancel, requireFooting); }
        finally { extended = false; }
    }

    private void AddJumpSpots(NavTile tile, long poly, Vector3 target, float minX, float maxX, float minZ, float maxZ)
    {
        var p = PolyRef.Poly(poly);
        var goal = new Vector2(target.X, target.Z);
        var (minY, maxY) = (tile.PolyMinY[p], tile.PolyMaxY[p]);
        var reach = MathF.Max(Reach(target.Y - minY), Reach(target.Y - maxY));
        if (Vector2.Distance(Vector2.Clamp(goal, new(minX, minZ), new(maxX, maxZ)), goal) > reach)
            return;
        var ring = tile.PolyVerts.AsSpan(tile.PolyStart[p], tile.EdgeCount(p));
        var (firstX, lastX) = TakeoffRange(minX, maxX, target.X, reach);
        var (firstZ, lastZ) = TakeoffRange(minZ, maxZ, target.Z, reach);
        for (var x = firstX; x <= lastX; x += PeakSpacing)
            for (var z = firstZ; z <= lastZ; z += PeakSpacing)
            {
                var distance = Vector2.Distance(new(x, z), goal);
                if (!(distance <= reach))
                    continue;

                var inside = true;
                int va = ring[0];
                for (var e = 1; e <= ring.Length; e++)
                {
                    int vb = e == ring.Length ? ring[0] : ring[e];
                    inside = (tile.X[vb] - tile.X[va]) * (z - tile.Z[va]) - (tile.Z[vb] - tile.Z[va]) * (x - tile.X[va]) >= 0;
                    if (!inside)
                        break;
                    va = vb;
                }
                if (inside)
                    jumpSpots.Add(new(x, z, poly, minY, maxY, distance));
            }
    }

    internal static (float First, float Last) TakeoffRange(float min, float max, float target, float reach)
    {
        var first = MathF.Ceiling(min / PeakSpacing) * PeakSpacing;
        if (max - min <= reach) return (first, max);
        var last = MathF.Floor(max / PeakSpacing) * PeakSpacing;
        while (first < target && first <= last && AxisDistance(first) > reach)
            first += PeakSpacing;
        while (last > target && last >= first && AxisDistance(last) > reach)
            last -= PeakSpacing;
        return (first, last);

        float AxisDistance(float point) => Vector2.Distance(new(point, 0), new(target, 0));
    }

    private struct JumpSelection(float tolerance, int budget, bool firstSuccess)
    {
        private int improvements;
        private bool improved;

        public readonly bool FirstSuccess => firstSuccess;
        public (Vector3 Takeoff, long Poly, JumpPlan Plan)? Best { get; private set; }
        public float MaxError { get; private set; } = firstSuccess ? LandingTolerance : float.MinNumber(tolerance, LandingTolerance);

        public bool TrySpend() => budget-- > 0;

        public void Consider(Vector3 takeoff, long poly, TransferKind kind, float rest, float error, Vector2 direction)
        {
            var qualifies = error <= tolerance && (Best is not { } winner || error < winner.Plan.LandingError - 0.01f);
            if (!qualifies) return;
            Best = (takeoff, poly, new JumpPlan(kind, rest, error, direction));
            improved = true;
            if (!firstSuccess) MaxError = MathF.BitDecrement(error - 0.01f);
        }

        public bool CompleteTakeoff()
        {
            if (!improved) return false;
            improved = false;
            return firstSuccess || ++improvements >= OnDemandTakeoffs;
        }
    }

    private Vector3? ResolveTakeoff(in JumpSpot spot)
    {
        var (x, z, _, minY, maxY, distance) = spot;
        body.Supports(x, z, minY - 0.1f, maxY + 0.1f, scratch);
        var height = scratch.Count > 0 ? scratch[^1] : body.HeldPastEdge(new(x, maxY, z), scratch, out var held) ? held : float.NaN;
        if (extended && float.IsNaN(height))
            height = RollingSpot(x, z, minY, maxY);
        if (float.IsNaN(height) || distance < 0.3f) return null;
        var takeoff = new Vector3(x, height, z);
        return body.Clear(takeoff) && !PressedInWater(body, TransferKind.Jump, takeoff) ? takeoff : null;
    }

    private bool EvaluateTakeoff(ref JumpSpot spot, Vector3 takeoff, Vector3 target, float[] rates, bool runningOnly,
        ref JumpSelection selection, bool straightOnly)
    {
        var goal = new Vector2(target.X, target.Z);
        var (x, z, _, _, _, distance) = spot;
        var aim = (goal - new Vector2(x, z)) / distance;
        var reserve = MathF.Max(DepthReserve, takeoff.Y - target.Y + DepthReserve - JumpDownLimit);
        var speeds = SpeedsFor(distance, target.Y - takeoff.Y);
        for (var speed = 0; speed < Math.Min(PeakSpeeds, speeds.Length); speed++)
        {
            var (kind, rest) = speeds[speed];
            if (runningOnly && kind != TransferKind.Jump)
                continue;
            if (!selection.TrySpend()) return false;
            var bit = 1u << speed;
            if ((spot.RejectedSpeeds & bit) != 0)
                continue;
            if (Replays(kind, rest, takeoff, target, aim, rates.AsSpan(0, 1), uneven: true, reserve: reserve)
                is not ({ } straightError, var straightBump))
            {
                if (!selection.FirstSuccess && !extended && trace.HasFrames && !validationReplay.BlockedOnDescent)
                    spot.RejectedSpeeds |= bit;
                continue;
            }
            foreach (var turn in FitTurns)
            {
                if (straightOnly && turn != 0) break;
                var turned = Rotate(aim, turn);
                var reuse = turn == 0 && BitConverter.SingleToInt32Bits(aim.X) == BitConverter.SingleToInt32Bits(turned.X)
                    && BitConverter.SingleToInt32Bits(aim.Y) == BitConverter.SingleToInt32Bits(turned.Y);
                if (Replays(kind, rest, takeoff, target, turned, rates.AsSpan(reuse ? 1 : 0), uneven: true,
                    reserve: reserve, worst: reuse ? straightError : 0, bumped: reuse && straightBump,
                    maxError: selection.MaxError) is ({ } error, _))
                    selection.Consider(takeoff, spot.Poly, kind, rest, error, turned);
            }
        }
        return true;
    }

    private (Vector3 Takeoff, long Poly, JumpPlan Plan)? TryJumpSpots(Vector3 target, float tolerance, float[] rates,
        int budget, bool firstSuccess, bool runningOnly, bool normalGap, CancellationToken cancel, bool requireFooting = false)
    {
        var selection = new JumpSelection(tolerance, budget, firstSuccess);
        var profile = normalGap ? BuildProfile.Current : null;
        var stage = (int)BuildProfile.Stage.NormalGap;
        var startReplays = profile?.Replays[stage] ?? 0;
        var startTicks = profile?.ReplayTicks[stage] ?? 0;
        var row = new BuildProfile.JumpToCall { Wave = profile?.Wave ?? -1, Target = target, SpotsGenerated = jumpSpots.Count, SuccessRank = -1,
            NearestDistance = float.NaN, LandingDistance = float.NaN, Rise = float.NaN };
        try
        {
            foreach (ref var spot in CollectionsMarshal.AsSpan(jumpSpots))
            {
                cancel.ThrowIfCancellationRequested();
                if (ResolveTakeoff(spot) is not { } takeoff) continue;
                if (requireFooting)
                {
                    var ahead = takeoff + (target - takeoff) * (0.15f / spot.Distance);
                    body.Supports(ahead.X, ahead.Z, takeoff.Y - 0.15f, takeoff.Y + 0.15f, scratch);
                    if (scratch.Count == 0) continue;
                    if (runningOnly && target.Y > takeoff.Y)
                    {
                        var travel = physics.RunSpeed * (physics.WindUp + Dt);
                        var launch = takeoff + ((target - takeoff) with { Y = 0 }) * (travel / spot.Distance);
                        if (body.GroundSphereSupport(launch, bodyParams.StepHeight, out var y) &&
                            y + physics.Apex < target.Y) continue;
                    }
                }
                var distance = spot.Distance;
                if (row.SpotsTried == 0) row.NearestDistance = distance;
                var rank = row.SpotsTried++;
                if (profile?.CurrentJumpTo is { } call) call.SpotTakeoff = takeoff;
                if (!EvaluateTakeoff(ref spot, takeoff, target, rates, runningOnly, ref selection,
                    requireFooting && runningOnly && target.Y > takeoff.Y))
                    return selection.Best;
                if (profile is not null)
                {
                    var ticks = profile.ReplayTicks[stage] - startTicks;
                    switch (row.SpotsTried)
                    {
                        case 8: row.Ticks8 = ticks; break;
                        case 16: row.Ticks16 = ticks; break;
                        case 32: row.Ticks32 = ticks; break;
                        case 64: row.Ticks64 = ticks; break;
                        case 128: row.Ticks128 = ticks; break;
                    }
                }
                if (selection.CompleteTakeoff())
                {
                    row.SuccessRank = rank;
                    row.LandingDistance = distance;
                    row.Rise = target.Y - takeoff.Y;
                    row.Kind = selection.Best!.Value.Plan.Kind;
                    row.Rest = selection.Best.Value.Plan.Rest;
                    break;
                }
            }
            return selection.Best;
        }
        finally
        {
            if (profile is not null)
            {
                row.Replays = profile.Replays[stage] - startReplays;
                row.ReplayTicks = profile.ReplayTicks[stage] - startTicks;
                profile.JumpToCalls.Add(row);
            }
        }
    }

    private float RollingSpot(float x, float z, float minY, float maxY)
    {
        for (var y = maxY; y >= minY - bodyParams.StepHeight; y -= 0.05f)
        {
            var feet = new Vector3(x, y, z);
            if (!body.GroundSphereSupport(feet with { Y = y + 0.02f }, bodyParams.StepHeight + 0.02f, out var plane)
                || plane > y + 0.02f || y - plane > bodyParams.StepHeight)
                continue;
            if (!body.HasSupport(x, z, plane - BodyQueries.BroadThreshold, plane - 0.02f) && body.Clear(feet with { Y = plane }))
                return plane;
        }
        return float.NaN;
    }
}
