using System.Numerics;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private List<EventPathMoveRoute>? _eventPathMoveRoutes;

    internal IReadOnlyList<EventPathMoveRoute> BuildEventPathMoveRoutes() =>
        _eventPathMoveRoutes ??= ComputeEventPathMoveRoutes();

    internal string? GetEventPathMoveTitle(uint id)
    {
        var sheet = _gameData.GetExcelSheet<EventPathMove>();
        return sheet is not null && sheet.TryGetRow(id, out var row) ? row.Unknown1.ExtractText() : null;
    }

    internal string? GetRideConfirmation(uint id) =>
        _gameData.GetExcelSheet<EventPathMove>().TryGetRow(id, out var row) ? row.Unknown0.ExtractText().Trim() : null;

    private List<EventPathMoveRoute> ComputeEventPathMoveRoutes()
    {
        var routes = new List<EventPathMoveRoute>();
        var sheet = _gameData.GetExcelSheet<EventPathMove>();
        var levels = _gameData.GetExcelSheet<Level>();
        if (sheet is null || levels is null) return routes;
        var pathLengths = new Dictionary<(uint Territory, uint Path), float?>();

        foreach (var row in sheet)
        {
            if (!row.Unknown11 || row.Unknown9 == 0) continue;
            if (!levels.TryGetRow(row.Unknown3, out var start) ||
                !levels.TryGetRow(row.Unknown5, out var end) ||
                !ENpcs.TryGetValue(row.Unknown6, out var npc) ||
                !ENpcs.TryGetValue(row.Unknown7, out var destinationNpc))
                continue;
            if (start.Territory.RowId == 0 || start.Territory.RowId != end.Territory.RowId)
                continue;
            var location = npc.Location
                .Where(x => x.TerritoryId == start.Territory.RowId)
                .MinBy(x => Vector3.DistanceSquared(x.Position3D, new Vector3(start.X, start.Y, start.Z)));
            var destinationLocation = destinationNpc.Location
                .Where(x => x.TerritoryId == end.Territory.RowId)
                .MinBy(x => Vector3.DistanceSquared(x.Position3D, new Vector3(end.X, end.Y, end.Z)));
            if (location is null || destinationLocation is null) continue;

            var directDistance = Vector3.Distance(new Vector3(start.X, start.Y, start.Z),
                new Vector3(end.X, end.Y, end.Z));
            if (directDistance <= 0) continue;
            float pathDistance = 0;
            bool estimated = false;
            foreach (var pathId in new[] { row.Unknown3, row.Unknown4, row.Unknown5 })
            {
                if (pathId == 0) continue;
                var key = (start.Territory.RowId, pathId);
                if (!pathLengths.TryGetValue(key, out var length))
                    pathLengths[key] = length = ReadClientPathLength(key.Item1, pathId);
                if (length is { } value && value > 0)
                    pathDistance += value;
                else
                    estimated = true;
            }
            if (estimated || pathDistance <= 0)
            {
                pathDistance = directDistance;
                estimated = true;
            }
            routes.Add(new EventPathMoveRoute(row.RowId, npc.Id, row.Unknown2, row.Unknown9 * 0.1f,
                pathDistance, estimated,
                new TerritoryNode
                {
                    TerritoryId = location.TerritoryId,
                    Position = location.Position3D,
                    Type = NodeType.EventPathMove,
                    MetadataId = npc.Id,
                },
                new TerritoryNode
                {
                    TerritoryId = end.Territory.RowId,
                    Position = destinationLocation.Position3D,
                    Type = NodeType.PopRange,
                    MetadataId = row.RowId,
                }));
        }
        return routes;
    }

    private float? ReadClientPathLength(uint territoryId, uint pathId)
    {
        if (!_territorySheet.TryGetRow(territoryId, out var territory)) return null;
        var bg = territory.Bg.ExtractText();
        foreach (var name in new[] { "planner", "planmap", "planevent", "planlive" })
        {
            var file = GetLgbFileFromBg(bg, name);
            if (file is null) continue;
            foreach (var layer in file.Layers)
            foreach (var instance in layer.InstanceObjects)
            {
                if (instance.InstanceId != pathId || instance.Object is not LayerCommon.ClientPathInstanceObject path)
                    continue;
                var points = path.ParentData.ControlPointsArray;
                if (points is null || points.Length < 2) return null;
                var scale = instance.Transform.Scale;
                float length = 0;
                for (var i = 1; i < points.Length; i++)
                {
                    var a = points[i - 1].Translation;
                    var b = points[i].Translation;
                    length += new Vector3((b.X - a.X) * scale.X, (b.Y - a.Y) * scale.Y,
                        (b.Z - a.Z) * scale.Z).Length();
                }
                return length > 0 && float.IsFinite(length) ? length : null;
            }
        }
        return null;
    }
}
