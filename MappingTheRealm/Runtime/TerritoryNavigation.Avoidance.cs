using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Terrain;

namespace MappingTheRealm.Navigation;

public sealed partial class TerritoryNavigation
{
    internal volatile AvoidanceArea[] Restrictions = [];
    internal static bool Crosses(AvoidanceArea area, Vector3 start, IReadOnlyList<Waypoint> path)
    {
        var a = new Vector2(start.X,start.Z);
        for (var i=0;i<path.Count;i++)
        {
            var b = new Vector2(path[i].Position.X,path[i].Position.Z);
            if (area.Intersects(a,b)) return true;
            a=b;
        }
        return false;
    }

    internal bool Blocked(Vector3 start, IReadOnlyList<Waypoint> route, bool flying)
    {
        foreach (var area in Restrictions)
            if (area.Penalty==0 && (flying ? area.Flight : area.Ground) && Crosses(area,start,route)) return true;
        return false;
    }

    private List<Waypoint> PlanWithAreas(RouteRequest request, MeshSnapshot? snapshot, CancellationToken token, FlightQuery? worker = null)
    {
        var furniture = request.Flying ? null : Ground?.Furniture;
        for (int cuts = 0; ; ++cuts)
        {
            var route = PlanWithRestrictions(request, snapshot, worker, token);
            if (furniture == null || snapshot == null || route.Count == 0) return route;
            var hit = furniture.FirstHit(request.From, route);
            if (hit < 0) return route;
            if (cuts >= GroundRoutes.MaxAreaCuts || furniture.Cut(snapshot.World, snapshot.Locator, hit) is not { } cut)
                return [];
            snapshot = snapshot with { World = cut.World, Locator = cut.Locator };
        }
    }

    private List<Waypoint> PlanWithRestrictions(RouteRequest request, MeshSnapshot? snapshot, FlightQuery? worker, CancellationToken token)
    {
        var direct=Plan(request,snapshot,token,worker);
        var all=Restrictions;
        if (direct.Count==0 || all.Length==0 || Query is not { } query) return direct;
        var areas=all.Where(a=>request.Flying?a.Flight:a.Ground).OrderBy(a=>a.Penalty).ToArray();
        var from=request.From;
        var to=direct[^1].Position;
        var hit=areas.FirstOrDefault(a=>Crosses(a,from,direct));
        if (hit==null) return direct;
        List<Waypoint> alternate=[];
        if (request.Flying && request.AvoidCenter==null && request.ExitRangeId==0 && Dive?.Divable(to)!=true)
        {
            var c=hit.Center;
            alternate=Plan(request with { AvoidCenter=new(c.X,to.Y,c.Y), AvoidRadius=hit.Bound+0.5f },snapshot,token,worker);
        }
        else if (!request.Flying && snapshot!=null && request.AvoidCenter==null && Dive?.Divable(to)!=true && Dive?.Divable(from)!=true)
        {
            var walk=GroundRoutes.FindWalkOutside(snapshot.World,snapshot.Locator,GroundRoutes.NewSearch(),from,to,
                candidate=>
                {
                    var path=GroundRoute.FromWalk(candidate,snapshot);
                    if (query.CrossedExitRange(path,to) is {} box)
                        return (box.Footprint(0.75f),box.Bounds.Min.Y,box.Bounds.Max.Y,"zone exit");
                    foreach (var area in areas)
                        if (Crosses(area,from,path)) return (area.Ring(0.6f),float.NegativeInfinity,float.PositiveInfinity,"avoidance area");
                    return null;
                },ChangedColliderAreas(),token);
            if (walk.Found) alternate=GroundRoute.FromWalk(walk,snapshot);
        }
        var cost=Cost(direct);
        var alternative=Cost(alternate);
        if (alternative<cost) return alternate;
        return double.IsFinite(cost) ? direct : [];

        double Cost(List<Waypoint> path)
        {
            if (path.Count==0) return double.PositiveInfinity;
            double length=0;
            var p=from;
            foreach (var w in path) { length+=Vector3.Distance(p,w.Position); p=w.Position; }
            foreach (var area in areas)
                if (Crosses(area,from,path))
                {
                    if (area.Penalty==0) return double.PositiveInfinity;
                    length+=area.Penalty;
                }
            return length;
        }
    }
}
