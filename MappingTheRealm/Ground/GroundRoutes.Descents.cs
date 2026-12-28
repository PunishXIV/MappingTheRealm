using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Transfers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace MappingTheRealm.Navigation.Terrain;

public static partial class GroundRoutes
{
    internal static bool SupportedFinish(Func<Aabb, BodyQueries?> collision, Vector3 from, Vector3 goal,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, bool landed = false)
    {
        if (Vector3.DistanceSquared(from, goal) > 4 || CrossesChange(from, goal, blocked) ||
            collision(new Aabb(from, from).Encapsulate(goal).Expand(2)) is not { } body ||
            !body.Clear(from) || !body.Clear(goal) || !body.SweepClear(from, goal)) return false;
        if (landed && !body.StandingFace(from, 0.1f, out _))
        {
            if (!body.GroundSphereSupport(from, GroundTiles.Body.StepHeight, out var plane, out var contact) ||
                MathF.Abs(contact.Y - from.Y) > 0.08f || MathF.Abs(plane - from.Y) > GroundTiles.Body.StepHeight ||
                Vector3.Dot((contact - from) with { Y = 0 }, goal - contact) <= 0 ||
                !body.SweepClear(from, contact) || !Supported(body, contact, goal)) return false;
            from.Y = plane;
        }
        for (int i = 0; i <= 20; i++)
            if (!body.StandingFace(Vector3.Lerp(from, goal, i / 20f), 0.1f, out _)) return false;
        return true;
    }

    internal static RouteResult? LedgeStep(Func<Aabb, BodyQueries?> collision, Vector3 from, Vector3 goal,
        IReadOnlyList<(Vector2 Min, Vector2 Max)> blocked, float maxDrop, CancellationToken cancel)
    {
        if (from.Y < goal.Y && SupportedFinish(collision, from, goal, blocked))
            return new(true, "walk up supported rim", [from, goal], Vector3.Distance(from, goal), default, [], [], 1);
        var delta = new Vector2(goal.X - from.X, goal.Z - from.Z);
        if (from.Y - goal.Y <= GroundTiles.Body.StepHeight || from.Y - goal.Y > maxDrop ||
            delta.LengthSquared() > 1.5f * 1.5f || CrossesChange(from, goal, blocked) ||
            collision(new Aabb(from, from).Encapsulate(goal).Expand(3)) is not { } body ||
            !body.StandingFace(from, 0.15f, out _) || !body.Clear(from) ||
            !body.StandingFace(goal, 0.15f, out _) || !body.Clear(goal)) return null;

        maxDrop = Math.Min(maxDrop, from.Y - goal.Y + 1);
        ReadOnlySpan<int> rates = [30, 36, 60, 90, 120, 144];
        var physics = new JumpPhysics();
        var replay = new Replay(body, GroundTiles.Body, physics);
        var heading = MathF.Atan2(delta.Y, delta.X);
        var trace = new List<ReplayFrame>();
        var candidates = new List<(float Angle, Vector3 End, float Speed, int Frames)>();
        var jump = body.GroundSphereSupport(from, GroundTiles.Body.StepHeight, out _, out _, out var normal)
            && BodyQueries.TooSteepToHold(normal);
        ReadOnlySpan<float> speeds = jump ? [0.5f, 0.7f, 0.9f] : [0.45f];
        var increment = MathF.PI / (jump ? 90 : 36);
        foreach (var speed in speeds)
        for (int i = 0; i < (jump ? 180 : 72); ++i)
        {
            cancel.ThrowIfCancellationRequested();
            var angle = heading + i * increment;
            if (!Lands(angle, 60, speed, out var end)) continue;
            var frames = trace.FindIndex(static frame => frame.Airborne);
            if (frames >= 0) candidates.Add((angle, end, speed, jump ? 0 : frames));
        }

        ReadOnlySpan<float> turns = [0f, -increment, increment];
        foreach (var (angle, end, speed, _) in candidates.OrderBy(c => c.Frames).ThenBy(c => Vector3.DistanceSquared(c.End, goal)))
        {
            cancel.ThrowIfCancellationRequested();
            var depth = from.Y - end.Y;
            var stable = true;
            foreach (var turn in turns)
            {
                if (!jump && (!Check(turn, 60, 0.3f) || !Check(turn, 60, 0.6f))) { stable = false; break; }
                foreach (var rate in rates)
                    if (!Check(turn, rate, speed)) { stable = false; break; }
                if (!stable) break;
            }
            if (!stable) continue;

            bool Check(float turn, int rate, float walkSpeed)
            {
                if (!Lands(angle + turn, rate, walkSpeed, out var hit) || Vector3.DistanceSquared(end, hit) > 0.2f * 0.2f)
                    return false;
                depth = Math.Max(depth, from.Y - hit.Y);
                return true;
            }

            var direction = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            return new(true, jump ? "jump from intermediate ledge" : "slow step from intermediate ledge", [from, end, goal],
                Vector3.Distance(from, end) + Vector3.Distance(end, goal), default,
                [new(0, TransferKind.Drop, direction, -1, -1)],
                [new(TransferKind.Drop, 0, 0, direction, WalkOffDrop: depth)
                    { WalkInput = speed / (jump ? physics.RunSpeed : TransferGenerator.WalkSpeed), LedgeJump = jump }], 1);
        }
        return null;

        bool Lands(float angle, int rate, float walkSpeed, out Vector3 end)
        {
            trace.Clear();
            var result = replay.Simulate(from, new(MathF.Cos(angle), MathF.Sin(angle)), 0,
                walkSpeed, 0, jump, 1f / rate, maxDrop, trace);
            end = result.Landing;
            if (result.Outcome != ReplayOutcome.Landed || from.Y - end.Y <= GroundTiles.Body.StepHeight ||
                from.Y - end.Y > maxDrop ||
                Vector3.DistanceSquared(end, goal) > 1 || CrossesChange(from, end, blocked) ||
                CrossesChange(end, goal, blocked) || !body.SweepClear(end, goal)) return false;
            if (jump)
            {
                var lifted = false;
                for (int j = 1; j < trace.Count; j++)
                {
                    var p = trace[j].Feet;
                    lifted |= p.Y > from.Y + GroundTiles.Body.StepHeight;
                    if (trace[j - 1].Airborne && p.Y > goal.Y + GroundTiles.Body.StepHeight &&
                        p.X == trace[j - 1].Feet.X && p.Z == trace[j - 1].Feet.Z) return false;
                }
                if (!lifted) return false;
            }
            for (int j = 0; j < 10; j++)
                if (!body.StandingFace(Vector3.Lerp(end, goal, j / 10f), 0.15f, out _)) return false;
            return true;
        }
    }

    private static IEnumerable<(int Piece, GroundCrossing Crossing)> RidgeDescents(NavWorld world,
        PointLocator locator, BodyQueries body, PieceReach reach, Vector3 goal, Func<int, bool> accepts,
        float maxDrop, CancellationToken cancel)
    {
        if (!body.StandingFace(goal, 0.15f, out _) || !body.Clear(goal)) yield break;
        var soup = body.Soup;
        var exits = new HashSet<Vector3>();
        var bounds = new Aabb(goal + new Vector3(-3, GroundTiles.Body.StepHeight, -3),
            goal + new Vector3(3, Math.Min(maxDrop, 12), 3));
        for (int i = 0; i < soup.Count; i++)
        {
            if ((i & 255) == 0) cancel.ThrowIfCancellationRequested();
            if ((soup.Flags[i] & TriangleFlags.Walkable) == 0 || !bounds.Intersects(soup.TriangleBounds[i])) continue;
            var a = soup.A[i];
            var b = soup.B[i];
            var c = soup.C[i];
            Edge(a, b);
            Edge(b, c);
            Edge(c, a);
        }

        void Edge(Vector3 a, Vector3 b)
        {
            var edge = new Vector2(b.X - a.X, b.Z - a.Z);
            if (edge.LengthSquared() < 0.01f) return;
            var t = Vector2.Dot(new(goal.X - a.X, goal.Z - a.Z), edge) / edge.LengthSquared();
            if (t <= 0 || t >= 1) return;
            var exit = Vector3.Lerp(a, b, t);
            if (bounds.Contains(exit)) exits.Add(exit);
        }

        var entries = new List<(long Poly, Vector3 Point)>();
        foreach (var exit in exits.OrderBy(p => Vector3.DistanceSquared(p, goal)).Take(64))
        {
            cancel.ThrowIfCancellationRequested();
            if (!SlideClear(body, exit, goal, out var end) || exit.Y - end.Y > maxDrop) continue;
            entries.Clear();
            locator.Within(exit, 3, 3, entries);
            var seen = new HashSet<int>();
            foreach (var (poly, entry) in entries.OrderBy(o => Vector3.DistanceSquared(o.Point, exit)))
            {
                var piece = reach.PieceOf(poly);
                if (!accepts(piece) || seen.Contains(piece) || Vector3.DistanceSquared(entry, exit) > 16) continue;
                var crossing = new GroundCrossing(entry, exit, goal) { Source = world, SlideLanding = end };
                if (!crossing.Supported(body)) continue;
                seen.Add(piece);
                yield return (piece, crossing);
            }
        }
    }

    private static bool SlideClear(BodyQueries body, Vector3 exit, Vector3 goal, out Vector3 end)
    {
        end = default;
        var across = (goal - exit) with { Y = 0 };
        var distance = across.Length();
        if (distance < GroundTiles.Body.Radius || distance > 3 || exit.Y <= goal.Y) return false;
        var direction = across / distance;
        var depth = exit.Y - goal.Y;
        var previous = 0f;
        for (int i = 1; i <= 6; i++)
        {
            var probe = exit + across * (i / 8f);
            if (!body.Raycast(probe, -Vector3.UnitY, depth, out var drop, out var face) || drop <= previous) return false;
            var soup = body.Soup;
            var a = soup.A[face];
            var normal = Vector3.Normalize(Vector3.Cross(soup.B[face] - a, soup.C[face] - a));
            if (normal.Y <= 0 || normal.Y >= GroundTiles.Body.CosMaxSlope ||
                Vector3.Dot(normal, direction) < 0.8f || !body.Clear(probe - Vector3.UnitY * drop + direction * GroundTiles.Body.Radius)) return false;
            previous = drop;
        }
        end = goal + direction * (GroundTiles.Body.Radius + 0.1f);
        if (!body.NearestSupport(end, GroundTiles.Body.StepHeight, out var y)) return false;
        end.Y = y;
        if (!body.SweepClear(end with { Y = exit.Y }, end) || !body.SweepClear(end, goal)) return false;
        for (int i = 1; i < 6; i++)
            if (!body.StandingFace(Vector3.Lerp(end, goal, i / 6f), 0.15f, out _)) return false;
        return true;
    }
}
