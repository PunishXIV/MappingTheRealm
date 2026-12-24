namespace MappingTheRealm.Ground.Build;

public sealed class WalkingPieces
{
    private readonly int[][] piece;
    public int PieceCount { get; }
    public int PieceOf(long poly) => piece[PolyRef.Tile(poly)][PolyRef.Poly(poly)];

    public WalkingPieces(NavWorld world) : this(world, true) { }

    internal WalkingPieces(NavWorld world, bool includeWalks)
    {
        piece = new int[world.Tiles.Count][];
        var polygons = 0;
        for (var t = 0; t < piece.Length; t++)
        {
            piece[t] = new int[world.Tiles[t].PolyCount];
            Array.Fill(piece[t], -1);
            polygons += piece[t].Length;
        }
        var stack = new long[polygons];
        for (var t = 0; t < piece.Length; t++)
            for (var p = 0; p < piece[t].Length; p++)
            {
                if (piece[t][p] >= 0) continue;
                piece[t][p] = PieceCount;
                var depth = 0;
                stack[depth++] = PolyRef.Make(t, p);
                while (depth > 0)
                {
                    var current = stack[--depth];
                    var ct = PolyRef.Tile(current);
                    var cp = PolyRef.Poly(current);
                    var mesh = world.Tiles[ct];
                    if (includeWalks && mesh.Walks is { } walks)
                        for (var i = walks.Start[cp]; i < walks.Start[cp + 1]; i++)
                            Add(ct, walks.Edges[i].To);
                    for (var e = mesh.PolyStart[cp]; e < mesh.PolyStart[cp + 1]; e++)
                    {
                        if (mesh.EdgeKinds[e] == EdgeKind.Internal)
                            Add(ct, mesh.EdgeData[e]);
                        else if (mesh.EdgeKinds[e] == EdgeKind.Seam)
                        {
                            var seam = world.Seams[ct];
                            for (var s = seam.Start[e]; s < seam.Start[e + 1]; s++)
                                if (seam.Neighbour[s] != PolyRef.None)
                                    Add(PolyRef.Tile(seam.Neighbour[s]), PolyRef.Poly(seam.Neighbour[s]));
                        }
                    }
                }
                PieceCount++;

                void Add(int nextTile, int nextPoly)
                {
                    if (piece[nextTile][nextPoly] >= 0) return;
                    piece[nextTile][nextPoly] = PieceCount;
                    stack[depth++] = PolyRef.Make(nextTile, nextPoly);
                }
            }
    }
}
