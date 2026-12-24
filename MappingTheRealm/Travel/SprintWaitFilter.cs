using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm;

internal static class SprintWaitFilter
{
    private static readonly AsyncLocal<StrongBox<bool>?> Skipped = new();

    internal static bool Skip() => Skipped.Value is { } skipped && (skipped.Value = true);

    internal static async Task<bool> PlanAsync(FlightRouteChecks? checks, Func<Task<bool>> plan)
    {
        var alternatives = checks?.GroundAlternatives.ToArray() ?? [];
        var skipped = new StrongBox<bool>();
        Skipped.Value = skipped;
        if (await plan().ConfigureAwait(false)) return true;
        Skipped.Value = null;
        if (!skipped.Value) return false;
        checks?.GroundAlternatives.Clear();
        foreach (var (leg, length) in alternatives) checks!.GroundAlternatives.Add(leg, length);
        return await plan().ConfigureAwait(false);
    }
}
