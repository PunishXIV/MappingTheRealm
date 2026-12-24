using System;
using System.Linq;
using System.Numerics;
using System.Collections.Generic;
using System.Threading.Tasks;
using Dalamud.Plugin;

namespace MappingTheRealm.Navigation;

internal sealed partial class NavigationSession
{
    private readonly Lazy<Task<ExploreZone[]>> exploration = new(() => Task.Run(() => ExploreZone.Read(Svc.Data.GameData)));
    internal Task<ExploreZone[]> Exploration => exploration.Value;

    private void BindExploration(IDalamudPluginInterface plugin)
    {
        var endpoints = new ShutdownPlan();
        shutdown.Prepend(endpoints.Dispose);
        var places = plugin.GetIpcProvider<uint,Task<Dictionary<uint,string>>>("MappingTheRealm.GetLandmarks");
        var areas = plugin.GetIpcProvider<uint,uint,Task<(Vector3 Center,Vector3 Size,float Yaw,bool Cylinder)[]>>("MappingTheRealm.GetLandmarkAreas");
        var location = plugin.GetIpcProvider<uint,Vector3,Task<uint[]>>("MappingTheRealm.LandmarksAt");
        var visit = plugin.GetIpcProvider<uint,uint,Task>("MappingTheRealm.TravelToLandmark");
        endpoints.PublishFunc(places,async t=>(await Travel.Landmarks).Where(l=>l.Territory==t).ToDictionary(l=>l.Id,l=>l.Name));
        endpoints.PublishFunc(areas,async (t,id)=>(await Travel.Landmarks).Where(l=>l.Territory==t && l.Id==id)
            .SelectMany(l=>l.Areas).Select(b=>(b.Center,b.Size,b.Yaw,b.Cylinder)).ToArray());
        endpoints.PublishFunc(location,async (t,p)=>(await Travel.Landmarks).Where(l=>l.Territory==t && l.Areas.Any(b=>b.Contains(p))).Select(l=>l.Id).ToArray());
        endpoints.PublishFunc(visit,(t,id)=>Travel.LandmarkAsync(t,id,visit.GetContext()?.SourcePlugin?.InternalName ?? throw new InvalidOperationException("Unknown caller.")));
        endpoints.PublishFunc(plugin.GetIpcProvider<string[]>("MappingTheRealm.GetProfiles"),()=>Travel.ProfileNames.ToArray());
        var missing = plugin.GetIpcProvider<uint, Task<byte[]>>("MappingTheRealm.GetUndiscoveredRegions");
        var explore = plugin.GetIpcProvider<uint, byte, Task>("MappingTheRealm.ExploreRegion");
        endpoints.PublishFunc(missing, async territory =>
        {
            var zone = await Zone(territory);
            return await Svc.Framework.RunOnFrameworkThread(zone.Missing);
        });
        endpoints.PublishFunc(explore, (territory, id) =>
        {
            var caller = explore.GetContext()?.SourcePlugin?.InternalName ?? throw new InvalidOperationException("Unknown caller.");
            return Travel.ExploreAsync(Zone(territory), territory, id == 0 ? null : id, caller);
        });
        async Task<ExploreZone> Zone(uint territory) => (await Exploration).SingleOrDefault(z => z.Territory == territory)
            ?? throw new ArgumentException("No discoverable field map for this territory.");
    }
}
