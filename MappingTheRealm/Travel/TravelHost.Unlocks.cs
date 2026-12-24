using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using MappingTheRealm.Navigation;
using Unlock = (byte Kind, uint DataId, uint UnlockId, System.Numerics.Vector3 Position, bool Unlocked, bool Available);

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    private void BindUnlockEndpoint(IDalamudPluginInterface plugin)
    {
        var data = Svc.Data.GameData;
        var currents = Task.Run(() => DiscoveryCatalog.Read(data, DiscoveryKind.AetherCurrent)
            .SelectMany(zone => zone.Destinations).ToLookup(current => current.Territory), lifetime.Token);
        shutdown.PublishFunc(plugin.GetIpcProvider<uint, Unlock[]>("MappingTheRealm.GetUnlocks"),
            territoryId => GetUnlocks(territoryId, currents));
    }

    private unsafe Unlock[] GetUnlocks(uint territoryId, Task<ILookup<uint, DiscoveryDestination>> currents)
    {
        if (!Svc.Framework.IsInFrameworkUpdateThread)
            throw new InvalidOperationException("GetUnlocks must be called on the framework thread.");
        if (territoryId == 0 || disposed || navigator is not { IsCompletedSuccessfully: true } ready ||
            !Svc.ClientState.IsLoggedIn || Svc.Objects.LocalPlayer == null ||
            Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
            return [];

        var fieldCurrents = currents.GetAwaiter().GetResult()[territoryId];
        var ui = UIState.Instance();
        var player = PlayerState.Instance();
        if (ui == null || player == null)
            return [];

        var travel = ready.Result.TravelData;
        var result = new List<Unlock>();
        foreach (var crystal in travel.GetAetherytes().Values)
        {
            if (crystal.Location.TerritoryId != territoryId || crystal.TargetOnly || crystal.IsHousingAethernet ||
                crystal.Id >= ui->UnlockedAetherytesBitArray.BitCount)
                continue;

            var unlocked = ui->IsAetheryteUnlocked(crystal.Id);
            var available = !unlocked && (crystal.RequiredQuest == 0 || QuestManager.IsQuestComplete(crystal.RequiredQuest));
            result.Add((crystal.IsAetheryte ? (byte)0 : (byte)1, crystal.Id, crystal.Id,
                crystal.Location.Position3D, unlocked, available));
        }

        foreach (var current in fieldCurrents)
        {
            var unlocked = player->IsAetherCurrentUnlocked(current.Id);
            result.Add((2, current.ObjectId, current.Id, current.Position, unlocked, !unlocked));
        }

        foreach (var porter in travel.GetChocoboPorters().Values.Where(porter => porter.StandId != 0))
            foreach (var location in porter.Location.Where(location => location.TerritoryId == territoryId))
            {
                var unlocked = ui->IsChocoboTaxiStandUnlocked(porter.StandId);
                result.Add((3, porter.Id, porter.StandId, location.Position3D, unlocked, !unlocked));
            }

        Debug.Assert(result.All(entry => entry.DataId != 0 && entry.UnlockId != 0 &&
            float.IsFinite(entry.Position.X) && float.IsFinite(entry.Position.Y) && float.IsFinite(entry.Position.Z) &&
            !(entry.Unlocked && entry.Available)));
        return result.Distinct().ToArray();
    }
}
