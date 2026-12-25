using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private const uint VesperTicket = 30362;

    internal async Task TravelToVesperBayAsync(CancellationToken token)
    {
        if (movementConfiguration.StayInZone)
            throw new RouteFailure("ZoneChange", "A Vesper Bay ticket requires a zone transition.");
        var start = await Svc.Framework.RunOnFrameworkThread(() => Svc.ClientState.TerritoryType).WaitAsync(token);
        var readySince = DateTime.UtcNow;
        var count = 0;
        RecordRouteActivity("Preparing Vesper Bay ticket");
        while (count == 0)
        {
            count = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested();
                if (Svc.ClientState.TerritoryType != start)
                    throw new InvalidOperationException("The territory changed before ticket use.");
                if (Svc.Condition[ConditionFlag.InCombat])
                {
                    readySince = DateTime.UtcNow;
                    return 0;
                }
                if (DateTime.UtcNow - readySince > TimeSpan.FromSeconds(15))
                    throw new RouteFailure("Unavailable", "The Vesper Bay ticket could not be used.");
                if (!IsReadyForMovement(requireNavmesh: false) || !AddonHelper.IsScreenReady() || TravelPlayer.IsMoving)
                    return 0;
                return UseVesperTicket();
            }).WaitAsync(token).ConfigureAwait(false);
            if (count == 0) await Task.Delay(200, token).ConfigureAwait(false);
        }

        RecordRouteActivity("Waiting for Vesper Bay arrival");
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            if (await Svc.Framework.RunOnFrameworkThread(() =>
                Svc.ClientState.TerritoryType == 140 && AddonHelper.IsScreenAndPlayerReady() &&
                Svc.Objects.LocalPlayer is { IsCasting: false } player &&
                TeleportTiming.VesperTicketArrival(player.Position, count, VesperTicketCount())).WaitAsync(token).ConfigureAwait(false)) return;
            await Task.Delay(200, token).ConfigureAwait(false);
        }
        throw new RouteFailure("Timeout", "Could not confirm arrival in Vesper Bay after ticket use.");
    }

    private static unsafe int VesperTicketCount()
    {
        var inventory = InventoryManager.Instance();
        return inventory == null ? throw new InvalidOperationException("Inventory unavailable.") :
            inventory->GetInventoryItemCount(VesperTicket);
    }

    private static unsafe int UseVesperTicket()
    {
        var count = VesperTicketCount();
        if (count == 0) throw new RouteFailure("NoTicket", "No Vesper Bay aetheryte ticket is available.");
        var actions = ActionManager.Instance();
        if (actions == null || actions->GetActionStatus(ActionType.Item, VesperTicket) != 0) return 0;
        _ = actions->UseAction(ActionType.Item, VesperTicket, extraParam: 65535);
        return count;
    }
}
