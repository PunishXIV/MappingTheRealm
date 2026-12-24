using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private uint prefetchedTerritory;
    private CancellationTokenSource? prefetch;

    private void PrefetchNextZone()
    {
        if (localNavigation.Ground is not { } ground) return;
        uint current = Svc.ClientState.TerritoryType;
        for (int i = CurrentRouteStepIndex; i < CurrentRouteSteps.Length; i++)
        {
            uint next = CurrentRouteSteps[i].ToTerritoryId;
            if (next == current || next == 0) continue;
            if (next == prefetchedTerritory) return;
            CancelPrefetch();
            prefetchedTerritory = next;
            prefetch = CancellationTokenSource.CreateLinkedTokenSource(routeFlightToken, queryLifetime.Token);
            var token = prefetch.Token;
            _ = Task.Run(() => ground.PrefetchZoneAsync(next, token), token);
            return;
        }
        CancelPrefetch();
    }

    private void CancelPrefetch()
    {
        prefetch?.Cancel();
        prefetch?.Dispose();
        prefetch = null;
        prefetchedTerritory = 0;
    }
}
