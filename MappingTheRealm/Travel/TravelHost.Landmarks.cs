using System;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    private readonly Lazy<Task<Landmark[]>> landmarks = new(()=>Task.Run(()=>Landmark.Read(Svc.Data.GameData)));
    internal Task<Landmark[]> Landmarks => landmarks.Value;
    internal Task ApproachPartialAsync(uint territory, Vector3 position) =>
        RunRouteAsync(UiOwner,"Approach destination",TerritoryLabels.ForLog(territory),async (nav,token)=>
        {
            var result=await nav.PathToAllowPartialAsync(territory,position,token);
            if (!result.ReachedDestination)
                await Svc.Framework.RunOnFrameworkThread(()=>Svc.Chat.Print(Navigation.L.F($"[MTR] Stopped at a reachable position {result.Position}.")));
        });

    internal Task ApproachAsync(uint territory, Vector3 position, float radius, bool includeHeight = true) =>
        RunRouteAsync(UiOwner,"Approach",TerritoryLabels.ForLog(territory),
            (nav,token)=>nav.PathToAreaAsync(territory,position,radius,includeHeight,token));

    internal Task LandmarkAsync(uint territory, uint id, string? caller=null) =>
        RunRouteAsync(caller ?? UiOwner,"Travel to landmark", $"{TerritoryLabels.ForLog(territory)}, place {id}",async (nav,token)=>
        {
            var entry=(await Landmarks.WaitAsync(token)).FirstOrDefault(l=>l.Territory==territory && l.Id==id)
                ?? throw new ArgumentException("Unknown landmark.");
            if (entry.Areas.Length==0)
            {
                await nav.PathToAreaAsync(territory,entry.Target,10,false,token);
                return;
            }
            foreach (var box in entry.Areas.OrderBy(b=>Vector2.DistanceSquared(new(b.Center.X,b.Center.Z),new(entry.Target.X,entry.Target.Z))).Take(6))
            {
                try
                {
                    await nav.PathToAreaAsync(territory,box.Center,Math.Min(40,0.8f*Math.Min(box.Size.X,box.Size.Z)),false,token);
                    if (await Svc.Framework.RunOnFrameworkThread(()=>Svc.Objects.LocalPlayer is { } p && entry.Areas.Any(b=>b.Contains(p.Position))).WaitAsync(token)) return;
                }
                catch (RouteExecutor.AreaRouteNotFoundException) { }
            }
            throw new InvalidOperationException($"Could not reach a verified position inside {entry.Name}.");
        });
}
