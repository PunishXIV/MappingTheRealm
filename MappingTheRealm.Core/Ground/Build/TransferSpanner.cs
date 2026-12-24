using System.Diagnostics;
using System.Numerics;
using MappingTheRealm.Ground.Search;

namespace MappingTheRealm.Ground.Build;

public static class TransferSpanner
{
    public const double K = 1.2;
    public const double S = 3;
    private const int SearchNodeLimit = 100_000;

    public sealed record Result(int Before, int Dropped, int NodeLimitHits, double WallSeconds);
    private readonly record struct Link(int Tile, int Id, int Index, int Poly, float Cost);

    private sealed class Filter(bool[][] kept)
    {
        public bool Allows(int tile, int index) => kept[tile][index];
    }

    public static Result Run(List<(int X, int Z, NavTile? Tile)> output, CancellationToken cancel = default)
    {
        var wall = Stopwatch.StartNew();
        var tiles = new List<((int X, int Z) Tile, NavTile Mesh)>();
        for (var i = 0; i < output.Count; i++)
            if (output[i].Tile is { } mesh) tiles.Add(((output[i].X, output[i].Z), mesh));
        if (tiles.Count == 0) return new(0, 0, 0, wall.Elapsed.TotalSeconds);
        var builder = new WorldBuilder(new BuilderSettings().SeamHeightTolerance);
        builder.Add(tiles);
        var world = builder.World!;
        var locator = builder.Locator!;
        var pieces = new WalkingPieces(world);
        var count = 0;
        for (var t = 0; t < world.Tiles.Count; t++) count += world.Tiles[t].Transfers.Count;
        var links = new Link[count];
        var at = 0;
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var transfers = world.Tiles[t].Transfers;
            for (var p = 0; p < world.Tiles[t].PolyCount; p++)
                for (var i = transfers.PolyStart[p]; i < transfers.PolyStart[p + 1]; i++)
                    links[at++] = new Link(t, world.Tiles[t].Id, i, p, transfers.Cost[i]);
        }
        Array.Sort(links, static (a, b) =>
        {
            var cost = a.Cost.CompareTo(b.Cost);
            if (cost != 0) return cost;
            var id = a.Id.CompareTo(b.Id);
            return id != 0 ? id : a.Index.CompareTo(b.Index);
        });
        var kept = new bool[world.Tiles.Count][];
        for (var t = 0; t < kept.Length; t++) kept[t] = new bool[world.Tiles[t].Transfers.Count];
        Func<int, int, bool> allowed = new Filter(kept).Allows;
        var search = new PolyanyaSearch(SearchNodeLimit, landingDominance: true) { Detail = PolyanyaSearch.ResultDetail.Exists };
        var nodeLimitHits = 0;
        var dropped = 0;
        for (var n = 0; n < links.Length; n++)
        {
            cancel.ThrowIfCancellationRequested();
            var link = links[n];
            var transfers = world.Tiles[link.Tile].Transfers;
            var landingTile = world.LandingTile[link.Tile][link.Index];
            var source = PolyRef.Make(link.Tile, link.Poly);
            var takeoff = locator.Locate(transfers.Takeoff[link.Index], .3f);
            if (takeoff == PolyRef.None) takeoff = source;
            if (landingTile < 0 || pieces.PieceOf(takeoff) != pieces.PieceOf(source))
            {
                kept[link.Tile][link.Index] = true;
                continue;
            }
            var path = search.Find(world, transfers.Takeoff[link.Index], takeoff, transfers.Landing[link.Index],
                PolyRef.Make(landingTile, transfers.LandingPoly[link.Index]), allowed, K * link.Cost + S, cancel);
            if (path.Stats.NodeLimitHit) nodeLimitHits++;
            var keep = !path.Found || path.Stats.NodeLimitHit;
            kept[link.Tile][link.Index] = keep;
            if (!keep) dropped++;
        }
        if (dropped == 0) return new(count, 0, nodeLimitHits, wall.Elapsed.TotalSeconds);
        var byId = new Dictionary<int, int>(tiles.Count);
        for (var i = 0; i < output.Count; i++) if (output[i].Tile is { } tile) byId.Add(tile.Id, i);
        for (var t = 0; t < world.Tiles.Count; t++)
        {
            var tile = world.Tiles[t]; var old = tile.Transfers;
            var items = new List<(int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly,
                Vector2 Direction, TransferKind Kind, float Cost, float FromRest)>(old.Count);
            for (var p = 0; p < tile.PolyCount; p++)
                for (var i = old.PolyStart[p]; i < old.PolyStart[p + 1]; i++)
                    if (kept[t][i]) items.Add((p, old.Takeoff[i], old.Landing[i], old.LandingTile[i], old.LandingPoly[i],
                        old.Direction[i], old.Kind[i], old.Cost[i], old.Rest[i]));
            if (items.Count == old.Count) continue;
            var index = byId[tile.Id];
            output[index] = (output[index].X, output[index].Z, tile.WithTransfers(TileTransfers.Group(tile.PolyCount, items)));
        }
        return new(count, dropped, nodeLimitHits, wall.Elapsed.TotalSeconds);
    }
}
