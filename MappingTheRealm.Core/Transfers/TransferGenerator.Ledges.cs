using System.Numerics;
using MappingTheRealm.Ground;

namespace MappingTheRealm.Transfers;

public sealed partial class TransferGenerator
{
    private void OverhangSearch(Replay replay, PointLocator locator, List<Edge> edges, int[][] component,
        List<(int, Vector3, Vector3, long, Vector2, TransferKind, float, float)> items, bool[]? takeoffMask, CancellationToken cancel)
    {
        var supports = new List<float>();
        foreach (var (p, kind, a, b, outward) in edges)
        {
            if (kind != EdgeKind.Ledge)
                continue;
            var length = Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
            for (var along = MathF.Min(0.5f * Spacing, 0.5f * length); along < length; along += Spacing)
            {
                cancel.ThrowIfCancellationRequested();
                var edge = Vector3.Lerp(a, b, along / length);
                body.Supports(edge.X + outward.X * 0.3f, edge.Z + outward.Y * 0.3f, body.Soup.Bounds.Min.Y, edge.Y - bodyParams.StepHeight, supports);
                if (supports.Count == 0 || edge.Y - supports[^1] <= JumpUpLimit + HeightSlack)
                    continue;
                foreach (var d in OverhangDistances)
                {
                    var (x, z) = (edge.X + outward.X * d, edge.Z + outward.Y * d);
                    body.Supports(x, z, edge.Y - JumpUpLimit - HeightSlack, edge.Y - bodyParams.StepHeight, supports);
                    if (supports.Count == 0 || new Vector3(x, supports[^1], z) is var takeoff && !body.Clear(takeoff)
                        || locator.Locate(takeoff, 0.3f) is var from && (from == PolyRef.None || PolyRef.Tile(from) != 0
                            || takeoffMask is not null && !takeoffMask[PolyRef.Poly(from)]))
                        continue;
                    var aim = new Vector2(edge.X - outward.X * AimInset, edge.Z - outward.Y * AimInset);
                    var distance = Vector2.Distance(aim, new(x, z));
                    var direction = (aim - new Vector2(x, z)) / distance;
                    if (BuildProfile.Current is { } overhangProfile) overhangProfile.SourcePoly = PolyRef.Poly(from);
                    var speeds = SpeedsFor(distance, edge.Y - takeoff.Y);
                    foreach (var (jumpKind, rest) in speeds[..Math.Min(PeakSpeeds, speeds.Length)])
                    {
                        var penalty = jumpKind switch
                        {
                            TransferKind.WalkJump => WalkJumpPenalty,
                            TransferKind.StandingJump => StandingJumpPenalty,
                            _ => JumpPenalty,
                        };
                        if (Simulate(replay, jumpKind, takeoff, direction, Dt, DepthReserve, rest) is { Outcome: ReplayOutcome.Landed } result
                            && !trace.LeavesSolid(result.Landing)
                            && Keep(locator, PolyRef.Poly(from), takeoff, result.Landing, direction, jumpKind, penalty, rest) is { } kept
                            && component[PolyRef.Tile(kept.Item4)][PolyRef.Poly(kept.Item4)] == component[0][p])
                        {
                            items.Add(kept);
                            goto next;
                        }
                    }
                }
                next:;
            }
        }
    }

    private void PeakSearch(Replay replay, PointLocator locator, NavWorld world, List<Edge> edges, List<long> targets, int[][] component,
        Dictionary<int, (float MinX, float MaxX, float MinZ, float MaxZ)> pieceSize,
        List<(int, Vector3, Vector3, long, Vector2, TransferKind, float, float)> items, CancellationToken cancel)
    {
        int Piece(long polyRef) => component[PolyRef.Tile(polyRef)][PolyRef.Poly(polyRef)];
        float Width(int piece) => MathF.Max(pieceSize[piece].MaxX - pieceSize[piece].MinX, pieceSize[piece].MaxZ - pieceSize[piece].MinZ);
        var small = new Dictionary<int, float>();
        foreach (var target in targets)
        {
            var (t, q) = (PolyRef.Tile(target), PolyRef.Poly(target));
            if (Width(component[t][q]) < SmallPiece)
                small[component[t][q]] = MathF.Min(small.GetValueOrDefault(component[t][q], float.MaxValue), world.Tiles[t].PolyMinY[q]);
        }
        var sources = edges.GroupBy(e => component[0][e.Poly]).Where(g => Width(g.Key) < PeakSource)
            .ToDictionary(g => g.Key, g => (Edges: g.ToList(), Low: g.Min(e => MathF.Min(e.A.Y, e.B.Y)), High: g.Max(e => MathF.Max(e.A.Y, e.B.Y))));
        var landed = items.ToLookup(c => (component[0][c.Item1], Piece(c.Item4)));
        var takeoffs = new List<(Vector3 Point, int Poly, EdgeKind Kind, Vector2 Outward)>();
        var ordered = new List<(Vector3 Point, int Poly, EdgeKind Kind, Vector2 Outward, float Distance, int Index)>();
        foreach (var (piece, minY) in small)
        {
            var box = pieceSize[piece];
            var centre = new Vector2((box.MinX + box.MaxX) / 2, (box.MinZ + box.MaxZ) / 2);
            Vector2[] aims = [centre, .. new Vector2[] { new(box.MinX, box.MinZ), new(box.MaxX, box.MinZ), new(box.MaxX, box.MaxZ), new(box.MinX, box.MaxZ) }
                .Select(c => c + Vector2.Normalize(centre - c) * CornerInset)];
            foreach (var (source, (sourceEdges, low, high)) in sources)
            {
                var extent = pieceSize[source];
                if (source == piece || minY - high > JumpUpLimit + HeightSlack || minY - low <= bodyParams.StepHeight
                    || centre.X < extent.MinX - MaxReach || centre.X > extent.MaxX + MaxReach || centre.Y < extent.MinZ - MaxReach || centre.Y > extent.MaxZ + MaxReach
                    || landed[(source, piece)].Any(Holds))
                    continue;
                takeoffs.Clear();
                foreach (var (p, kind, a, b, outward) in sourceEdges)
                {
                    if (minY - a.Y <= bodyParams.StepHeight || minY - a.Y > JumpUpLimit + HeightSlack)
                        continue;
                    var length = Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z));
                    for (var along = 0.5f * PeakSpacing; along < length; along += PeakSpacing)
                    {
                        var edgePoint = Vector3.Lerp(a, b, along / length);
                        var at = new Vector2(edgePoint.X, edgePoint.Z);
                        var near = Vector2.Clamp(at, new(box.MinX, box.MinZ), new(box.MaxX, box.MaxZ));
                        if (Vector2.Distance(at, near) > Reach(JumpUpLimit) || Vector2.Dot(centre - at, outward) <= 0)
                            continue;
                        foreach (var inset in PeakInsets)
                        {
                            var inside = new Vector3(edgePoint.X - outward.X * inset, edgePoint.Y, edgePoint.Z - outward.Y * inset);
                            if ((body.HighestSupport(inside, bodyParams.StepHeight, out var h) || body.HeldPastEdge(inside, scratch, out h))
                                && body.Clear(inside with { Y = h }))
                                takeoffs.Add((inside with { Y = h }, p, kind, outward));
                        }
                    }
                }
                if (Search() is { } found)
                    items.Add(found);

                (int, Vector3, Vector3, long, Vector2, TransferKind, float, float)? Search()
                {
                    var budget = PeakBudget;
                    ordered.Clear();
                    for (var i = 0; i < takeoffs.Count; i++)
                    {
                        var c = takeoffs[i];
                        ordered.Add((c.Point, c.Poly, c.Kind, c.Outward,
                            Vector2.Distance(new(c.Point.X, c.Point.Z), centre), i));
                    }
                    ordered.Sort(static (a, b) =>
                    {
                        var result = a.Distance.CompareTo(b.Distance);
                        return result != 0 ? result : a.Index.CompareTo(b.Index);
                    });
                    foreach (var aim in aims)
                        foreach (var (takeoff, p, kind, outward, _, _) in ordered)
                        {
                            cancel.ThrowIfCancellationRequested();
                            var here = new Vector2(takeoff.X, takeoff.Z);
                            var distance = Vector2.Distance(aim, here);
                            if (distance < 0.3f || Vector2.Dot((aim - here) / distance, outward) < 0.2f)
                                continue;
                            var speeds = SpeedsFor(distance, JumpUpLimit);
                            foreach (var (jumpKind, rest) in speeds[..Math.Min(PeakSpeeds, speeds.Length)])
                            {
                                if (budget-- <= 0)
                                    return null;
                                if (Jump(replay, locator, p, takeoff, (aim - here) / distance, kind, jumpKind, rest, 0, slope: true) is { } jump
                                    && Piece(jump.Item4) == piece && Holds(jump))
                                    return jump;
                            }
                        }
                    return null;
                }
            }
        }
    }

    private static void EdgePoints(Vector3 a, Vector3 b, bool small, bool narrow, List<(float K, Vector3 Point, int Toward)> points)
    {
        points.Clear();
        if (small)
        {
            var count = Math.Max(1, (int)(Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z)) / SmallSpacing));
            for (var i = 0; i < count; i++)
                points.Add((i, Vector3.Lerp(a, b, (i + 0.5f) / count), -1));
            return;
        }
        var (from, to) = MathF.Abs(b.X - a.X) >= MathF.Abs(b.Z - a.Z) ? (a.X, b.X) : (a.Z, b.Z);
        var first = MathF.Ceiling(MathF.Min(from, to) / Spacing);
        for (var k = first; k * Spacing < MathF.Max(from, to); k++)
            points.Add((k, Vector3.Lerp(a, b, (k * Spacing - from) / (to - from)), -1));
        if (narrow && first * Spacing >= MathF.Max(from, to))
            points.Add((0, Vector3.Lerp(a, b, 0.5f), -1));
    }

    private static bool TooNear(List<(float K, Vector3 Point, int Toward)> points, Vector2 on)
    {
        foreach (var point in points)
            if (Vector2.Distance(new(point.Point.X, point.Point.Z), on) < AimedSpacing)
                return true;
        return false;
    }
}
