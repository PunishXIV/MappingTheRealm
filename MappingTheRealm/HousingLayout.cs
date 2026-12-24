using System;
using System.Collections.Generic;
using System.Linq;

namespace MappingTheRealm.Navigation;

internal sealed class HousingLayout(uint territory, HashSet<uint> groups, BackgroundPart[] bases, Dictionary<uint, string> paths)
{
    internal static HousingLayout? Read(SceneDefinition scene)
    {
        try
        {
            var file = SceneFiles.ForComparison(scene.TerritoryID, scene.CFCID, scene.FilterKey,
                scene.FestivalPhases(), scene.ZoneSGs, SceneFiles.CacheLayoutReads(static path => Svc.Data.GetFile(path)?.Data));
            return FromFile(file);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Cannot verify plot foundations for {Territory}, using division cache", scene.TerritoryID);
            return null;
        }
    }

    internal static HousingLayout FromFile(SceneFiles.FileScene file)
    {
        var groups = file.PlotGroups;
        var floors = file.BgParts.Where(p => groups.Contains((uint)(p.Key >> 32)) && (p.Key & 0xFFFFFF) == 0).ToArray();
        if (groups.Count != 60 || floors.Length != groups.Count || floors.Any(p => p.Analytic) ||
            !groups.SetEquals(floors.Select(p => (uint)(p.Key >> 32))))
            throw new InvalidOperationException($"Found {groups.Count} plots and {floors.Length} foundations");
        return new(file.TerritoryID, groups, floors, floors.Select(p => p.Crc).Distinct().ToDictionary(c => c, c => file.MeshPaths[c]));
    }

    internal bool IsExterior(ulong key) => (key & 0xFFFFFF) != 0 && groups.Contains((uint)(key >> 32));

    internal void ApplyBases(SceneDefinition scene)
    {
        if (scene.TerritoryID != territory) throw new InvalidOperationException("Housing territory changed");
        scene.BgParts.RemoveAll(p => groups.Contains((uint)(p.Key >> 32)));
        scene.BgParts.AddRange(bases);
        foreach (var (crc, path) in paths) scene.MeshPaths[crc] = path;
    }
}
