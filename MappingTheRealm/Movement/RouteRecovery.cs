using MappingTheRealm.Navigation.Terrain;
using System;
using System.Collections.Generic;

namespace MappingTheRealm.Navigation.Movement;

internal sealed class RouteRecovery(TerritoryNavigation territory)
{
    private readonly Dictionary<(int Tile, int Index), FailedTransfer> recent = [];
    private readonly Dictionary<(int Tile, int Index), int> attempts = [];
    private MeshSnapshot? snapshot;
    private string key = "";
    private int falls, wrongLevel, rescues;
    private bool openGates;
    internal string Status => $"{(Retrying ? "Replanning" : "Monitoring")}    Falls {falls}    Wrong level {wrongLevel}    Rescues {rescues}    Failed transfers {recent.Count}";
    internal bool Retrying { get; private set; }
    private TransferOutcome? pendingFailure;

    internal void ChangeMap()
    {
        recent.Clear();
        attempts.Clear();
        snapshot = null;
        key = "";
    }

    internal void Begin(bool ignoreGates)
    {
        openGates = ignoreGates;
        recent.Clear();
        attempts.Clear();
        rescues = 0;
        Retrying = false;
        pendingFailure = null;
    }

    internal void Preserve() => Retrying = true;

    internal void Accept(bool empty)
    {
        if (!Retrying)
        {
            falls = wrongLevel = 0;
            attempts.Clear();
        }
        if (empty && pendingFailure is { } reason)
            Svc.Log.Error(reason == TransferOutcome.OffLevel ? "off the route" : "jump failed");
        Retrying = false;
        pendingFailure = null;
    }

    internal bool Retry(RouteCursor route, TransferOutcome outcome, GroundTransfer? failed, bool allowed)
    {
        if (failed is { Tile: >= 0 })
        {
            Refresh();
            var id = (failed.Tile, failed.Index);
            attempts.TryGetValue(id, out var count);
            System.Diagnostics.Debug.Assert(count < 3, "Transfer attempted more than three times in one move");
            attempts[id] = count + 1;
            if (route.Source is GroundRoute ground && snapshot != null && ReferenceEquals(snapshot, ground.Snapshot))
                recent[id] = new(failed.Tile, failed.Index, failed.Kind, failed.Plan.Kind, route[0].Position, outcome, DateTime.UtcNow);
        }
        var rescue = (failed ?? route[0].Transfer)?.Tile == -1;
        if (rescue) ++rescues;
        var retry = failed != null || (outcome == TransferOutcome.FellBack
            ? falls++ < 2 : outcome == TransferOutcome.OffLevel && wrongLevel++ < 1);
        if (rescue && rescues >= 3)
        {
            Svc.Log.Error("rescue failed 3 times");
            return false;
        }
        if (!allowed || !retry)
        {
            Svc.Log.Error(outcome == TransferOutcome.OffLevel ? "off the route"
                : failed?.Plan.Sprint == true ? "jump failed: Sprint plan is not executable" : "jump failed");
            return false;
        }
        Retrying = true;
        pendingFailure = failed == null ? null : outcome;
        return true;
    }

    private void Refresh()
    {
        var current = openGates ? territory.Ground?.OpenGateSnapshot(territory.CurrentKey) : territory.Ground?.WalkSnapshot(territory.CurrentKey);
        if (key == territory.CurrentKey && ReferenceEquals(snapshot, current)) return;
        ChangeMap();
        snapshot = current;
        key = territory.CurrentKey;
    }

    internal (MeshSnapshot? Snapshot, FailedTransfer[] Transfers, FailedTransfer[] Exhausted, bool RetryFailedTransfer) Exclusions()
    {
        Refresh();
        List<FailedTransfer> excluded = new(recent.Count);
        List<FailedTransfer> exhausted = [];
        var now = DateTime.UtcNow;
        foreach (var (id, failure) in recent)
        {
            var limited = attempts.TryGetValue(id, out var count) && failure.Exhausted(count);
            if (limited || now - failure.FailedAt < TimeSpan.FromMinutes(10)) excluded.Add(failure);
            if (limited) exhausted.Add(failure);
        }
        return (snapshot, excluded.ToArray(), exhausted.ToArray(), true);
    }
}
