using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;

namespace MappingTheRealm.Navigation;

internal sealed partial class NavigationSession
{
    private void BindMeshEndpoints(IDalamudPluginInterface plugin)
    {
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        shutdown.Append(lifetime.Dispose);
        shutdown.Prepend(lifetime.Cancel);
        var endpoints = new ShutdownPlan();
        shutdown.Prepend(endpoints.Dispose);
        endpoints.PublishFunc(plugin.GetIpcProvider<uint, Task<bool>>("MappingTheRealm.BuildZone"),
            territory => BuildZoneAsync(territory, token));
        endpoints.PublishFunc(plugin.GetIpcProvider<bool>("MappingTheRealm.GetJumpsEnabled"),
            () => NavigationPreferences.Current.Ground.AllowJumps);
        endpoints.PublishFunc(plugin.GetIpcProvider<Task>("MappingTheRealm.BuildJumps"), () => BuildJumpsAsync(token));
    }

    private async Task<bool> BuildZoneAsync(uint territory, CancellationToken token)
    {
        var waitingForLive = false;
        while (true)
        {
            var pending = await Svc.Framework.RunOnTick<Task<bool>?>(() =>
            {
                token.ThrowIfCancellationRequested();
                if (!Svc.ClientState.IsLoggedIn || territory == 0 || !NavigationPreferences.Current.GroundMeshWanted(territory))
                    return Task.FromResult(false);
                if (territory == Svc.ClientState.TerritoryType)
                {
                    var flight = Territory.LoadState;
                    var ground = Ground.GenerationState;
                    if (flight == BuildState.Busy || ground == BuildState.Busy) return null;
                    return Task.FromResult(flight == BuildState.Ready && ground == BuildState.Ready && Territory.CurrentGround != null);
                }
                if (waitingForLive || EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(territory) is not { } row ||
                    ZoneCategories.RequiresLiveLayout(row.TerritoryIntendedUse.RowId) || row.Bg.ToString().Length == 0)
                    return Task.FromResult(false);
                return Ground.RequestPrebuild(territory);
            }, cancellationToken: token).WaitAsync(token);
            if (pending != null) return await pending.WaitAsync(token);
            waitingForLive = true;
            await Task.Delay(250, token);
        }
    }

    private async Task BuildJumpsAsync(CancellationToken token)
    {
        var pending = await Svc.Framework.RunOnTick<Task>(() =>
        {
            token.ThrowIfCancellationRequested();
            if (Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
                throw new InvalidOperationException("Wait for the territory to finish loading before rebuilding jumps.");
            return Generation.BuildJumps();
        }, cancellationToken: token).WaitAsync(token);
        await pending.WaitAsync(token);
    }
}
