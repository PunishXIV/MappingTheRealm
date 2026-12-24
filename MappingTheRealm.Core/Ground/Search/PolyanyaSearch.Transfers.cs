using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Ground.Search;

public sealed partial class PolyanyaSearch
{

    private static long TransferKey(int tile, int transfer) => TransferFlag | ((long)tile << 32) | (uint)transfer;

    private void PushTransfersFrom(Vector3 root, long polyRef, long rootKey, double g, int parent)
    {
        var tileIndex = PolyRef.Tile(polyRef);
        var transfers = tiles[tileIndex].Transfers;
        var poly = PolyRef.Poly(polyRef);
        if (UseNarrowWalks && tiles[tileIndex].Walks is { } walks)
            for (var i = walks.Start[poly]; i < walks.Start[poly + 1]; i++)
            {
                var a = walks.Edges[i].A;
                var step = new Node
                {
                    RootX = root.X, RootZ = root.Z, RootY = root.Y, RootKey = rootKey, Next = polyRef, Parent = parent,
                    IsTransfer = true, Transfer = ~i, G = g + Dist(root.X, root.Z, a.X, a.Z),
                };
                PushWalk(ref step, tileIndex, walks.Edges[i]);
            }
        for (var t = transfers.PolyStart[poly]; t < transfers.PolyStart[poly + 1]; t++)
        {
            var takeoff = transfers.Takeoff[t];
            var node = new Node
            {
                RootX = root.X, RootZ = root.Z, RootY = root.Y, RootKey = rootKey, Next = polyRef, Parent = parent,
                IsTransfer = true, Transfer = t, G = g + Dist(root.X, root.Z, takeoff.X, takeoff.Z),
            };
            PushTransfer(ref node, tileIndex);
        }
    }

    private void PushTransfers(int parent, in Node node, int tileIndex, int poly)
    {
        if (UseNarrowWalks && tiles[tileIndex].Walks is { } walks)
            for (var i = walks.Start[poly]; i < walks.Start[poly + 1]; i++)
            {
                var a = walks.Edges[i].A;
                var (h, turn, tx, tz) = Heuristic(node.RootX, node.RootZ, node.LX, node.LZ, node.RX, node.RZ, a.X, a.Z);
                var next = node;
                (next.IsTransfer, next.Transfer, next.Parent, next.G) = (true, ~i, parent, node.G + h);
                if (turn) next.SetTurn(tx, tz, HeightOnEntryEdge(node, tx, tz));
                PushWalk(ref next, tileIndex, walks.Edges[i]);
            }
        var transfers = tiles[tileIndex].Transfers;
        for (var t = transfers.PolyStart[poly]; t < transfers.PolyStart[poly + 1]; t++)
        {
            var takeoff = transfers.Takeoff[t];
            var (h, turn, tx, tz) = Heuristic(node.RootX, node.RootZ, node.LX, node.LZ, node.RX, node.RZ, takeoff.X, takeoff.Z);
            var next = node;
            (next.IsTransfer, next.Transfer, next.Parent, next.G) = (true, t, parent, node.G + h);
            if (turn)
                next.SetTurn(tx, tz, HeightOnEntryEdge(node, tx, tz));
            PushTransfer(ref next, tileIndex);
        }
    }

    private void PushWalk(ref Node node, int tileIndex, NarrowWalks.Edge walk)
    {
        node.G += Dist(walk.A.X, walk.A.Z, walk.B.X, walk.B.Z);
        if (node.G > BestG(TransferKey(tileIndex, node.Transfer)) - Eps) return;
        Push(ref node, node.G + heuristicWeight * Estimate(walk.B.X, walk.B.Z));
    }

    private void PushTransfer(ref Node node, int tileIndex)
    {
        if ((allowed != null && !allowed(tileIndex, node.Transfer)) || landingTiles[tileIndex][node.Transfer] < 0)
            return;
        var transfers = tiles[tileIndex].Transfers;
        var landingG = node.G + transfers.Cost[node.Transfer];
        if (landingG > BestG(TransferKey(tileIndex, node.Transfer)) - Eps)
        {
            pruned++;
            return;
        }
        var landing = transfers.Landing[node.Transfer];
        Push(ref node, landingG + heuristicWeight * Estimate(landing.X, landing.Z));
    }

    private void Land(int index)
    {
        var node = nodes[index];
        var tileIndex = PolyRef.Tile(node.Next);
        var transfers = tiles[tileIndex].Transfers;
        var key = TransferKey(tileIndex, node.Transfer);
        var walking = node.Transfer < 0;
        var walk = walking ? tiles[tileIndex].Walks!.Edges[~node.Transfer] : default;
        var g = walking ? node.G : node.G + transfers.Cost[node.Transfer];
        if (!TryClaimRoot(key, g))
        {
            landingRejected++;
            return;
        }
        var landing = walking ? walk.B : transfers.Landing[node.Transfer];
        var landingPoly = walking ? PolyRef.Make(tileIndex, walk.To)
            : PolyRef.Make(landingTiles[tileIndex][node.Transfer], transfers.LandingPoly[node.Transfer]);
        if (landingDominance && IsDominated(landingPoly, landing.X, landing.Z, g))
        {
            landingDominated++;
            pruned++;
            return;
        }
        landingClaimed++;
        if (landingDominance) AddRoot(landingPoly, landing.X, landing.Z, g);
        if (IsGoal(landingPoly, out var goalAt))
        {
            var (gx, gz) = GoalAt(goalAt);
            var final = new Node
            {
                RootX = landing.X, RootZ = landing.Z, RootY = landing.Y, RootKey = key, Next = landingPoly, Parent = index,
                G = g, Final = true, Transfer = goalAt,
            };
            Push(ref final, g + Dist(landing.X, landing.Z, gx, gz));
            if (goalSet == null)
                return;
        }
        PushInitial(landing, landingPoly, key, g, index);
        PushTransfersFrom(landing, landingPoly, key, g, index);
    }

    private bool IsDominated(long poly, float x, float z, double g)
    {
        if (rootHeads.TryGetValue(poly, out var head))
            for (var i = head; i >= 0; i = roots[i].Next)
                if (roots[i].G + Dist(roots[i].X, roots[i].Z, x, z) <= g + Eps)
                    return true;

        if (!firstEntry.TryGetValue(poly, out var index)) return false;
        ref var entry = ref nodes[index];
        var a = Math.Abs(Orient(entry.LX, entry.LZ, entry.RX, entry.RZ, entry.RootX, entry.RootZ));
        var b = Math.Abs(Orient(entry.LX, entry.LZ, entry.RX, entry.RZ, x, z));
        var t = a + b > 0 ? a / (a + b) : 0.5;
        var (px, pz) = Lerp(entry.RootX, entry.RootZ, x, z, t);
        var u = Param(entry.LX, entry.LZ, entry.RX, entry.RZ, px, pz);
        var (mx, mz) = Lerp(entry.LX, entry.LZ, entry.RX, entry.RZ, u);
        return entry.G + Dist(entry.RootX, entry.RootZ, mx, mz) + Dist(mx, mz, x, z) < g - Eps
            && PointLocator.Contains(tiles[PolyRef.Tile(poly)], PolyRef.Poly(poly), x, z);
    }

    private void AddRoot(long poly, double x, double z, double g)
    {
        if (rootCount == roots.Length) Array.Resize(ref roots, roots.Length * 2);
        ref var head = ref CollectionsMarshal.GetValueRefOrAddDefault(rootHeads, poly, out var seen);
        roots[rootCount] = (x, z, g, seen ? head : -1);
        head = rootCount++;
    }
}
