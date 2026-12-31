using System;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Map = Lumina.Excel.Sheets.Map;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using static MappingTheRealm.Navigation.MapLegend;

namespace MappingTheRealm.Navigation;

internal readonly record struct MapView(Vector2 Origin, Vector2 Span, Vector2 Offset, float Scale, Vector2 Mouse, bool Hovering, MapLegend Legend)
{
    internal Vector2 Screen(Vector2 xz) => Origin + Span * MapUtils.WorldToMapUv(xz, Offset, Scale);
    internal Vector2 At(Vector3 p) => Screen(new(p.X,p.Z));
    internal Vector2 World => ((Mouse - Origin) / Span - new Vector2(0.5f)) * (2048f / Scale) - Offset;
    internal ImDrawListPtr Draw => ImGui.GetWindowDrawList();

    internal bool Line(Vector2 a, Vector2 b, uint color, bool dashed)
    {
        if (!float.IsFinite(a.X+a.Y+b.X+b.Y)) return false;
        Legend.Path(color, dashed);
        var delta = b-a;
        var length = delta.Length();
        if (dashed && length > 10)
        {
            var n = Math.Min(128, (int)MathF.Ceiling(length / 12));
            for (var i = 0; i < n; i++)
                Draw.AddLine(a+delta*(i/(float)n), a+delta*((i+0.65f)/n), color, 3);
        }
        else
        {
            Draw.AddLine(a,b,0xc0201610,5);
            Draw.AddLine(a,b,color,3);
        }
        var t = Math.Clamp(Vector2.Dot(Mouse-a,delta)/Math.Max(0.01f,length*length),0,1);
        return Hovering && Vector2.DistanceSquared(Mouse,a+t*delta) < 30;
    }
}

internal sealed partial class GameFishingMap
{
    private readonly MapReachability reachability = new();
    private uint discoveryMap;
    private long checkedAt;
    private byte[] missing = [];

    private void DrawExploration(MapView view, uint map)
    {
        if (Svc.Objects.LocalPlayer == null || session.Exploration is not { IsCompletedSuccessfully: true } catalog ||
            catalog.Result.FirstOrDefault(z => z.MapId == map || z.AlternateMaps.Contains(map)) is not { } zone) return;
        if (map != discoveryMap || Environment.TickCount64 >= checkedAt)
        {
            missing = zone.Missing();
            discoveryMap = map;
            checkedAt = Environment.TickCount64+1000;
        }
        foreach (var region in zone.Regions)
        {
            if (!missing.Contains(region.Id)) continue;
            view.Legend.Mark(Undiscovered);
            foreach (var box in region.Boxes)
            {
                if (box.Cylinder)
                {
                    var previous = view.Screen(box.Corner(1,0));
                    for (int i = 1; i <= 24; i++)
                    {
                        var angle = i * (MathF.Tau / 24);
                        var point = view.Screen(box.Corner(MathF.Cos(angle), MathF.Sin(angle)));
                        view.Draw.AddTriangleFilled(view.At(box.Center),previous,point,Undiscovered);
                        view.Draw.AddLine(previous,point,0x8844baff,1);
                        previous = point;
                    }
                    continue;
                }
                var a = view.Screen(box.Corner(-1,-1));
                var b = view.Screen(box.Corner(1,-1));
                var c = view.Screen(box.Corner(1,1));
                var d = view.Screen(box.Corner(-1,1));
                view.Draw.AddQuadFilled(a,b,c,d,Undiscovered);
                view.Draw.AddQuad(a,b,c,d,0x8844baff,1);
            }
            if (region.Boxes.FirstOrDefault() is { } first)
            {
                var p = view.At(first.Center);
                view.Draw.AddCircleFilled(p,10,0xee252433);
                view.Draw.AddText(p - new Vector2(7,8),0xff71dbff,$"{region.Id}");
            }
        }
    }


    private void DrawRoutes(MapView view, uint map, bool local)
    {
        var settings = NavigationPreferences.Current.Display;
        var moving = session.Travel.IsPathing || session.Follower.Waypoints.Count != 0;
        var guide = session.Guide;
        uint territory = local ? Svc.ClientState.TerritoryType : Svc.Data.GetExcelSheet<Map>().GetRowOrDefault(map)?.TerritoryType.RowId ?? 0;
        if (territory == 0) return;
        var guiding = !moving && guide.Steps.Count != 0 &&
            settings.ShowGuideOnMap(territory, guide.StartedAt, travel.PreviewSelectedAt, travel.PreviewSteps);
        var active = moving || guiding;
        if (active ? !settings.ShowLiveRoute : !settings.ShowPreviewRoute) return;
        var steps = guiding ? guide.Steps : moving ? session.Travel.UiRouteSteps : travel.PreviewSteps;
        var cached = local && active ? null : (local ? travel.LocalPaths : remotePaths).Get(session, territory, steps, local);
        var first = guiding ? guide.StepIndex : moving ? Math.Max(0,session.Travel.UiRouteStepIndex) : 0;
        var path = guiding ? guide.Path : session.Follower.Waypoints;
        for (var i=first;i<steps.Count;i++)
        {
            var step = steps[i];
            var from = step.FromTerritoryId == territory;
            var to = step.ToTerritoryId == territory;
            if (!from && !to) continue;
            var a = view.At(step.From);
            var b = view.At(step.PreviewDestination);
            bool walking = step.Mode == TravelMode.Walk;
            uint color = walking ? step.GroundMovement switch
            {
                GroundMovementMode.Flight => Fly, GroundMovementMode.GroundMount => Mount, _ => Foot
            } : step.Mode is TravelMode.Teleport or TravelMode.Return ? Teleport : Transit;
            if (to || !walking) view.Legend.Mark(color);
            var result = cached?[i] ?? default;
            bool hover = false;
            if (!local && result.Points is { Length: > 1 } points && CrossesExclusion(points, territory))
                result = default;
            if (result.Points is { Length: > 1 } pathPoints)
            {
                for (int j = 1; j < pathPoints.Length; ++j)
                    hover |= view.Line(view.At(pathPoints[j-1]),view.At(pathPoints[j]),color,false);
            }
            else if (from && to && !step.IsWardChange && !(local && i == first && path.Count > 0))
                hover = view.Line(a,b,color,true);
            if (from && !walking) view.Draw.AddCircleFilled(a,5,color);
            if (to) view.Draw.AddCircleFilled(b,5,color);
            if (hover || view.Hovering && (from && Vector2.DistanceSquared(a,view.Mouse)<49 || to && Vector2.DistanceSquared(b,view.Mouse)<49))
            {
                if (step.IsWardChange)
                {
                    ImGui.SetTooltip(L.F($"Select ward {step.MetadataId[5..]}. Arrival estimated from district data."));
                    continue;
                }
                var mode = TravelUI.WorldTravelUI.StepViaLabel(step);
                var detail = result.Length is { } cachedLength ? L.F($"{cachedLength:F0} y along path") :
                    walking ? L.F($"{Vector3.Distance(step.From,step.PreviewDestination):F0} y direct") : L.F($"T{step.FromTerritoryId} to T{step.ToTerritoryId}");
                var note = result.Disconnected ? L.T("No continuous walk in the cached mesh.") :
                    result.Points != null ? local ? L.T("Calculated on the current mesh.") : L.T("Cached terrain may differ from the live zone.") : L.T("Dashed lines connect planned stops.");
                ImGui.SetTooltip(L.F($"Leg {i+1}   {mode}   {detail}   ~{step.Cost:F0} s\n{note}"));
            }
        }
        if (!active || !local || Svc.Objects.LocalPlayer is not { } player) return;
        var previous = player.Position;
        var swim = Svc.Condition[ConditionFlag.Diving] || Svc.Condition[ConditionFlag.Swimming];
        var fly = Svc.Condition[ConditionFlag.InFlight];
        var mounted = Svc.Condition[ConditionFlag.Mounted];
        float length = 0;
        for (int i = guiding ? Math.Max(0, guide.FirstWaypoint) : 0; i < path.Count; i++)
        {
            var next = path[i];
            var mode = next.Transfer != null ? Transit : swim || next.Type is WaypointKind.Dive or WaypointKind.Surface ? Water :
                fly ? Fly : mounted ? Mount : Foot;
            length += Vector3.Distance(previous,next.Position);
            if (view.Line(view.At(previous),view.At(next.Position),mode,false))
                ImGui.SetTooltip(L.F($"Waypoint {i+1} / {path.Count}   {length:F0} y along route"));
            previous = next.Position;
        }
    }

    private bool CrossesExclusion(Vector3[] points, uint territory)
    {
        foreach (var area in session.Areas)
        {
            if (area.Territory != territory || !area.Ground || area.Penalty != 0) continue;
            for (int i = 1; i < points.Length; i++)
                if (area.Intersects(new(points[i-1].X,points[i-1].Z),new(points[i].X,points[i].Z))) return true;
        }
        return false;
    }
}
