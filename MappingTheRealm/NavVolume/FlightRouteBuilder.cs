using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Node = MappingTheRealm.Navigation.NavVolume.VoxelPathfind.Node;
using Point = MappingTheRealm.Navigation.NavVolume.VoxelPathfind.PathPoint;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed class FlightRouteBuilder(VoxelMap map, Func<Point, Point, bool> clear)
{
    public List<Point> Trace(ReadOnlySpan<Node> nodes, int end, bool crossings)
    {
        if (end >= nodes.Length)
            return [];

        var path = new List<Point> { Waypoint(in nodes[end]) };
        for (int id = end; id != nodes[id].ParentIndex; id = nodes[id].ParentIndex)
        {
            ref readonly var child = ref nodes[id];
            ref readonly var parent = ref nodes[child.ParentIndex];
            if (child.EnteredViaLink)
            {
                path.Add(new(parent.Leaf, child.LinkStart, WaypointKind.ClientPath));
                if ((child.LinkStart - parent.Position).LengthSquared() > .0001f)
                    path.Add(Waypoint(in parent));
            }
            else if (crossings)
            {
                var ray = new VoxelSearch.FlightRay(map, child.Leaf, parent.Leaf, child.Position, parent.Position);
                var delta = parent.Position - child.Position;
                while (ray.Advance(out var hit))
                    path.Add(new(hit.voxel, child.Position + hit.t * delta));
            }
            else
                path.Add(Waypoint(in parent));
        }
        path.Reverse();
        return path;
    }

    private static Point Waypoint(in Node node) => new(node.Leaf, node.Position, node.Area);

    public void Smooth(List<Point> path, CancellationToken token = default)
    {
        Compact(path);
        Relax(path, 16, token);
        if (path.Count < 3 || path.Exists(Tagged))
            return;
        StraightenFlight(path, lateral: false);

        float length = Length(path);
        if (length - Vector3.Distance(path[0].p, path[^1].p) < 1)
            return;

        var trial = new List<Point>(path.Count) { path[0] };
        for (int i = 1; i < path.Count; i++)
        {
            var a = path[i - 1];
            var b = path[i];
            if (Vector3.DistanceSquared(a.p, b.p) >= 20 * 20)
            {
                Split(Vector3.Lerp(a.p, b.p, .125f));
                Split(Vector3.Lerp(b.p, a.p, .125f));
            }
            trial.Add(b);

            void Split(Vector3 p)
            {
                var (id, empty) = map.FindLeafVoxel(p);
                var point = new Point(id, p);
                if (empty && clear(trial[^1], point) && clear(point, b))
                    trial.Add(point);
            }
        }
        if (trial.Count == path.Count)
            return;
        Relax(trial, 4, token);
        if (Length(trial) + .5f * Math.Max(1, trial.Count - path.Count) >= length)
            return;
        path.Clear();
        path.AddRange(trial);

        static float Length(List<Point> points)
        {
            float total = 0;
            for (int i = 1; i < points.Count; i++)
                total += Vector3.Distance(points[i - 1].p, points[i].p);
            return total;
        }
    }

    private void Relax(List<Point> path, int rounds, CancellationToken token)
    {
        for (int round = 0; round < rounds && path.Count > 2; round++)
        {
            token.ThrowIfCancellationRequested();
            bool moved = false;
            for (int i = 1; i < path.Count - 1; i++)
            {
                var left = path[i - 1];
                var current = path[i];
                var right = path[i + 1];
                if (Tagged(left) || Tagged(current) || Tagged(right))
                    continue;

                var candidate = PullToward(left, current, right, (left.p + right.p) * .5f);
                if (round == 0 && Vector3.DistanceSquared(candidate.p, current.p) <= .01f)
                {
                    var longer = Vector3.DistanceSquared(left.p, current.p) > Vector3.DistanceSquared(current.p, right.p)
                        ? left : right;
                    candidate = PullToward(left, current, right, longer.p, skipEndpoint: true);
                }
                if ((candidate.p - current.p).LengthSquared() > .01f)
                {
                    path[i] = candidate;
                    moved = true;
                }
            }
            if (!moved)
                break;
        }
        Compact(path);
    }

    internal bool StraightenFlight(List<Point> path, bool lateral)
    {
        int minimumSpan = lateral ? 2 : 3;
        if (path.Count <= minimumSpan || path.Exists(Tagged)) return false;

        float length = 0, peak = path[0].p.Y;
        for (int i = 1; i < path.Count; i++)
        {
            length += Vector3.Distance(path[i - 1].p, path[i].p);
            peak = MathF.Max(peak, path[i].p.Y);
        }
        float excess = length - Vector3.Distance(path[0].p, path[^1].p);
        if (excess < 1f)
            return false;

        float best = length;
        int first = 0, last = 0;
        Point bend = default;
        Point? approach = null;
        for (int i = 0; i <= 1; i++)
        for (int j = path.Count - 1; j >= path.Count - 2 && j >= i + minimumSpan; j--)
        {
            var a = path[i];
            var b = path[j];
            float outside = Vector3.Distance(path[0].p, a.p) + Vector3.Distance(b.p, path[^1].p);
            if (outside + Vector3.Distance(a.p, b.p) >= best)
                continue;
            var side = Vector3.Cross(b.p - a.p, Vector3.UnitY);
            if (lateral && side.LengthSquared() < 16) continue;
            if (lateral) side = Vector3.Normalize(side);
            for (int step = 1; step <= 9; step++)
            {
                var axis = Vector3.Lerp(a.p, b.p, step * .1f);
                if (!lateral)
                {
                    if (!TryBend(axis with { Y = peak }))
                        TryBend(axis with { Y = peak + excess });
                    continue;
                }

                var level = axis with { Y = MathF.Max(a.p.Y, b.p.Y) };
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    var offset = sign * side;
                    if (TryBend(axis + offset) || TryBend(axis + 3 * offset)) continue;
                    if (level != axis && !TryBend(level + offset))
                        TryBend(level + 3 * offset);
                }

                bool TryBend(Vector3 p)
                {
                    if (lateral && outside + Vector3.Distance(a.p, p) + Vector3.Distance(p, b.p) >= best)
                        return false;
                    var (id, empty) = map.FindLeafVoxel(p);
                    var point = new Point(id, p);
                    if (!empty || !clear(a, point)) return false;
                    Point? landing = null;
                    if (!clear(point, b))
                    {
                        if (!lateral || i != 0 || j != path.Count - 1 || step > 3 || p.Y <= b.p.Y ||
                            Vector3.DistanceSquared(p, b.p) < 40 * 40) return false;
                        var near = Vector3.Lerp(p, b.p, .95f);
                        var raised = near + Vector3.UnitY * 2;
                        var cell = map.FindLeafVoxel(raised);
                        var probe = new Point(cell.voxel, raised);
                        if (!cell.empty || !clear(point, probe) || !clear(probe, b)) return false;
                        landing = PullToward(point, probe, b, near);
                    }
                    var right = landing ?? b;
                    point = PullToward(a, point, right, axis);
                    float distance = outside + Vector3.Distance(a.p, point.p) + Vector3.Distance(point.p, right.p)
                        + Vector3.Distance(right.p, b.p);
                    if (distance >= best) return false;
                    approach = landing;
                    bend = point;
                    best = distance;
                    first = i;
                    last = j;
                    return true;
                }
            }
        }
        if (last == 0)
            return false;
        path[first + 1] = bend;
        path.RemoveRange(first + 2, last - first - 2);
        if (approach is { } extra) path.Insert(first + 2, extra);
        return true;
    }

    internal void RoundTurns(List<Point> path, float radius, float minimumY = float.NegativeInfinity,
        CancellationToken token = default)
    {
        if (radius <= 0 || path.Count < 3) return;
        var arc = new List<Point>(9);
        for (int i = path.Count - 2; i > 0; i--)
        {
            token.ThrowIfCancellationRequested();
            var a = path[i - 1];
            var b = path[i];
            var c = path[i + 1];
            if (Tagged(a) || Tagged(b) || Tagged(c)) continue;
            var before = a.p - b.p;
            var after = c.p - b.p;
            var trim = MathF.Min(radius, .35f * MathF.Min(before.Length(), after.Length()));
            if (trim < 1.25f) continue;
            before = Vector3.Normalize(before);
            after = Vector3.Normalize(after);
            if (Vector3.Dot(before, after) is < -.98f or > .65f) continue;

            for (; trim >= 1.25f; trim *= .65f)
            {
                if (!TryTurn(b.p, trim) && !TryTurn(b.p - (before + after) * (.25f * trim), trim)) continue;
                path.RemoveAt(i);
                path.InsertRange(i, arc);
                break;
            }

            bool TryTurn(Vector3 center, float size)
            {
                var entry = center + before * size;
                var exit = center + after * size;
                return Sample(arc, entry, center, center, exit, size, minimumY, turn: true) &&
                    clear(a, arc[0]) && clear(arc[^1], c);
            }
        }
    }

    internal void EaseDescent(List<Point> path, Vector3 approach, Vector3 floor, float radius)
    {
        if (radius <= 0 || path.Count < 2 || path[^1].p != approach ||
            Tagged(path[^1]) || Tagged(path[^2]) || floor.Y >= approach.Y) return;
        var previous = path[^2];
        var incoming = approach - previous.p;
        var length = incoming.Length();
        if (length < 4 || incoming.Y >= 0) return;
        var direction = Vector3.Normalize(floor - approach);
        incoming /= length;
        if (Vector3.Dot(incoming, direction) is < 0 or > .98f) return;

        var arc = new List<Point>(9);
        for (float size = MathF.Min(radius, length * .65f); size >= 3; size *= .65f)
        {
            var entry = approach - incoming * size;
            var first = entry + incoming * (size / 3);
            var handle = MathF.Min(size / 3, (first.Y - approach.Y) / -direction.Y);
            if (handle < .3f) break;
            if (!Sample(arc, entry, first, approach - direction * handle, approach, size,
                float.NegativeInfinity, turn: false) || !clear(previous, arc[0])) continue;
            arc.RemoveAt(arc.Count - 1);
            path.InsertRange(path.Count - 1, arc);
            return;
        }
    }

    private bool Sample(List<Point> arc, Vector3 start, Vector3 first, Vector3 second, Vector3 end,
        float size, float minimumY, bool turn)
    {
        arc.Clear();
        int steps = 2 * Math.Clamp((int)MathF.Ceiling(size / 3), 1, 4);
        for (int j = 0; j <= steps; j++)
        {
            float t = (float)j / steps, u = 1 - t;
            var p = turn ? start * (u*u) + first * (2*u*t) + end * (t*t)
                : start * (u*u*u) + first * (3*u*u*t) + second * (3*u*t*t) + end * (t*t*t);
            if (p.Y < minimumY || !Vector3.GreaterThanOrEqualAll(p, map.RootTile.BoundsMin) ||
                !Vector3.LessThanAll(p, map.RootTile.BoundsMax)) return false;
            var leaf = map.FindLeafVoxel(p);
            if (!leaf.empty) return false;
            var sample = new Point(leaf.voxel, p) { Rounded = true };
            if (j > 0 && !clear(arc[^1], sample)) return false;
            arc.Add(sample);
        }
        return true;
    }

    private Point PullToward(Point left, Point current, Point right, Vector3 target, bool skipEndpoint = false)
    {
        var offset = target - current.p;
        float low = 0, high = 1;
        var best = current;
        for (int attempt = skipEndpoint ? 1 : 0; attempt < 6; attempt++)
        {
            float scale = attempt == 0 ? 1 : (low + high) * .5f;
            var position = current.p + scale * offset;
            var (id, empty) = map.FindLeafVoxel(position);
            var point = new Point(id, position);
            if (!empty || !clear(left, point) || !clear(point, right))
            {
                high = scale;
                continue;
            }
            if (scale == 1)
                return point;
            best = point;
            low = scale;
        }
        return best;
    }

    private void Compact(List<Point> path)
    {
        if (path.Count < 3)
            return;

        int used = 1, last = 0;
        for (int at = 0; at < path.Count - 1;)
        {
            int next = at + 1;
            if (!Tagged(path[at]))
            {
                if (last <= at)
                {
                    last = at;
                    while (last + 1 < path.Count && !Tagged(path[last + 1]))
                        last++;
                }
                for (int j = last; j > next; j--)
                    if (clear(path[at], path[j]))
                    {
                        next = j;
                        break;
                    }
            }
            path[used++] = path[next];
            at = next;
        }
        path.RemoveRange(used, path.Count - used);
    }

    private static bool Tagged(Point point) => point.area != WaypointKind.None;

    public bool NeedsRepair(Point a, Point b)
        => !Tagged(a) && !Tagged(b) && !VoxelSearch.LineOfSight(map, a.voxel, b.voxel, a.p, b.p);

    public void SplitCorners(List<Point> path)
    {
        for (int i = 1; i < path.Count; i++)
        {
            var a = path[i - 1];
            var b = path[i];
            if (!NeedsRepair(a, b))
                continue;

            var start = VoxelSearch.FindClosestVoxelPoint(map, a.voxel, b.p);
            if (VoxelSearch.LineOfSight(map, a.voxel, b.voxel, start, b.p))
            {
                path.Insert(i++, new(a.voxel, start));
                continue;
            }
            var end = VoxelSearch.FindClosestVoxelPoint(map, b.voxel, a.p);
            if (VoxelSearch.LineOfSight(map, a.voxel, b.voxel, a.p, end))
                path.Insert(i++, new(b.voxel, end));
        }
    }
}
