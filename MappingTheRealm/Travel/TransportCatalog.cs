using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using MappingTheRealm.WorldTravel;

namespace MappingTheRealm;

internal sealed record TransportStop(string Kind, string Name, string Zone, uint Territory, Vector3? Position,
    uint Id, uint[] Quests, bool All = true, uint Level = 0, bool TargetOnly = false)
{
    internal unsafe bool? Unlocked()
    {
        var state = UIState.Instance();
        var player = PlayerState.Instance();
        if (Svc.Objects.LocalPlayer == null || state == null || player == null) return null;
        switch (Kind)
        {
            case "Flight": return Quests.Length > 0 ? QuestManager.IsQuestComplete(Quests[0]) : player->IsAetherCurrentZoneComplete(Id);
            case "Porter": return state->IsChocoboTaxiStandUnlocked(Id);
            case "Passage":
                return Svc.Objects.LocalPlayer.Level >= Level && (All ? Quests.All(q => QuestManager.IsQuestComplete(q))
                    : Quests.Any(q => QuestManager.IsQuestComplete(q)));
            default:
                if (Id >= state->UnlockedAetherytesBitArray.BitCount) return null;
                if (state->IsAetheryteUnlocked(Id)) return true;
                return TargetOnly ? Quests.Length > 0 ? QuestManager.IsQuestComplete(Quests[0]) : null : false;
        }
    }

    internal static TransportStop[] Read(MappingNavigator nav)
    {
        var result = new List<TransportStop>();
        var territories = nav.GetTerritories();
        string Zone(uint id) => territories.GetValueOrDefault(id)?.PlaceName ?? $"T{id}";
        foreach (var a in nav.GetAetherytes().Values)
            if (!a.IsHousingAethernet && a.Location.TerritoryId != 0)
                result.Add(new(a.IsAetheryte ? "Aetheryte" : "Shard", a.Name, Zone(a.Location.TerritoryId),
                    a.Location.TerritoryId, nav.GetAetheryteApproach(a.Id)?.Position ?? a.Location.Position3D,
                    a.Id, a.RequiredQuest > 0 ? [a.RequiredQuest] : [], TargetOnly: a.TargetOnly));
        foreach (var porter in nav.GetChocoboPorters().Values.Where(p => p.StandId != 0))
            foreach (var loc in porter.Location)
                result.Add(new("Porter", porter.Name, Zone(loc.TerritoryId), loc.TerritoryId, loc.Position3D, porter.StandId, []));
        foreach (var t in territories.Values)
            if (t.Mountable && t.AetherCurrentCompFlgSetRowId != 0)
                result.Add(new("Flight", t.PlaceName, t.PlaceName, t.Id, null, t.AetherCurrentCompFlgSetRowId, t.ExVersionRowId == 0 ? [66060u] : []));
        foreach (var (w, instance, quests) in nav.GetPermanentPassages())
        {
            var loc = instance.Location;
            result.Add(new("Passage", string.IsNullOrWhiteSpace(w.Name) ? $"Passage {w.Id}" : w.Name,
                Zone(loc.TerritoryId), loc.TerritoryId, loc.Position3D, w.Id, quests, w.CompleteParam == 1, w.MinLevelRequirement));
        }
        return result.Distinct().OrderBy(r => r.Zone).ThenBy(r => r.Kind).ThenBy(r => r.Name).ToArray();
    }
}

internal sealed partial class TravelHost
{
    private Task<TransportStop[]>? transport;
    internal Task<TransportStop[]> Transport => transport is null or { IsFaulted: true } or { IsCanceled: true }
        ? transport = WithNavigatorAsync(UiOwner, (nav, ct) => Task.Run(() => TransportStop.Read(nav.TravelData), ct),
            lifetime.Token, needsNavmesh: false) : transport;
}
