using MappingTheRealm.Ground;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed class WalkingChange(IReadOnlyDictionary<(int X, int Z), NavTile> meshes, IReadOnlyList<(Vector2 Min, Vector2 Max)> areas)
{
    private readonly Dictionary<int, PointLocator> locators = meshes.Values.ToDictionary(m => m.Id, m => new PointLocator(NavWorld.Unlinked(m)));

    public IReadOnlyList<(Vector2 Min, Vector2 Max)> Areas => areas;

    public List<((int X, int Z) Tile, NavTile Mesh)> Changed(IReadOnlyDictionary<(int X, int Z), NavTile?> existing)
    {
        var result = new List<((int X, int Z) Tile, NavTile Mesh)>();
        foreach (var (tile, mesh) in meshes)
            result.Add((tile, existing.GetValueOrDefault(tile) is { } old ? Apply(tile, old) : mesh));
        foreach (var (tile, old) in existing)
            if (old != null && Affects(tile, old) && !meshes.ContainsKey(tile))
                result.Add((tile, Apply(tile, old)));
        return result;
    }

    private bool Affects((int X, int Z) tile, NavTile old) => meshes.ContainsKey(tile) || old.Transfers.LandingTile.Any(locators.ContainsKey);

    public NavTile Apply((int X, int Z) tile, NavTile old)
    {
        if (!Affects(tile, old)) return old;
        var mesh = meshes.GetValueOrDefault(tile) ?? old;
        var jumps = old.Transfers;
        var kept = new List<(int, Vector3, Vector3, int, int, Vector2, TransferKind, float, float)>();
        for (var p = 0; p < old.PolyCount; p++)
            for (var i = jumps.PolyStart[p]; i < jumps.PolyStart[p + 1]; i++)
                if (!Crosses(jumps.Takeoff[i], jumps.Landing[i]) && Poly(old.Id, p, jumps.Takeoff[i]) is >= 0 and var takeoff &&
                    Poly(jumps.LandingTile[i], jumps.LandingPoly[i], jumps.Landing[i]) is >= 0 and var landing)
                    kept.Add((takeoff, jumps.Takeoff[i], jumps.Landing[i], jumps.LandingTile[i], landing, jumps.Direction[i],
                        jumps.Kind[i], jumps.Cost[i], jumps.Rest[i]));
        return mesh.WithTransfers(TileTransfers.Group(mesh.PolyCount, kept));
    }

    private int Poly(int tile, int poly, Vector3 point) => !locators.TryGetValue(tile, out var locator) ? poly :
        locator.Locate(point, 0.3f) is var found && found != PolyRef.None ? PolyRef.Poly(found) : -1;

    private bool Crosses(Vector3 a, Vector3 b)
    {
        foreach (var (min, max) in areas)
            if (MathF.Max(a.X, b.X) >= min.X && MathF.Min(a.X, b.X) <= max.X && MathF.Max(a.Z, b.Z) >= min.Y && MathF.Min(a.Z, b.Z) <= max.Y)
                return true;
        return false;
    }
}
