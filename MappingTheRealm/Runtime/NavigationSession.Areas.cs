using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Plugin;

namespace MappingTheRealm.Navigation;

internal sealed partial class NavigationSession
{
    private readonly Dictionary<string,(string Owner,AvoidanceArea Area)> zones = [];
    private uint zoneTerritory;
    internal IEnumerable<AvoidanceArea> Areas => Travel.Shared.Avoidance.Concat(zones.Values.Select(z=>z.Area));

    private void RefreshAreas()
    {
        zoneTerritory = Svc.ClientState.TerritoryType;
        Territory.Restrictions = Areas.Where(a=>a.Territory==zoneTerritory).ToArray();
        if (Follower.Waypoints.Count>0 && Svc.Objects.LocalPlayer is { } p &&
            Territory.Blocked(p.Position,Follower.Waypoints,!Follower.Cursor.Planar))
        {
            Stop();
            Svc.Chat.Print(L.T("[MTR] Navigation stopped because the route crosses a new exclusion."));
        }
    }

    internal string AddArea(string owner,uint t,Vector2[] points,float radius,bool ground,bool flight,float cost,bool save=false)
    {
        var id=Guid.NewGuid().ToString("N");
        var area=AvoidanceArea.Create(id,t,points,radius,ground,flight,cost);
        if (save)
        {
            Travel.Shared.Avoidance.Add(area);
            Svc.PluginInterface.SavePluginConfig(Travel.Shared);
        }
        else zones.Add(id,(owner,area));
        RefreshAreas();
        return id;
    }

    internal bool RemoveArea(string id,string owner="")
    {
        if (zones.TryGetValue(id,out var item) && item.Owner==owner) zones.Remove(id);
        else if (owner=="" && Travel.Shared.Avoidance.RemoveAll(a=>a.Id==id)>0)
            Svc.PluginInterface.SavePluginConfig(Travel.Shared);
        else return false;
        RefreshAreas();
        return true;
    }

    internal bool IsOwnedArea(string id) => !zones.TryGetValue(id,out var item) || item.Owner=="";

    private void BindAreas(IDalamudPluginInterface plugin)
    {
        var endpoints=new ShutdownPlan();
        shutdown.Prepend(endpoints.Dispose);
        var add=plugin.GetIpcProvider<uint,Vector2[],float,byte,float,System.Threading.Tasks.Task<string>>("MappingTheRealm.AddAvoidanceArea");
        var remove=plugin.GetIpcProvider<string,System.Threading.Tasks.Task<bool>>("MappingTheRealm.RemoveAvoidanceArea");
        endpoints.PublishFunc(add,(t,points,radius,modes,cost)=>
        {
            var owner=add.GetContext()?.SourcePlugin?.InternalName ?? throw new InvalidOperationException("Unknown caller.");
            return Svc.Framework.RunOnFrameworkThread(()=>AddArea(owner,t,points,radius,(modes&1)!=0,(modes&2)!=0,cost));
        });
        endpoints.PublishFunc(remove,id=>
        {
            var owner=remove.GetContext()?.SourcePlugin?.InternalName ?? throw new InvalidOperationException("Unknown caller.");
            return Svc.Framework.RunOnFrameworkThread(()=>RemoveArea(id,owner));
        });
    }
}
