using System.Numerics;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel.Providers;

internal class WarpProvider(MappingNavigator navigator) : IMovementProvider
{
    public IEnumerable<TerritoryNode> GetAnchorNodes()
    {
        foreach (var warp in navigator.GetWarps().Values)
        {
            if (warp.Instances.Count == 0) continue;

            foreach (var instance in warp.Instances)
            {
                Vector3? distancedTo = null;

                if (instance.OwnerType == "npc" && navigator.GetWarpNpcs().TryGetValue(instance.OwnerId, out var warpNpc))
                {
                    var nearest = warpNpc.Location.FirstOrDefault(l =>
                        Vector3.Distance(l.PositionInFront(MappingConfig.DistanceToNPCs), instance.Location.Position3D) <= 6f);
                    if (nearest != null)
                        distancedTo = nearest.PositionInFront(3f);
                }

                yield return new TerritoryNode
                {
                    TerritoryId = instance.Location.TerritoryId,
                    Position = instance.Location.Position3D,
                    DistancedPosition = distancedTo,
                    Type = NodeType.Warp,
                    MetadataId = instance.OwnerId
                };

                if (warp.PopRange?.Location == null) continue;
                yield return new TerritoryNode
                {
                    TerritoryId = warp.PopRange.Location.TerritoryId,
                    Position = warp.PopRange.Location.Position3D,
                    Type = NodeType.PopRange,
                    MetadataId = warp.PopRange.Id
                };
            }
        }
    }
}
