using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Lumina;
using Lumina.Data.Files;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using static Lumina.Data.Parsing.Layer.LayerCommon;

namespace MappingTheRealm;

internal sealed record Landmark(uint Territory, uint MapId, uint Id, string Name, string Zone, Vector3 Target, ExploreBox[] Areas)
{
    internal static Landmark[] Read(GameData data)
    {
        var names = data.GetExcelSheet<PlaceName>()!;
        var markers = data.GetSubrowExcelSheet<MapMarker>()!;
        var results = new List<Landmark>();
        foreach (var t in data.GetExcelSheet<TerritoryType>()!)
        {
            if (!t.IsInUse || t.TerritoryIntendedUse.RowId is not (0 or 1) ||
                t.Map.ValueNullable is not { SizeFactor: > 0 } map || map.TerritoryType.RowId != t.RowId) continue;
            var ranges = new Dictionary<uint,List<ExploreBox>>();
            var labels = new Dictionary<uint,Vector3>();
            var bg = t.Bg.ToString();
            var path = "bg/" + bg[..(bg.LastIndexOf('/') + 1)] + "planmap.lgb";
            if (data.GetFile<LgbFile>(path) is { } file)
            foreach (var layer in file.Layers)
            {
                if (layer.FestivalID != 0) continue;
                foreach (var obj in layer.InstanceObjects)
                {
                    if (obj.Object is not MapRangeInstanceObject r || r.PlaceNameEnabled == 0 ||
                        r.Map != 0 && r.Map != map.RowId || r.ParentData.TriggerBoxShape is not
                        (TriggerBoxShape.TriggerBoxShapeBox or TriggerBoxShape.TriggerBoxShapeCylinder)) continue;
                    var p = obj.Transform.Translation;
                    var s = obj.Transform.Scale;
                    if (s.X == 0 || s.Z == 0) continue;
                    var area = new ExploreBox(new(p.X,p.Y,p.Z),Vector3.Abs(new(s.X,s.Y,s.Z)),obj.Transform.Rotation.Y,
                        r.ParentData.TriggerBoxShape == TriggerBoxShape.TriggerBoxShapeCylinder);
                    Add(r.PlaceNameBlock, area);
                    if (r.PlaceNameSpot != r.PlaceNameBlock) Add(r.PlaceNameSpot, area);
                }
            }
            if (map.MapMarkerRange != 0 && markers.TryGetRow(map.MapMarkerRange,out var group))
                foreach (var marker in group)
                {
                    var id = marker.PlaceNameSubtext.RowId;
                    if (id == 0 || marker.Icon == 60441) continue;
                    var point = (new Vector2(marker.X,marker.Y) - new Vector2(1024)) * (100f/map.SizeFactor)
                        - new Vector2(map.OffsetX,map.OffsetY);
                    labels.TryAdd(id,new(point.X,0,point.Y));
                }
            foreach (var id in ranges.Keys.Union(labels.Keys))
            {
                if (!names.TryGetRow(id,out var place)) continue;
                var name = place.Name.ExtractText();
                if (string.IsNullOrWhiteSpace(name)) continue;
                var areas = ranges.GetValueOrDefault(id)?.OrderByDescending(b=>b.Size.X*b.Size.Z).ToArray() ?? [];
                var target = labels.TryGetValue(id,out var point) ? point : areas[0].Center;
                results.Add(new(t.RowId,map.RowId,id,name,t.PlaceName.Value.Name.ExtractText(),target,areas));
            }
            void Add(uint id,ExploreBox box)
            {
                if (id == 0) return;
                if (!ranges.TryGetValue(id,out var list)) ranges.Add(id,list=[]);
                list.Add(box);
            }
        }
        return results.OrderBy(l=>l.Zone).ThenBy(l=>l.Name).ToArray();
    }
}
