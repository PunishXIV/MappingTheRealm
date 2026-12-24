using System.Numerics;

namespace MappingTheRealm.Navigation;

public static class MapUtils
{
    internal static Vector2 WorldToMapUv(Vector2 world, Vector2 offset, float scale) =>
        (world + offset) * (scale / 2048f) + new Vector2(0.5f);

    public static Vector3? FlagToPoint(TerritoryNavigation manager)
    {
        return ReadMapFlag() is { } flag ? manager.FindPointOnFloor(flag.Position with { Y = 1024 }) : null;
    }

    internal static unsafe (uint Territory, Vector3 Position)? ReadMapFlag()
    {
        var map = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();
        if (map == null || map->FlagMarkerCount == 0)
            return null;
        var marker = map->FlagMapMarkers[0];
        return marker.TerritoryId == 0 ? null : (marker.TerritoryId, new Vector3(marker.XFloat, 100f, marker.YFloat));
    }
}
