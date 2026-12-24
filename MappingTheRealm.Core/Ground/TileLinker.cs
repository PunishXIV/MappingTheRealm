using System.Runtime.InteropServices;

namespace MappingTheRealm.Ground;

public static class TileLinker
{
    private const double Cell = 2;
    private readonly record struct Edge(int Tile, int Poly, int Local, double AX, double AZ, double AY,
        double BX, double BZ, double BY)
    {
        public double Length { get; } = Math.Sqrt((BX - AX) * (BX - AX) + (BZ - AZ) * (BZ - AZ));
    }

    private readonly record struct CellLink(int Edge, int Next);

    private static (int X0, int X1, int Z0, int Z1) Cells(in Edge edge) =>
        (Grid(Math.Min(edge.AX, edge.BX) - .01), Grid(Math.Max(edge.AX, edge.BX) + .01),
         Grid(Math.Min(edge.AZ, edge.BZ) - .01), Grid(Math.Max(edge.AZ, edge.BZ) + .01));

    private static Edge ReadEdge(NavTile tile, int t, int p, int local)
    {
        var a = tile.VertexOf(p, local);
        var b = tile.VertexOf(p, local + 1);
        return new(t, p, local, tile.X[a], tile.Z[a], tile.Y[a], tile.X[b], tile.Z[b], tile.Y[b]);
    }

    private readonly record struct Piece(double T0, double T1, long Neighbour, byte Edge);

    public static SeamPieces[] Link(IReadOnlyList<NavTile> tiles, double heightTolerance = 1.0)
    {
        var all = Enumerable.Range(0, tiles.Count).ToArray();
        return Link(tiles, all, all, heightTolerance);
    }

    public static SeamPieces[] Link(IReadOnlyList<NavTile> tiles, IReadOnlyList<int> targets, IReadOnlyList<int> sources, double heightTolerance = 1.0)
    {
        var capacity = 0;
        foreach (var t in sources)
            capacity = checked(capacity + MemoryMarshal.AsBytes(tiles[t].EdgeKinds.AsSpan()).Count((byte)EdgeKind.Seam));
        var edges = new Edge[capacity];
        var count = 0;
        var references = 0;
        foreach (var t in sources)
        {
            var tile = tiles[t];
            for (var p = 0; p < tile.PolyCount; p++)
            for (var local = 0; local < tile.EdgeCount(p); local++)
            {
                var index = tile.PolyStart[p] + local;
                if (tile.EdgeKinds[index] != EdgeKind.Seam) continue;
                var edge = ReadEdge(tile, t, p, local);
                if (edge.Length <= .001) continue;
                edges[count++] = edge;
                var (x0, x1, z0, z1) = Cells(edge);
                references = checked(references + (x1 - x0 + 1) * (z1 - z0 + 1));
            }
        }

        var cells = new Dictionary<(int, int), int>(count);
        var links = new CellLink[references];
        var used = 0;
        for (var id = count - 1; id >= 0; --id)
        {
            var (x0, x1, z0, z1) = Cells(edges[id]);
            for (var x = x0; x <= x1; x++)
            for (var z = z0; z <= z1; z++)
            {
                ref var head = ref CollectionsMarshal.GetValueRefOrAddDefault(cells, (x, z), out _);
                links[used] = new(id, head);
                head = ++used;
            }
        }

        var result = new SeamPieces[targets.Count];
        var matches = new List<Piece>();
        var seen = new int[count];
        var visit = 0;
        var all = new List<Piece>();
        var pieces = new List<Piece>();
        for (var r = 0; r < targets.Count; r++)
        {
            var t = targets[r];
            var tile = tiles[t];
            var start = new int[tile.PolyVerts.Length + 1];
            all.Clear();
            for (var p = 0; p < tile.PolyCount; p++)
            for (var local = 0; local < tile.EdgeCount(p); local++)
            {
                var index = tile.PolyStart[p] + local;
                if (tile.EdgeKinds[index] == EdgeKind.Seam)
                {
                    var edge = ReadEdge(tile, t, p, local);
                    matches.Clear();
                    ++visit;
                    var (x0, x1, z0, z1) = Cells(edge);
                    for (var x = x0; x <= x1; x++)
                    for (var z = z0; z <= z1; z++)
                    {
                        if (!cells.TryGetValue((x, z), out var head)) continue;
                        for (var at = head; at != 0; at = links[at - 1].Next)
                        {
                            var id = links[at - 1].Edge;
                            if (seen[id] == visit) continue;
                            seen[id] = visit;
                            ref readonly var candidate = ref edges[id];
                            if (candidate.Tile != t && Match(edge, candidate, heightTolerance, out var lo, out var hi))
                                matches.Add(new(lo, hi, PolyRef.Make(candidate.Tile, candidate.Poly), checked((byte)candidate.Local)));
                        }
                    }
                    matches.Sort((a, b) => a.T0.CompareTo(b.T0));
                    pieces.Clear();
                    double cursor = 0;
                    foreach (var match in matches)
                    {
                        var lo = Math.Max(cursor, match.T0);
                        if (lo > cursor) pieces.Add(new(cursor, lo, PolyRef.None, 0));
                        if (match.T1 > lo) { pieces.Add(match with { T0 = lo }); cursor = match.T1; }
                    }
                    if (cursor < 1 || pieces.Count == 0) pieces.Add(new(cursor, 1, PolyRef.None, 0));
                    for (var i = 0; i < pieces.Count; i++)
                        if ((pieces[i].T1 - pieces[i].T0) * edge.Length < .001 && pieces.Count > 1)
                        {
                            if (i > 0) pieces[i - 1] = pieces[i - 1] with { T1 = pieces[i].T1 };
                            else pieces[1] = pieces[1] with { T0 = pieces[0].T0 };
                            pieces.RemoveAt(i--);
                        }
                    all.AddRange(pieces);
                }
                start[index + 1] = all.Count;
            }
            var t0 = new float[all.Count];
            var t1 = new float[all.Count];
            var neighbours = new long[all.Count];
            var localEdges = new byte[all.Count];
            for (var i = 0; i < all.Count; i++)
            {
                var piece = all[i];
                t0[i] = (float)piece.T0;
                t1[i] = (float)piece.T1;
                neighbours[i] = piece.Neighbour;
                localEdges[i] = piece.Edge;
            }
            result[r] = new(start, t0, t1, neighbours, localEdges);
        }
        return result;
    }

    private static int Grid(double v) => (int)Math.Floor(v / Cell);

    private static bool Match(Edge a, Edge b, double heightTolerance, out double lo, out double hi)
    {
        lo = hi = 0;
        var dx = a.BX - a.AX; var dz = a.BZ - a.AZ;
        var length = a.Length;
        if (length <= .001 || b.Length <= .001) return false;
        if (dx * (b.BX - b.AX) + dz * (b.BZ - b.AZ) >= 0) return false;
        double Offset(double x, double z) => Math.Abs(dx * (z - a.AZ) - dz * (x - a.AX)) / length;
        if (Offset(b.AX, b.AZ) > .01 || Offset(b.BX, b.BZ) > .01) return false;
        double Param(double x, double z) => ((x - a.AX) * dx + (z - a.AZ) * dz) / (length * length);
        var u = Param(b.AX, b.AZ); var v = Param(b.BX, b.BZ);
        lo = Math.Max(0, Math.Min(u, v)); hi = Math.Min(1, Math.Max(u, v));
        if ((hi - lo) * length <= .001) return false;
        for (var i = 0; i < 2; i++)
        {
            var t = i == 0 ? lo : hi;
            var s = (t - u) / (v - u);
            var ay = a.AY + t * (a.BY - a.AY);
            var by = b.AY + s * (b.BY - b.AY);
            if (Math.Abs(ay - by) > heightTolerance) return false;
        }
        return true;
    }
}
