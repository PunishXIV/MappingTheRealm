namespace MappingTheRealm.Ground;

public sealed class WorldBuilder(double seamHeightTolerance)
{
    private readonly List<NavTile> tiles = [];
    private readonly List<(int X, int Z)> coords = [];
    private readonly Dictionary<(int X, int Z), int> index = [];

    public NavWorld? World { get; private set; }
    public PointLocator? Locator { get; private set; }

    public void Add(IReadOnlyList<((int X, int Z) Tile, NavTile Mesh)> fresh)
    {
        if (fresh.Count == 0)
            return;
        var roles = new Role[tiles.Count + fresh.Count];
        foreach (var (tile, mesh) in fresh)
        {
            if (index.TryGetValue(tile, out var i))
                tiles[i] = mesh;
            else
            {
                i = tiles.Count;
                index.Add(tile, i);
                tiles.Add(mesh);
                coords.Add(tile);
            }
            roles[i] = Role.Changed;
        }

        Expand(roles, Role.Changed, Role.Neighbour);
        Expand(roles, Role.Neighbour, Role.Source);
        var targets = new List<int>();
        var sources = new List<int>();
        for (var i = 0; i < tiles.Count; i++)
        {
            if (roles[i] != Role.None) sources.Add(i);
            if (roles[i] is Role.Changed or Role.Neighbour) targets.Add(i);
        }

        var linked = TileLinker.Link(tiles, targets, sources, seamHeightTolerance);
        var seams = new SeamPieces[tiles.Count];
        World?.SeamArray.CopyTo(seams, 0);
        for (var k = 0; k < targets.Count; k++)
        {
            var t = targets[k];
            if (roles[t] == Role.Changed || !SameSeams(seams[t], linked[k]))
                seams[t] = linked[k];
        }
        World = NavWorld.WithSeams([.. tiles], seams, World);
        Locator = new PointLocator(World, Locator);
    }

    private enum Role : byte { None, Changed, Neighbour, Source }

    private void Expand(Role[] roles, Role from, Role to)
    {
        for (var i = 0; i < tiles.Count; i++)
        {
            if (roles[i] != from) continue;
            var (x, z) = coords[i];
            Mark((x - 1, z));
            Mark((x + 1, z));
            Mark((x, z - 1));
            Mark((x, z + 1));
        }

        void Mark((int X, int Z) tile)
        {
            if (index.TryGetValue(tile, out var i) && roles[i] == Role.None)
                roles[i] = to;
        }
    }

    private static bool SameSeams(SeamPieces a, SeamPieces b) =>
        a.Start.AsSpan().SequenceEqual(b.Start) && a.T0.AsSpan().SequenceEqual(b.T0) &&
        a.T1.AsSpan().SequenceEqual(b.T1) && a.Neighbour.AsSpan().SequenceEqual(b.Neighbour) &&
        a.NeighbourEdge.AsSpan().SequenceEqual(b.NeighbourEdge);
}
