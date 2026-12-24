using System;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin;

namespace MappingTheRealm.Navigation;

internal sealed partial class NavigationSession
{
    private void BindJumpEndpoints(IDalamudPluginInterface plugin)
    {
        var lifetime = new CancellationTokenSource();
        var token = lifetime.Token;
        shutdown.Append(lifetime.Dispose);
        shutdown.Prepend(lifetime.Cancel);
        var endpoints = new ShutdownPlan();
        shutdown.Prepend(endpoints.Dispose);
        endpoints.PublishFunc(plugin.GetIpcProvider<bool>("MappingTheRealm.GetJumpsEnabled"),
            () => NavigationPreferences.Current.Ground.AllowJumps);
        endpoints.PublishFunc(plugin.GetIpcProvider<Task>("MappingTheRealm.BuildJumps"), () => BuildJumpsAsync(token));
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
