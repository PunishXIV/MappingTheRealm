using System.Runtime.InteropServices;

namespace MappingTheRealm.Ground.Search;

public sealed partial class PolyanyaSearch
{

    private void Expand(int index)
    {
        var node = nodes[index];
        if (landingDominance && transferNodes != 0)
            firstEntry.TryAdd(node.Next, index);
        var tileIndex = PolyRef.Tile(node.Next);
        var tile = tiles[tileIndex];
        var poly = PolyRef.Poly(node.Next);
        var n = tile.EdgeCount(poly);
        var k = node.EntryEdge;

        if (IsGoal(node.Next, out var goalAt))
        {
            PushFinal(index, ref node, goalAt);
            if (goalSet == null)
                return;
        }
        PushTransfers(index, node, tileIndex, poly);
        if (IsDeadEnd(tileIndex, poly))
        {
            pruned++;
            return;
        }

        var (ax, az) = Vertex(tile, poly, k);
        var (bx, bz) = Vertex(tile, poly, k + 1);
        var (rx, rz) = (node.RootX, node.RootZ);
        var edgeLen = Dist(ax, az, bx, bz);

        if (Math.Abs(Orient(ax, az, bx, bz, rx, rz)) <= Eps * edgeLen)
        {
            ExpandCollinear(index, ref node, tileIndex, tile, poly, n, k, ax, az, bx, bz, edgeLen);
            return;
        }

        var (rightEdge, rightX, rightZ) = RightExit(tile, poly, n, k, rx, rz, node.RX, node.RZ);
        var (leftEdge, leftX, leftZ) = LeftExit(tile, poly, n, k, rx, rz, node.LX, node.LZ);
        var dr = Mod(rightEdge - k, n);
        var dl = Mod(leftEdge - k, n);
        if (dr > dl)
            dl = dr;

        for (var d = dr; d <= dl; d++)
        {
            var e = (k + d) % n;
            var (ex0, ez0) = Vertex(tile, poly, e);
            var (ex1, ez1) = Vertex(tile, poly, e + 1);
            var s0 = d == dr ? Param(ex0, ez0, ex1, ez1, rightX, rightZ) : 0;
            var s1 = d == dl ? Param(ex0, ez0, ex1, ez1, leftX, leftZ) : 1;
            AddSuccessors(index, tileIndex, poly, e, s0, s1, rx, rz, node.RootY, node.RootKey, node.G);
        }

        if (OpeningEndIsCorner(tileIndex, tile, poly, k, ax, az, bx, bz, node.RX, node.RZ, atEnd: true, out var cornerKey, out var cy))
        {
            var g = node.G + Dist(rx, rz, node.RX, node.RZ);
            if (TryClaimRoot(cornerKey, g))
            {
                if (tile.EdgeKinds[tile.PolyStart[poly] + k] == EdgeKind.Seam)
                    AddSuccessors(index, tileIndex, poly, k, Param(ax, az, bx, bz, node.RX, node.RZ), 1,
                        node.RX, node.RZ, cy, cornerKey, g);
                for (var d = 1; d <= dr; d++)
                {
                    var e = (k + d) % n;
                    var (ex0, ez0) = Vertex(tile, poly, e);
                    var (ex1, ez1) = Vertex(tile, poly, e + 1);
                    var s1 = d == dr ? Param(ex0, ez0, ex1, ez1, rightX, rightZ) : 1;
                    AddSuccessors(index, tileIndex, poly, e, 0, s1, node.RX, node.RZ, cy, cornerKey, g);
                }
            }
        }
        if (OpeningEndIsCorner(tileIndex, tile, poly, k, ax, az, bx, bz, node.LX, node.LZ, atEnd: false, out cornerKey, out cy))
        {
            var g = node.G + Dist(rx, rz, node.LX, node.LZ);
            if (TryClaimRoot(cornerKey, g))
            {
                if (tile.EdgeKinds[tile.PolyStart[poly] + k] == EdgeKind.Seam)
                    AddSuccessors(index, tileIndex, poly, k, 0, Param(ax, az, bx, bz, node.LX, node.LZ),
                        node.LX, node.LZ, cy, cornerKey, g);
                for (var d = dl; d <= n - 1; d++)
                {
                    var e = (k + d) % n;
                    var (ex0, ez0) = Vertex(tile, poly, e);
                    var (ex1, ez1) = Vertex(tile, poly, e + 1);
                    var s0 = d == dl ? Param(ex0, ez0, ex1, ez1, leftX, leftZ) : 0;
                    AddSuccessors(index, tileIndex, poly, e, s0, 1, node.LX, node.LZ, cy, cornerKey, g);
                }
            }
        }
    }

    private void ExpandCollinear(int index, ref Node node, int tileIndex, NavTile tile, int poly, int n, int k,
        double ax, double az, double bx, double bz, double edgeLen)
    {
        var (rx, rz) = (node.RootX, node.RootZ);
        var t = ((rx - ax) * (bx - ax) + (rz - az) * (bz - az)) / (edgeLen * edgeLen);
        double px = rx, pz = rz, py = node.RootY, g = node.G;
        var key = node.RootKey;
        var outside = t < -Eps / edgeLen || t > 1 + Eps / edgeLen;
        if (outside)
        {
            var nearA = Dist(rx, rz, ax, az) < Dist(rx, rz, bx, bz);
            var va = tile.VertexOf(poly, k);
            var vb = tile.VertexOf(poly, k + 1);
            var tileCorners = corners[tileIndex];
            int chosen;
            if (tileCorners[nearA ? va : vb])
                chosen = nearA ? va : vb;
            else if (tileCorners[nearA ? vb : va])
                chosen = nearA ? vb : va;
            else
                return;
            (px, pz, py) = (tile.X[chosen], tile.Z[chosen], tile.Y[chosen]);
            g += Dist(rx, rz, px, pz);
            key = PolyRef.Make(tileIndex, chosen);
            if (!TryClaimRoot(key, g))
                return;
        }
        if (!fullyVisible.Add((key, node.Next)))
        {
            pruned++;
            return;
        }
        for (var d = 1; d < n; d++)
            AddSuccessors(index, tileIndex, poly, (k + d) % n, 0, 1, px, pz, py, key, g);
    }

    private void PushFinal(int parent, ref Node node, int goal)
    {
        var final = node;
        final.Final = true;
        final.Parent = parent;
        final.Transfer = goal;
        var (gx, gz) = GoalAt(goal);
        var (h, turn, tx, tz) = Heuristic(node.RootX, node.RootZ, node.LX, node.LZ, node.RX, node.RZ, gx, gz);
        double score = node.G + h;
        if (turn)
            final.SetTurn(tx, tz, HeightOnEntryEdge(node, tx, tz));
        Push(ref final, score);
    }

    private void AddSuccessors(int parent, int tileIndex, int poly, int e, double s0, double s1,
        double rootX, double rootZ, double rootY, long rootKey, double g)
    {
        if (s1 - s0 <= 0)
            return;
        var tile = tiles[tileIndex];
        var (ax, az) = Vertex(tile, poly, e);
        var (bx, bz) = Vertex(tile, poly, e + 1);
        var len = Dist(ax, az, bx, bz);
        if (Math.Abs(Orient(ax, az, bx, bz, rootX, rootZ)) <= Eps * len)
        {
            var t = ((rootX - ax) * (bx - ax) + (rootZ - az) * (bz - az)) / (len * len);
            if ((t < s0 - Eps / len || t > s1 + Eps / len) &&
                !CanFollowBoundary(parent, tileIndex, poly, e, rootX, rootZ, t, s0, s1))
                return;
        }
        foreach (var opening in Openings(tileIndex, poly, e))
        {
            var lo = Math.Max(s0, opening.T0);
            var hi = Math.Min(s1, opening.T1);
            if ((hi - lo) * len <= Eps)
                continue;
            var (rx, rz) = Lerp(ax, az, bx, bz, lo);
            var (lx, lz) = Lerp(ax, az, bx, bz, hi);
            var node = new Node
            {
                RootX = rootX, RootZ = rootZ, RootY = rootY, RootKey = rootKey,
                LX = lx, LZ = lz, RX = rx, RZ = rz,
                Next = opening.Neighbour, EntryEdge = opening.NeighbourEdge,
                G = g, Parent = rootKey == nodes[parent].RootKey ? nodes[parent].Parent : parent,
            };
            Push(ref node, node.G + heuristicWeight * Estimate(node));
        }
    }

    private bool CanFollowBoundary(int parent, int tileIndex, int poly, int e, double x, double z, double t, double s0, double s1)
    {
        var tile = tiles[tileIndex];
        var (ex0, ez0) = Vertex(tile, poly, e);
        var (ex1, ez1) = Vertex(tile, poly, e + 1);
        var dxEdge = ex1 - ex0;
        var dzEdge = ez1 - ez0;
        var len2 = dxEdge * dxEdge + dzEdge * dzEdge;
        var length = Math.Sqrt(len2);
        var min = 0.0;
        var max = 1.0;
        for (var i = 0; i < tile.EdgeCount(poly); i++)
        {
            var (ax, az) = Vertex(tile, poly, i);
            var (bx, bz) = Vertex(tile, poly, i + 1);
            if (Math.Abs(Orient(ex0, ez0, ex1, ez1, ax, az)) > Eps * length ||
                Math.Abs(Orient(ex0, ez0, ex1, ez1, bx, bz)) > Eps * length)
                continue;
            var a = ((ax - ex0) * dxEdge + (az - ez0) * dzEdge) / len2;
            var b = ((bx - ex0) * dxEdge + (bz - ez0) * dzEdge) / len2;
            min = Math.Min(min, Math.Min(a, b));
            max = Math.Max(max, Math.Max(a, b));
        }
        if (t >= min - Eps / length && t <= max + Eps / length)
            return true;
        ref var entry = ref nodes[parent];
        if (Math.Abs(entry.RootX - x) > Eps || Math.Abs(entry.RootZ - z) > Eps)
            return false;
        return EntryOnBoundaryLine(entry.LX, entry.LZ, ex0, ez0, ex1, ez1, dxEdge, dzEdge, len2, t, s0, s1, min, max) ||
            EntryOnBoundaryLine(entry.RX, entry.RZ, ex0, ez0, ex1, ez1, dxEdge, dzEdge, len2, t, s0, s1, min, max);
    }

    private static bool EntryOnBoundaryLine(double px, double pz, double ax, double az, double bx, double bz,
        double dx, double dz, double len2, double rootT, double s0, double s1, double min, double max)
    {
        var length = Math.Sqrt(len2);
        if (Math.Abs(Orient(ax, az, bx, bz, px, pz)) > Eps * length)
            return false;
        var t = ((px - ax) * dx + (pz - az) * dz) / len2;
        var tolerance = Eps / length;
        if (t < min - tolerance || t > max + tolerance)
            return false;
        return rootT < s0 ? t >= rootT - tolerance && t <= s0 + tolerance :
            t <= rootT + tolerance && t >= s1 - tolerance;
    }

    private bool OpeningEndIsCorner(int tileIndex, NavTile tile, int poly, int k, double ax, double az, double bx, double bz,
        double px, double pz, bool atEnd, out long key, out double y)
    {
        key = 0;
        y = 0;
        var len = Dist(ax, az, bx, bz);
        var t = Param(ax, az, bx, bz, px, pz);
        var vertexT = atEnd ? 1.0 : 0.0;
        if (Math.Abs(t - vertexT) * len <= Eps)
        {
            var v = tile.VertexOf(poly, atEnd ? k + 1 : k);
            if (!corners[tileIndex][v])
            {
                if (tile.EdgeKinds[tile.PolyStart[poly] + k] != EdgeKind.Seam)
                    return false;
                var adjacent = atEnd ? (k + 1) % tile.EdgeCount(poly) : Mod(k - 1, tile.EdgeCount(poly));
                var (cx, cz) = Vertex(tile, poly, atEnd ? (k + 2) % tile.EdgeCount(poly) : adjacent);
                if (Math.Abs(Orient(ax, az, bx, bz, cx, cz)) > Eps * len ||
                    tile.EdgeKinds[tile.PolyStart[poly] + adjacent] != EdgeKind.Seam ||
                    !OppositeSeamCorner(tileIndex, poly, k, atEnd, tile.X[v], tile.Z[v]))
                    return false;
            }
            key = PolyRef.Make(tileIndex, v);
            y = tile.Y[v];
            return true;
        }
        if (tile.EdgeKinds[tile.PolyStart[poly] + k] != EdgeKind.Seam)
            return false;
        var pieces = seams[tileIndex];
        var edge = tile.PolyStart[poly] + k;
        for (var i = pieces.Start[edge]; i < pieces.Start[edge + 1]; i++)
        {
            var boundary = atEnd ? pieces.T1[i] : pieces.T0[i];
            if (Math.Abs(boundary - t) * len > Eps + 1e-7 * len)
                continue;
            var beyond = atEnd ? i + 1 : i - 1;
            if (beyond < pieces.Start[edge] || beyond >= pieces.Start[edge + 1] || pieces.Neighbour[beyond] != PolyRef.None)
                return false;
            key = SeamCornerFlag | ((long)tileIndex << 32) | (uint)(i * 2 + (atEnd ? 1 : 0));
            var va = tile.VertexOf(poly, k);
            var vb = tile.VertexOf(poly, k + 1);
            y = tile.Y[va] + (tile.Y[vb] - tile.Y[va]) * t;
            return true;
        }
        return false;
    }

    private bool OppositeSeamCorner(int tileIndex, int poly, int edge, bool atEnd, double x, double z)
    {
        foreach (var opening in Openings(tileIndex, poly, edge))
        {
            if (atEnd ? opening.T1 < 1 - Eps : opening.T0 > Eps)
                continue;
            var otherIndex = PolyRef.Tile(opening.Neighbour);
            var other = tiles[otherIndex];
            var v = other.VertexOf(PolyRef.Poly(opening.Neighbour), opening.NeighbourEdge + (atEnd ? 0 : 1));
            if (corners[otherIndex][v] && Math.Abs(other.X[v] - x) <= Eps && Math.Abs(other.Z[v] - z) <= Eps)
                return true;
        }
        return false;
    }

    private bool IsDeadEnd(int tileIndex, int poly) => exits[tileIndex][poly] < 2;

    private bool TryClaimRoot(long key, double g)
    {
        if (key >= 0 && (key & (SeamCornerFlag | TransferFlag)) == 0)
        {
            var (t, v) = (PolyRef.Tile(key), PolyRef.Poly(key));
            var stamps = vertexStamp[t] ??= new int[tiles[t].VertexCount];
            var costs = vertexG[t] ??= new double[tiles[t].VertexCount];
            if (stamps[v] == generation)
            {
                if (costs[v] < g - Eps)
                {
                    pruned++;
                    return false;
                }
                if (g < costs[v])
                    costs[v] = g;
                return true;
            }
            stamps[v] = generation;
            costs[v] = g;
            return true;
        }
        ref var best = ref CollectionsMarshal.GetValueRefOrAddDefault(bestRootG, key, out var seen);
        if (seen && best < g - Eps)
        {
            pruned++;
            return false;
        }
        if (!seen || g < best)
            best = g;
        return true;
    }

    private double BestG(long key)
    {
        if (key >= 0 && (key & (SeamCornerFlag | TransferFlag)) == 0)
        {
            var (t, v) = (PolyRef.Tile(key), PolyRef.Poly(key));
            return vertexStamp[t] is { } stamps && stamps[v] == generation ? vertexG[t]![v] : double.MaxValue;
        }
        return bestRootG.TryGetValue(key, out var g) ? g : double.MaxValue;
    }


    private static (int edge, double x, double z) RightExit(NavTile tile, int poly, int n, int k, double rx, double rz, double px, double pz)
    {
        var len = Dist(rx, rz, px, pz);
        for (var d = 2; d <= n; d++)
        {
            var (vx, vz) = Vertex(tile, poly, k + d);
            var o = Orient(rx, rz, px, pz, vx, vz);
            if (o >= -Eps * len)
            {
                var e = (k + d - 1) % n;
                if (o <= Eps * len)
                    return (e, vx, vz);
                var (ux, uz) = Vertex(tile, poly, k + d - 1);
                var (ix, iz) = RayHit(rx, rz, px, pz, ux, uz, vx, vz);
                return (e, ix, iz);
            }
        }
        var (fx, fz) = Vertex(tile, poly, k);
        return ((k + n - 1) % n, fx, fz);
    }

    private static (int edge, double x, double z) LeftExit(NavTile tile, int poly, int n, int k, double rx, double rz, double px, double pz)
    {
        var len = Dist(rx, rz, px, pz);
        for (var d = n - 1; d >= 1; d--)
        {
            var (vx, vz) = Vertex(tile, poly, k + d);
            var o = Orient(rx, rz, px, pz, vx, vz);
            if (o <= Eps * len)
            {
                var e = (k + d) % n;
                if (o >= -Eps * len)
                    return (e, vx, vz);
                var (wx, wz) = Vertex(tile, poly, k + d + 1);
                var (ix, iz) = RayHit(rx, rz, px, pz, vx, vz, wx, wz);
                return (e, ix, iz);
            }
        }
        var (fx, fz) = Vertex(tile, poly, k + 1);
        return ((k + 1) % n, fx, fz);
    }

    private static (double x, double z) RayHit(double rx, double rz, double px, double pz, double ux, double uz, double vx, double vz)
    {
        var fu = Orient(rx, rz, px, pz, ux, uz);
        var fv = Orient(rx, rz, px, pz, vx, vz);
        var denom = fu - fv;
        var s = Math.Abs(denom) < 1e-30 ? 0 : Math.Clamp(fu / denom, 0, 1);
        return Lerp(ux, uz, vx, vz, s);
    }


    private readonly record struct Opening(double T0, double T1, long Neighbour, int NeighbourEdge);

    private OpeningEnumerator Openings(int tileIndex, int poly, int e) => new(tiles[tileIndex], seams[tileIndex], reverse[tileIndex], tileIndex, poly, e);

    private struct OpeningEnumerator
    {
        private readonly NavTile tile;
        private readonly SeamPieces seams;
        private readonly int[] reverse;
        private readonly int tileIndex, poly, edge;
        private int piece, pieceEnd;
        private bool internalPending;

        public OpeningEnumerator(NavTile tile, SeamPieces seams, int[] reverse, int tileIndex, int poly, int e)
        {
            this.tile = tile;
            this.seams = seams;
            this.reverse = reverse;
            this.tileIndex = tileIndex;
            this.poly = poly;
            edge = tile.PolyStart[poly] + e;
            internalPending = tile.EdgeKinds[edge] == EdgeKind.Internal;
            if (tile.EdgeKinds[edge] == EdgeKind.Seam)
            {
                piece = seams.Start[edge] - 1;
                pieceEnd = seams.Start[edge + 1];
            }
            Current = default;
        }

        public Opening Current { get; private set; }

        public readonly OpeningEnumerator GetEnumerator() => this;

        public bool MoveNext()
        {
            if (internalPending)
            {
                internalPending = false;
                var neighbour = tile.EdgeData[edge];
                var back = reverse[edge];
                Current = new(0, 1, PolyRef.Make(tileIndex, neighbour), back >= 0 ? back : ReverseEdge(neighbour));
                return true;
            }
            while (++piece < pieceEnd)
            {
                if (seams.Neighbour[piece] == PolyRef.None)
                    continue;
                Current = new(seams.T0[piece], seams.T1[piece], seams.Neighbour[piece], seams.NeighbourEdge[piece]);
                return true;
            }
            return false;
        }

        private readonly int ReverseEdge(int neighbour)
        {
            var start = tile.PolyStart[poly];
            var n = tile.PolyStart[poly + 1] - start;
            var local = edge - start;
            var a = tile.PolyVerts[edge];
            var b = tile.PolyVerts[start + (local + 1) % n];
            var (ns, ne) = (tile.PolyStart[neighbour], tile.PolyStart[neighbour + 1]);
            for (var i = ns; i < ne; i++)
                if (tile.PolyVerts[i] == b && tile.PolyVerts[i + 1 < ne ? i + 1 : ns] == a)
                    return i - ns;
            throw new InvalidOperationException($"polygon {neighbour} does not share edge {a}-{b} with polygon {poly}");
        }
    }
}
