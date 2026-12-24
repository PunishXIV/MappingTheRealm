using System.Numerics;

namespace MappingTheRealm.Ground.Search;

public sealed partial class PolyanyaSearch
{

    private void SetTargets()
    {
        (targetX[0], targetZ[0], targetOffset[0], targetCount) = (goalX, goalZ, 0, 1);
        var (fastTile, fastIndex) = (world.FastTile, world.FastIndex);
        var count = fastTile.Length;
        if (count == 0)
            return;
        if (rideCost.Length < count)
            (rideCost, rideDone) = (new double[count], new bool[count]);
        for (var i = 0; i < count; i++)
        {
            var transfers = tiles[fastTile[i]].Transfers;
            var j = fastIndex[i];
            var allowedRide = allowed == null || allowed(fastTile[i], j);
            rideDone[i] = !allowedRide;
            rideCost[i] = allowedRide ? transfers.Cost[j] + ToGoal(Dist(transfers.Landing[j].X, transfers.Landing[j].Z, goalX, goalZ))
                : double.PositiveInfinity;
        }
        while (true)
        {
            var best = -1;
            for (var i = 0; i < count; i++)
                if (!rideDone[i] && (best < 0 || rideCost[i] < rideCost[best]))
                    best = i;
            if (best < 0)
                break;
            rideDone[best] = true;
            var from = tiles[fastTile[best]].Transfers.Takeoff[fastIndex[best]];
            for (var i = 0; i < count; i++)
            {
                if (rideDone[i])
                    continue;
                var transfers = tiles[fastTile[i]].Transfers;
                var landing = transfers.Landing[fastIndex[i]];
                var via = transfers.Cost[fastIndex[i]] + Dist(landing.X, landing.Z, from.X, from.Z) + rideCost[best];
                if (via < rideCost[i])
                    rideCost[i] = via;
            }
        }
        for (var i = 0; i < count; i++)
        {
            var takeoff = tiles[fastTile[i]].Transfers.Takeoff[fastIndex[i]];
            if (!(rideCost[i] < ToGoal(Dist(takeoff.X, takeoff.Z, goalX, goalZ)) - Eps))
                continue;
            if (targetCount == targetX.Length)
            {
                Array.Resize(ref targetX, targetCount * 2);
                Array.Resize(ref targetZ, targetCount * 2);
                Array.Resize(ref targetOffset, targetCount * 2);
            }
            var at = targetCount++;
            for (; at > 1 && targetOffset[at - 1] > rideCost[i]; at--)
                (targetX[at], targetZ[at], targetOffset[at]) = (targetX[at - 1], targetZ[at - 1], targetOffset[at - 1]);
            (targetX[at], targetZ[at], targetOffset[at]) = (takeoff.X, takeoff.Z, rideCost[i]);
        }
    }

    private double Estimate(in Node node)
    {
        var h = ToGoal(Heuristic(node.RootX, node.RootZ, node.LX, node.LZ, node.RX, node.RZ, goalX, goalZ).h);
        for (var i = 1; i < targetCount && targetOffset[i] < h; i++)
            h = Math.Min(h, targetOffset[i] + Heuristic(node.RootX, node.RootZ, node.LX, node.LZ, node.RX, node.RZ, targetX[i], targetZ[i]).h);
        return h;
    }

    private double ToGoal(double distance) => Math.Max(0, distance - goalRadius);

    private double Estimate(double x, double z)
    {
        var h = ToGoal(Dist(x, z, goalX, goalZ));
        for (var i = 1; i < targetCount && targetOffset[i] < h; i++)
            h = Math.Min(h, targetOffset[i] + Dist(x, z, targetX[i], targetZ[i]));
        return h;
    }

    private static (double h, bool turn, double tx, double tz) Heuristic(double rx, double rz, double lx, double lz, double rrx, double rrz, double gx, double gz)
    {
        var len = Dist(lx, lz, rrx, rrz);
        var sideRoot = Orient(lx, lz, rrx, rrz, rx, rz);
        var sideGoal = Orient(lx, lz, rrx, rrz, gx, gz);
        if (len > Eps && Math.Abs(sideRoot) > Eps * len && Math.Abs(sideGoal) > Eps * len && Math.Sign(sideRoot) == Math.Sign(sideGoal))
        {
            var (dx, dz) = ((rrx - lx) / len, (rrz - lz) / len);
            var (wx, wz) = (gx - lx, gz - lz);
            var along = wx * dx + wz * dz;
            (gx, gz) = (lx + 2 * along * dx - wx, lz + 2 * along * dz - wz);
        }
        if (Dist(rx, rz, lx, lz) <= Eps || Dist(rx, rz, rrx, rrz) <= Eps || len <= Eps)
            return (Dist(rx, rz, gx, gz), false, 0, 0);

        var fl = Orient(rx, rz, gx, gz, lx, lz);
        var fr = Orient(rx, rz, gx, gz, rrx, rrz);
        var denom = fl - fr;
        var u = Math.Abs(denom) < 1e-30 ? 0.5 : fl / denom;
        if (u < 0)
            return (Dist(rx, rz, lx, lz) + Dist(lx, lz, gx, gz), true, lx, lz);
        if (u > 1)
            return (Dist(rx, rz, rrx, rrz) + Dist(rrx, rrz, gx, gz), true, rrx, rrz);
        return (Dist(rx, rz, gx, gz), false, 0, 0);
    }

    private double HeightOnEntryEdge(in Node node, double x, double z)
    {
        var tile = tiles[PolyRef.Tile(node.Next)];
        var poly = PolyRef.Poly(node.Next);
        var va = tile.VertexOf(poly, node.EntryEdge);
        var vb = tile.VertexOf(poly, node.EntryEdge + 1);
        var t = Param(tile.X[va], tile.Z[va], tile.X[vb], tile.Z[vb], x, z);
        return tile.Y[va] + (tile.Y[vb] - tile.Y[va]) * t;
    }

    private GroundPath Reconstruct(int finalIndex, Vector3 start, Vector3 goal, double cost, long timer)
    {
        var lengthOnly = Detail == ResultDetail.Length;
        var points = lengthOnly ? (lengthPoints ??= []) : new List<Vector3>();
        points.Clear();
        points.Add(goal);
        ref var final = ref nodes[finalIndex];
        if (final.HasTurn)
            points.Add(final.TurnPoint());
        var lastKey = long.MaxValue;
        var transfers = lengthOnly ? null : new List<(int FromEnd, TransferKind Kind, Vector2 Direction, int Tile, int Index)>();
        for (var i = finalIndex; i >= 0; i = nodes[i].Parent)
        {
            ref var n = ref nodes[i];
            if (n.IsTransfer)
            {
                var tileIndex = PolyRef.Tile(n.Next);
                if (n.Transfer < 0)
                    points.Add(tiles[tileIndex].Walks!.Edges[~n.Transfer].A);
                else
                {
                    var tile = tiles[tileIndex].Transfers;
                    points.Add(tile.Takeoff[n.Transfer]);
                    transfers?.Add((points.Count - 1, tile.Kind[n.Transfer], tile.Direction[n.Transfer], tileIndex, n.Transfer));
                }
                if (n.HasTurn)
                    points.Add(n.TurnPoint());
                lastKey = long.MaxValue;
            }
            if (n.RootKey == lastKey || n.RootKey == StartKey)
                continue;
            lastKey = n.RootKey;
            points.Add(new((float)n.RootX, (float)n.RootY, (float)n.RootZ));
        }
        points.Add(start);
        points.Reverse();
        double length = 0;
        for (var i = 1; i < points.Count; i++)
            length += Dist(points[i - 1].X, points[i - 1].Z, points[i].X, points[i].Z);
        if (transfers == null) return new(true, length, [], Stats(timer), Cost: cost);
        PathTransfer[]? marks = transfers.Count == 0 ? null
            : [.. transfers.Select(t => new PathTransfer(points.Count - 1 - t.FromEnd, t.Kind, t.Direction, t.Tile, t.Index)).Reverse()];
        return new(true, length, points.ToArray(), Stats(timer), marks, cost);
    }
}
