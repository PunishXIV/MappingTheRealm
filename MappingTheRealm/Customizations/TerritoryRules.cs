using System;
using System.Collections.Generic;
using System.Numerics;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal static class TerritoryRules
{
    internal const int Version = 1;

    internal static bool IsFlyingSupported(SceneDefinition definition) =>
        EnglishData.Row<TerritoryType>(definition.TerritoryID) is { } row && SupportsFlight(row);

    internal static bool SupportsFlight(TerritoryType row) => row.Mount && row.TerritoryIntendedUse.RowId is 1 or 47 or 49;

    internal static void AddLinks(TerritoryMap mesh, SceneDefinition scene, Dictionary<uint, ListedRide> rides, bool duty)
    {
        foreach (var link in GroundLinks(scene, rides, duty))
            mesh.Links.Add((link.Start, link.End));
        if (mesh.Volume == null)
            return;
        foreach (var (_, path) in scene.ClientPaths)
            foreach (var (key, range) in scene.EventRanges)
                if (InsideBox(range, path[0]) && RideTable.CanStart(rides, key, duty))
                {
                    mesh.VolumeLinks.Add((path[0], path[^1]));
                    break;
                }
    }

    internal static List<Terrain.GroundLink> GroundLinks(SceneDefinition scene, Dictionary<uint, ListedRide> rides, bool duty)
    {
        var links = new List<Terrain.GroundLink>();
        foreach (var exit in scene.ExitRanges)
            if (scene.LocalDestination(exit) is { } dest)
                links.Add(new(exit.Transform.Translation, dest, (int)WaypointKind.ClientPath));
        if (LayoutRides.AddLinks(links, scene, rides))
            return links;
        foreach (var (_, path) in scene.ClientPaths)
        {
            FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform? smallest = null;
            ulong boxKey = 0;
            foreach (var (key, range) in scene.EventRanges)
                if (InsideBox(range, path[0]) && (smallest is not { } best ||
                    range.Scale.X * range.Scale.Y * range.Scale.Z < best.Scale.X * best.Scale.Y * best.Scale.Z))
                    (smallest, boxKey) = (range, key);
            if (smallest is not { } box || MathF.Max(box.Scale.X, box.Scale.Z) > 25)
                continue;
            if (RideTable.CanStart(rides, boxKey, duty))
                links.Add(new(box.Translation, path[^1], (int)WaypointKind.ClientPath, box.Rotation, box.Scale));
        }
        return links;
    }

    internal static bool InsideBox(FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform box, Vector3 p)
    {
        var local = Vector3.Transform(p - box.Translation, Quaternion.Conjugate(box.Rotation));
        return MathF.Abs(local.X) <= box.Scale.X && MathF.Abs(local.Y) <= box.Scale.Y && MathF.Abs(local.Z) <= box.Scale.Z;
    }
}
