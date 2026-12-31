using Dalamud.Game.Gui.Dtr;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Diagnostics;

namespace MappingTheRealm.Navigation;

internal sealed partial class StatusHud
{
    private IDtrBarEntry? dtr;
    private string? dtrText, dtrTooltip;
    private int movementFailures, buildFailures;
    private long failedAt;

    internal void RemoveDtr()
    {
        if (dtr == null) return;
        dtr.OnClick = null;
        dtr.Remove();
        dtr = null;
        dtrText = dtrTooltip = null;
        failedAt = 0;
    }

    private void UpdateDtr()
    {
        if (dtr == null)
        {
            dtr = Svc.DtrBar.Get("MappingTheRealm");
            dtr.OnClick = OnDtrClick;
            movementFailures = session.Movement.FailureCount;
            buildFailures = session.Ground.PrebuildFailures;
        }
        var tooltip = L.T("Dtr.Tooltip");
        if (tooltip != dtrTooltip) dtr.Tooltip = dtrTooltip = tooltip;
        var text = DtrText();
        if (text != dtrText) dtr.Text = dtrText = text;
    }

    private void OnDtrClick(DtrInteractionEvent e)
    {
        if (e.ScrollDirection != MouseScrollDirection.None) return;
        if (e.ClickType == MouseClickType.Right) openMain();
        else if (e.ClickType == MouseClickType.Left)
        {
            stop();
            activity.Dismiss();
            failedAt = 0;
        }
    }

    private string DtrText()
    {
        var nav = session.Territory;
        var ground = session.Ground;
        var flightState = nav.LoadState;
        var groundState = ground.GenerationState;
        if (movementFailures != session.Movement.FailureCount || buildFailures != ground.PrebuildFailures)
        {
            movementFailures = session.Movement.FailureCount;
            buildFailures = ground.PrebuildFailures;
            failedAt = Stopwatch.GetTimestamp();
        }
        if (flightState == BuildState.Failed || groundState == BuildState.Failed)
            return L.T("MTR: Error");

        var prefs = NavigationPreferences.Current;
        if (flightState == BuildState.Busy || groundState == BuildState.Busy || ground.PreparingGround || nav.RefreshingLayout)
        {
            var flight = flightState == BuildState.Ready ? 1 : nav.LoadTaskProgress;
            var tiles = session.Generation is { Active: RebuildScope.All, IsFlightStage: true } ? null : ground.Progress;
            return Percent(flight, tiles, prefs.GroundMeshWanted(Svc.ClientState.TerritoryType), Svc.ClientState.TerritoryType);
        }

        if (session.Movement.TaskInProgress || nav.PathfindInProgress ||
            session.Travel.IsPathing && session.Travel.UiCurrentCommand == null && session.Follower.Waypoints.Count == 0)
            return L.T("MTR: Planning");
        if (activity.Running || session.Guide.Path.Count > 0)
        {
            failedAt = 0;
            return L.T("MTR: Navigating");
        }
        if (activity.Outcome == NavigationActivity.Result.Failed ||
            failedAt != 0 && Stopwatch.GetElapsedTime(failedAt).TotalSeconds < 10)
            return L.T("MTR: Error");

        if (ground.BackgroundTerritory is { } background)
        {
            var tiles = ground.BackgroundProgress;
            var flight = tiles != null ? 1 : ground.BackgroundPhase switch
            {
                "Reading layout" => 0,
                "Flight" => ground.BackgroundFlightProgress,
                _ => 1
            };
            return Percent(flight, tiles, true, background, ground.BatchProcessed, ground.QueuedZones);
        }
        if (ground.QueuedZones > 0)
            return $"MTR: {MeshActivity.BuildPercent(0, ground.BatchProcessed, ground.QueuedZones - 1)}%";
        return L.T("MTR: Idle");

        string Percent(float flight, MeshProgress? tiles, bool includeGround, uint territory, int completed = 0, int queued = 0)
        {
            var progress = MeshActivity.ZoneProgress(flight, tiles?.Meshed ?? 0, tiles?.TransferFraction ?? 0, tiles?.Total ?? 0,
                includeGround, ground.JumpsWanted(territory));
            return $"MTR: {MeshActivity.BuildPercent(progress, completed, queued)}%";
        }
    }
}
