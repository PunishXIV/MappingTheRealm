using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;
using MappingTheRealm.Ground;
using MappingTheRealm.Navigation.Terrain;

namespace MappingTheRealm.Navigation;

internal sealed class FailurePanel(NavigationSession session, Action currents, Action unlocks, DiagnosticExport export)
{
    private TravelReport? dismissed, analyzed;
    private Task<string>? diagnosis;
    private Task? partial;

    internal void Draw()
    {
        if (session.Travel.LatestReport is not {} report || report==dismissed ||
            report.Read() is not { Active:false,Status:"Route failed" } snapshot) return;
        using var id=ImRaii.PushId("failure");
        ImGui.TextColored(new Vector4(1,0.65f,0.36f,1),L.T("Travel stopped"));
        ImGui.SameLine();
        if (ImGui.SmallButton(L.T("Dismiss"))) { dismissed=report; return; }
        ImGui.SameLine();
        export.Draw();
        var reason=snapshot.Entries.LastOrDefault()?.Detail ?? L.T("No route found.");
        ImGui.TextWrapped(L.Message(reason));
        if (report.Goal is {} goal)
        {
            var (territory,point)=goal;
            if (analyzed!=report)
            {
                analyzed=report;
                diagnosis=null;
                if (territory==Svc.ClientState.TerritoryType && Svc.Objects.LocalPlayer is {} player &&
                    session.Ground.WalkSnapshot(session.Territory.CurrentKey) is {} mesh && mesh.Territory==territory)
                {
                    var origin=player.Position;
                    var areas=session.Territory.Restrictions;
                    diagnosis=Task.Run(()=>Diagnose(mesh,origin,point,areas),mesh.Lifetime);
                }
            }
            if (diagnosis is {IsCompletedSuccessfully:true} && diagnosis.Result.Length>0) ImGui.TextWrapped(L.T(diagnosis.Result));
            if (session.Travel.Transport is {IsCompletedSuccessfully:true} stops)
            {
                var flight=stops.Result.FirstOrDefault(r=>r.Territory==territory && r.Kind=="Flight");
                if (flight?.Unlocked()==false)
                {
                    ImGui.TextWrapped(L.T("Flight is locked in the destination zone."));
                    if (flight.Quests.Length==0 && ImGui.SmallButton(L.T("View aether currents"))) currents();
                }
                if (stops.Result.Any(r=>r.Territory==territory && r.Kind=="Aetheryte" && r.Unlocked()==false))
                    ImGui.TextDisabled(L.T("This zone has unattuned aetherytes."));
            }
            var map=Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.Map.RowId ?? 0;
            if (map!=0)
            {
                if (ImGui.SmallButton(L.T("Show on map"))) DestinationTable.ShowOnMap(territory,map,new(point.X,point.Z));
                ImGui.SameLine();
            }
            using (ImRaii.Disabled(session.Travel.IsPathing || partial is {IsCompleted:false} || TravelTerritories.IsHousing(territory)))
                if (ImGui.SmallButton(L.T("Travel as close as possible"))) partial=session.Travel.ApproachPartialAsync(territory,point);
            ImGui.SameLine();
        }
        if (ImGui.SmallButton(L.T("View unlocks"))) unlocks();
        ImGui.Separator();
    }

    private static string Diagnose(MeshSnapshot mesh,Vector3 start,Vector3 end,AvoidanceArea[] areas)
    {
        var p=new Vector2(end.X,end.Z);
        if (areas.Any(a=>a.Ground && a.Penalty==0 && a.Intersects(p,p))) return "The destination is inside a ground exclusion. Check Settings → Tools.";
        if (!mesh.Locator.Nearest(end,new(2),3,out var goal,out _)) return "No walkable surface near this elevation. Check the floor in the map inspector.";
        var origin=mesh.Locator.Locate(start);
        if (origin==PolyRef.None) return "The current position is off the ground mesh.";
        var reach=PieceReach.Get(mesh.World);
        if (reach.PieceOf(origin)==reach.PieceOf(goal)) return "";
        return reach.CanReach(origin,goal,static (_,_)=>true,mesh.Lifetime)
            ? "These floors require a transfer on the ground. Check jump and transfer availability."
            : "No connection on the local ground mesh. Check flight or transport access.";
    }
}
