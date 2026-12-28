using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina;
using Lumina.Data.Files;
using Lumina.Excel.Sheets;
using static Lumina.Data.Parsing.Layer.LayerCommon;

namespace MappingTheRealm;

internal sealed record ExploreBox(Vector3 Center, Vector3 Size, float Yaw, bool Cylinder)
{
    internal bool Contains(Vector3 point)
    {
        var delta = point - Center;
        if (Math.Abs(delta.Y) > Size.Y || Size.X <= 0 || Size.Z <= 0) return false;
        var local = Vector2.Transform(new Vector2(delta.X,delta.Z), Matrix3x2.CreateRotation(Yaw)) / new Vector2(Size.X,Size.Z);
        return Cylinder ? local.LengthSquared() <= 1 : Math.Abs(local.X) <= 1 && Math.Abs(local.Y) <= 1;
    }

    internal Vector2 Corner(float x, float z) => new Vector2(Center.X, Center.Z) +
        Vector2.Transform(new Vector2(x * Size.X, z * Size.Z), Matrix3x2.CreateRotation(-Yaw));

    internal IEnumerable<Vector3> FlightTargets(Vector3 start)
    {
        var points = new List<Vector3> { Center };
        for (int x = -1; x <= 1; x++)
        for (int z = -1; z <= 1; z++)
        {
            if (x == 0 && z == 0) continue;
            var scale = Cylinder && x != 0 && z != 0 ? 0.6f : 0.85f;
            var p = Corner(x * scale, z * scale);
            points.Add(new(p.X, Center.Y, p.Y));
        }
        return points.Where(Contains).OrderBy(p => Vector3.DistanceSquared(start, p));
    }
}

internal sealed record ExploreRegion(byte Id, ExploreBox[] Boxes);
internal sealed partial record ExploreZone(uint Territory, uint MapId, uint Expansion, string ExpansionName, string Name, ExploreRegion[] Regions)
{
    internal List<uint> AlternateMaps { get; } = [];

    internal static ExploreZone[] Read(GameData data)
    {
        var zones = new List<ExploreZone>();
        var shared = new Dictionary<(uint Territory, int Index, bool Small, uint Mask),ExploreZone>();
        foreach (var map in data.GetExcelSheet<Map>()!.OrderByDescending(m => m.TerritoryType.ValueNullable?.Map.RowId == m.RowId))
        {
            if (map.DiscoveryFlag == 0 || map.DiscoveryIndex < 0 ||
                map.TerritoryType.ValueNullable is not { IsInUse: true } t || t.TerritoryIntendedUse.RowId != 1) continue;
            var key = (t.RowId,(int)map.DiscoveryIndex,map.DiscoveryArrayByte,(uint)map.DiscoveryFlag);
            if (shared.TryGetValue(key,out var existing))
            {
                existing.AlternateMaps.Add(map.RowId);
                continue;
            }
            var bg = t.Bg.ToString();
            var path = "bg/" + bg[..(bg.LastIndexOf('/') + 1)] + "planmap.lgb";
            var boxes = new Dictionary<byte, List<ExploreBox>>();
            if (data.GetFile<LgbFile>(path) is { } file)
            foreach (var layer in file.Layers)
            foreach (var obj in layer.InstanceObjects)
            {
                if (obj.Object is not MapRangeInstanceObject r || r.DiscoveryEnabled == 0 ||
                    r.Map != 0 && r.Map != map.RowId) continue;
                var p = obj.Transform.Translation;
                var s = obj.Transform.Scale;
                if (!boxes.TryGetValue(r.DiscoveryId, out var group)) boxes.Add(r.DiscoveryId, group = []);
                group.Add(new(new(p.X, p.Y, p.Z), Vector3.Abs(new(s.X, s.Y, s.Z)), obj.Transform.Rotation.Y,
                    r.ParentData.TriggerBoxShape == Lumina.Data.Parsing.Layer.TriggerBoxShape.TriggerBoxShapeCylinder));
            }
            var regions = new List<ExploreRegion>();
            for (byte i = 0; i < (map.DiscoveryArrayByte ? 16 : 32); i++)
                if ((map.DiscoveryFlag & (1u << i)) != 0)
                    regions.Add(new(i, boxes.TryGetValue(i, out var list)
                        ? list.OrderByDescending(b => b.Size.X * b.Size.Z).ToArray() : []));
            if (regions.Count == 0) continue;
            zones.Add(new(t.RowId, map.RowId, t.ExVersion.RowId,
                t.ExVersion.ValueNullable?.Name.ExtractText() ?? "", t.PlaceName.Value.Name.ExtractText(), regions.ToArray()));
            shared.Add(key,zones[^1]);
        }
        return zones.OrderBy(z => z.Expansion).ThenBy(z => z.Name).ToArray();
    }
}
