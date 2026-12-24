using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal static class LayoutRides
{
    private static readonly Lazy<Dictionary<uint, ListedRide>> table = new(() =>
    {
        try
        {
            return RideTable.Read(Svc.Data.Excel);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "The game's ride table could not be read; rides are guessed from the layout");
            return [];
        }
    });

    internal static Dictionary<uint, ListedRide> Table => table.Value;

    internal static bool IsOpen(this ListedRide ride, SceneDefinition scene)
    {
        if (ride.Festival == 0)
            return true;
        foreach (var layer in scene.FestivalLayers)
            if ((ushort)layer == ride.Festival && layer >> 16 >= ride.Phase)
                return true;
        return false;
    }

    internal static bool AddLinks(List<Terrain.GroundLink> links, SceneDefinition scene, Dictionary<uint, ListedRide> rides)
    {
        var paths = new Dictionary<uint, Vector3[]>();
        foreach (var path in scene.ClientPaths)
            paths[(uint)(path.Key >> 32)] = path.Points;
        var listed = false;
        var pads = new Dictionary<uint, Vector3>();
        foreach (var (key, box) in scene.EventRanges)
        {
            if (!rides.TryGetValue((uint)(key >> 32), out var ride))
                continue;
            if (!paths.TryGetValue(ride.Path, out var points))
            {
                if (ride.Path == 0 && !scene.ClientPaths.Exists(path => TerritoryRules.InsideBox(box, path.Points[0])))
                    pads[(uint)(key >> 32)] = box.Translation;
                continue;
            }
            listed = true;
            if (ride.IsOpen(scene))
                links.Add(new(box.Translation, points[^1], (int)WaypointKind.ClientPath, box.Rotation, box.Scale));
        }
        foreach (var (pad, landing) in RideTable.PadLandings(pads, scene.PopRanges.Values))
        {
            var box = scene.EventRanges.Find(range => (uint)(range.Key >> 32) == pad).Transform;
            links.Add(new(box.Translation, landing, (int)WaypointKind.ClientPath, box.Rotation, box.Scale));
        }
        return listed;
    }

    internal static void RegisterRanges(TerritoryMap map, SceneDefinition scene, Dictionary<uint, ListedRide> rides)
    {
        foreach (var (key, box) in scene.EventRanges)
        {
            var id = (uint)(key >> 32);
            if (rides.TryGetValue(id, out var ride) && ride.IsOpen(scene))
                map.RideRanges.Add(new(id, new(box.Compose()), null));
        }
    }
}
