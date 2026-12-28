using MappingTheRealm.Ground;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Collections.Generic;

namespace MappingTheRealm.Navigation;

internal readonly record struct TransferRetry(HashSet<(int Tile, int Index)>? Excluded,
    HashSet<(int Tile, int Index)>? FromRest)
{
    internal static TransferRetry ForSnapshot(MeshSnapshot? current, MeshSnapshot? previous,
        FailedTransfer[]? excluded, FailedTransfer[]? failedForRest, Action<string> log)
    {
        if (current is null || !ReferenceEquals(current, previous))
            return default;

        HashSet<(int, int)>? blocked = null;
        HashSet<(int, int)>? stationary = null;
        if (excluded is { Length: > 0 })
        {
            blocked = new(excluded.Length);
            foreach (var failed in excluded)
            {
                blocked.Add((failed.Tile, failed.Index));
                log($"Excluding transfer on replan: tile {failed.Tile}, index {failed.Index}, kind {failed.Kind}, takeoff {failed.Takeoff}, reason {failed.Reason}");
            }
        }

        foreach (var failed in failedForRest.AsSpan())
        {
            var key = (failed.Tile, failed.Index);
            if (failed.Kind == TransferKind.SprintJump)
                (blocked ??= new()).Add(key);
            else if (failed.PlanKind is TransferKind.Jump or TransferKind.WalkJump ||
                failed is { Kind: TransferKind.StandingJump, PlanKind: TransferKind.StandingJump, Reason: TransferOutcome.FellBack })
                (stationary ??= new()).Add(key);
        }
        return new(blocked, stationary);
    }
}
