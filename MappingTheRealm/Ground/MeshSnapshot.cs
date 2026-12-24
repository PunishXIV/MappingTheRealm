using MappingTheRealm.Ground;
using System.Collections.Generic;
using System.Threading;

namespace MappingTheRealm.Navigation.Terrain;

public sealed record MeshSnapshot(ulong SceneHash, uint Territory, NavWorld World, PointLocator Locator, int TilesDone, int TilesTotal,
    IReadOnlyDictionary<(int Tile, int Index), int>? LinkAreas = null)
{
    internal CancellationToken Lifetime { get; init; }
}
