using System.Numerics;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel.Providers;

internal class WalkProvider : IMovementProvider
{
    public float AnchorSnapEpsilon = 0.01f;

    public Dictionary<uint, List<TerritoryNode>> WorldAnchors = new();

    public IEnumerable<TerritoryNode> GetAnchorNodes() => WorldAnchors.SelectMany(kv => kv.Value);

    public TerritoryNode GetAnchorInstance(TerritoryNode node)
    {
        if (!WorldAnchors.TryGetValue(node.TerritoryId, out var list))
            return node;

        foreach (var n in list)
            if (Vector3.Distance(n.Position, node.Position) < AnchorSnapEpsilon)
                return n;

        return node;
    }
}
