using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using MappingTheRealm.Ground;
using MappingTheRealm.Navigation.Terrain;
using static MappingTheRealm.Navigation.MapLegend;

namespace MappingTheRealm.Navigation;

internal sealed class MapReachability
{
    private const int Resolution = 192;

    private sealed record Strip(int X, int End, int Z, uint Color);
    private sealed record Coverage(PieceReach Pieces, int Origin, bool[] Reached, List<Strip> Strips);
    private Task<Coverage>? build;
    private MeshSnapshot? source;
    private Vector2 offset;
    private float scale, elevation;
    private bool jumps;
    private Vector3? goal;
    private Task<List<Vector3>>? probe;
    private CancellationTokenSource? probeCancel;

    internal void StopProbe()
    {
        probeCancel?.Cancel();
        probeCancel?.Dispose();
        probeCancel = null;
        goal = null;
        probe = null;
    }
    private Vector3 start;
    private bool flight;
    private readonly List<(long Poly, Vector3 Point)> floors = [];

    internal bool Expired => source?.Lifetime.IsCancellationRequested == true;

    internal void Clear()
    {
        source = null;
        build = null;
        StopProbe();
    }

    private static Coverage Calculate(MeshSnapshot mesh, long poly, float height, bool transfers, Vector2 offset, float scale, Scene.DiveRanges? water)
    {
        var reach = PieceReach.Get(mesh.World);
        var origin = reach.PieceOf(poly);
        var reachable = transfers ? reach.Reached([poly],static (_,_)=>true,mesh.Lifetime) : reach.WalkingFrom([poly],mesh.Lifetime);
        var rows = new List<Strip>();
        var candidates = new List<(long Poly, Vector3 Point)>();
        var step = 2048f / (scale * Resolution);
        for (int z=0;z<Resolution;z++)
        {
            mesh.Lifetime.ThrowIfCancellationRequested();
            uint previous = 0;
            int first = 0;
            for (int x=0;x<=Resolution;x++)
            {
                uint color = 0;
                if (x < Resolution)
                {
                    var point = (new Vector2(x+0.5f,z+0.5f) - new Vector2(Resolution/2)) * step - offset;
                    candidates.Clear();
                    mesh.Locator.Floors(new(point.X,float.MaxValue,point.Y),0,candidates);
                    float best = float.MaxValue;
                    foreach (var (candidate,p) in candidates)
                    {
                        if (MathF.Abs(p.X-point.X)>0.01f || MathF.Abs(p.Z-point.Y)>0.01f || MathF.Abs(p.Y-height)>=best) continue;
                        best = MathF.Abs(p.Y-height);
                        var piece = reach.PieceOf(candidate);
                        color = piece == origin ? Walk : reachable[piece] ? Transfer : Disconnected;
                        if (water?.Divable(p+Vector3.UnitY) == true) color = Dive;
                    }
                }
                if (previous == color) continue;
                if (previous != 0) rows.Add(new(first,x,z,previous));
                first = x;
                previous = color;
            }
        }
        return new(reach,origin,reachable,rows);
    }

    internal void Draw(NavigationSession session, MapView view)
    {
        if (Svc.Objects.LocalPlayer is not { } player ||
            session.Ground.WalkSnapshot(session.Territory.CurrentKey) is not { } mesh || mesh.Territory != Svc.ClientState.TerritoryType)
        {
            Clear();
            if (view.Hovering) ImGui.SetTooltip(L.T("Reachability needs a complete ground mesh."));
            return;
        }
        var here = player.Position;
        var poly = mesh.Locator.Locate(here);
        if (poly == PolyRef.None && !mesh.Locator.Nearest(here,new(1),2,out poly,out _))
        {
            if (view.Hovering) ImGui.SetTooltip(L.T("Stand on the ground to inspect connectivity."));
            return;
        }
        var transfers = NavigationPreferences.Current.Ground.AllowJumps;
        if (build is {IsCompleted:false}) return;
        if (!ReferenceEquals(source,mesh) || offset != view.Offset || scale != view.Scale || transfers != jumps || MathF.Abs(here.Y-elevation) > 8 ||
            build is { IsCompletedSuccessfully:true } done && done.Result.Origin != done.Result.Pieces.PieceOf(poly))
        {
            source = mesh;
            offset = view.Offset;
            scale = view.Scale;
            jumps = transfers;
            elevation = here.Y;
            goal = null;
            var water = session.Territory.Dive;
            build = Task.Run(() => Calculate(mesh,poly,here.Y,transfers,view.Offset,view.Scale,water),mesh.Lifetime);
            return;
        }
        if (build is not {IsCompletedSuccessfully:true}) return;
        var coverage = build.Result;
        var step = view.Span/Resolution;
        var draw = view.Draw;
        foreach (var row in coverage.Strips)
        {
            view.Legend.Mark(row.Color);
            draw.AddRectFilled(view.Origin+new Vector2(row.X,row.Z)*step,view.Origin+new Vector2(row.End,row.Z+1)*step,row.Color);
        }
        if (!view.Hovering) return;
        var world = view.World;
        floors.Clear();
        mesh.Locator.Floors(new(world.X,float.MaxValue,world.Y),0,floors);
        var levels = floors.Where(f=>Math.Abs(f.Point.X-world.X)<0.02f && Math.Abs(f.Point.Z-world.Y)<0.02f)
            .OrderBy(f=>Math.Abs(f.Point.Y-here.Y)).DistinctBy(f=>MathF.Round(f.Point.Y,1)).Take(6).ToArray();
        if (levels.Length == 0) { ImGui.SetTooltip(L.T("No ground at cursor. Colors sample the floor closest to your elevation.")); return; }
        var description = L.T("Ground connectivity at cursor");
        foreach (var level in levels)
        {
            var piece = coverage.Pieces.PieceOf(level.Poly);
            var label = piece == coverage.Origin ? L.T("Walk") : coverage.Reached[piece] ? L.T("Via transfer") : L.T("Disconnected on ground");
            description += L.F($"\nElevation {level.Point.Y:F1}   {label}");
        }
        var target = levels[0].Point;
        var canFly = session.Travel.Shared.UseMount && session.Travel.Shared.UseFlight && TravelPlayer.CanFly &&
            session.Territory.Query?.VolumeQuery != null && !WorldTravel.GameInterop.MountAccess.ReadMapRestrictions().FlightDisabled;
        description += canFly ? L.T("\nFlight available") : L.T("\nFlight unavailable");
        if (session.Territory.Dive?.Divable(target+Vector3.UnitY)==true) description += L.T("   Dive area");
        if (ImGui.GetIO().KeyShift && !session.Travel.IsPathing && session.Follower.Waypoints.Count == 0 &&
            !session.Movement.TaskInProgress && session.Territory.IsCurrentMeshReady)
        {
            var landing = GroundRoutes.Landing(mesh.Locator,session.Ground.Collision,target,session.Territory.GroundGuardAreas);
            description += landing.Known ? landing.Point != null ? L.T("   Landing valid") : L.T("   No landing") : L.T("   Landing unknown");
            var useFlight = canFly && landing.Point != null;
            if (probe is not { IsCompleted:false } && (goal == null || Vector3.DistanceSquared(goal.Value,target)>4 ||
                Vector3.DistanceSquared(start,here)>4 || useFlight != flight) && !session.Territory.PathfindInProgress && session.Territory.Query != null)
            {
                goal = target;
                flight = useFlight;
                start = here;
                probeCancel?.Dispose();
                probeCancel = CancellationTokenSource.CreateLinkedTokenSource(mesh.Lifetime);
                probe = session.Territory.QueryPathBasic(start,target,flight,externalCancel:probeCancel.Token);
            }
            if (goal is { } end && Vector3.DistanceSquared(end,target)<=4 && probe is { IsCompleted:true })
            {
                if (probe.IsCompletedSuccessfully && probe.Result.Count > 0 && Vector3.Distance(probe.Result[^1],end)<3)
                {
                    var prev = start;
                    float length = 0;
                    foreach (var point in probe.Result)
                    {
                        length += Vector3.Distance(prev,point);
                        view.Line(view.At(prev),view.At(point),flight ? Fly : Foot,false);
                        prev = point;
                    }
                    description += "\n" + (flight ? L.F($"Flight route   {length:F0} y") : L.F($"Ground route   {length:F0} y"));
                }
                else description += "\n" + (L.Message(probe.Exception?.GetBaseException().Message) ?? L.T("No complete route found."));
            }
            else description += L.T("\nChecking route...");
        }
        else description += L.T("\nHold Shift to check a route to the closest floor.");
        ImGui.SetTooltip(description);
    }
}
