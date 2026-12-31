using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Navigation.Movement;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal sealed class RuntimeDiagnostics(NavigationSession session)
{
    private WeakReference<RouteCursor>? previous;
    private int index;
    private float tail;
    private long refreshed;

    private float Remaining(RouteCursor route, Vector3 position)
    {
        if (previous == null || !previous.TryGetTarget(out var old) || old != route || index != route.Index ||
            System.Diagnostics.Stopwatch.GetElapsedTime(refreshed).TotalSeconds >= 1)
        {
            if (previous == null) previous = new(route);
            else previous.SetTarget(route);
            index = route.Index;
            refreshed = System.Diagnostics.Stopwatch.GetTimestamp();
            tail = 0;
            for (int i = 1; i < route.Count; i++)
                tail += Vector3.Distance(route[i - 1].Position, route[i].Position);
        }
        return tail + Vector3.Distance(position, route[0].Position);
    }

    private static string Time(double ms) => ms < 0 ? L.T("No sample") : $"{ms:F2} ms";

    internal void Draw()
    {
        var recorder = session.Recording;
        using (UiWidgets.BeginCard(L.T("Navigation recorder")))
        {
            var recording = NavigationRecording.Active != null;
            using (ImRaii.Disabled(recording || recorder.Saving))
                if (ImGui.Button(L.T("Start recording"))) recorder.Start(session.Travel);
            ImGui.SameLine();
            using (ImRaii.Disabled(!recording))
                if (ImGui.Button(L.T("Stop and save ZIP"))) recorder.Stop();
            ImGui.SameLine();
            ImGui.TextUnformatted(L.Message(recorder.Status));
            ImGui.TextWrapped(L.T("Records movement, routes, IPC requests and collision changes across zones. Review the ZIP before sharing."));
            if (recorder.SavedPath is { } path)
            {
                ImGui.TextWrapped(path);
                if (ImGui.SmallButton(L.T("Copy ZIP path"))) ImGui.SetClipboardText(path);
            }
        }

        var nav = session.Territory;
        var work = nav.Work;
        var travel = session.Travel;
        var movement = session.Movement;
        var follower = session.Follower;
        var route = follower.Cursor;
        var state = travel.Stopping ? L.T("Cancelling") : route.Count > 0 ? L.T("Following route") :
            movement.TaskInProgress ? L.T("Planning movement") : travel.IsPathing ? L.T("World travel") :
            work.Running > 0 ? L.T("Searching") : L.T("Idle");
        ImGui.TextUnformatted($"{state}    T{Svc.ClientState.TerritoryType}");
        UiWidgets.SwitchLabel(L.T("Allow movement"), ref follower.MovementAllowed);
        if (route.Count > 0)
        {
            var mode = route.Diving ? L.T("Diving") : route.Flat ? L.T("Ground") : L.T("Flight");
            ImGui.TextUnformatted(L.F($"{mode}    Waypoint {route.Index + 1} / {route.Source.Count}    {route[0].Type}"));
            if (Svc.Objects.LocalPlayer is { } player)
                ImGui.TextUnformatted(L.F($"Remaining along waypoints    {Remaining(route, player.Position):F1} m"));
            ImGui.TextDisabled(L.F($"Next point    {route[0].Position:F2}"));
            if (route.RebuildPending) ImGui.TextUnformatted(L.T("Waiting for updated tiles"));
        }
        ImGui.TextUnformatted(L.F($"Jump or drop    {L.T(follower.TransferStatus)}"));
        ImGui.TextWrapped(follower.RecoveryStatus);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted(L.T("Pathfinding"));
        ImGui.TextUnformatted(L.F($"Running {work.Running}    Queued {work.Waiting}    Movement request pending"));
        ImGui.SameLine();
        DestinationTable.StatusIcon(movement.TaskInProgress, inline: true);
        ImGui.TextUnformatted(L.F($"Last search    {Time(work.LastMilliseconds)}    Last point jump    {Time(nav.LastJumpMilliseconds)}"));
        ImGui.TextDisabled(L.T("Search time includes planning and previews, excluding queue wait."));
        if (movement.LastEvent != null) ImGui.TextWrapped(L.F($"Last movement event    {L.Message(movement.LastEvent)}"));
        if (movement.LastFailure != null) ImGui.TextWrapped(L.F($"Last movement failure    {L.Message(movement.LastFailure)}"));
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted(L.T("World travel"));
        if (travel.IsPathing)
        {
            var steps = travel.UiRouteSteps;
            int current = travel.UiRouteStepIndex;
            ImGui.TextUnformatted(L.F($"Caller    {travel.RouteOwner ?? L.T("Travel page")}"));
            if (current >= 0 && current < steps.Length)
                ImGui.TextUnformatted(L.F($"Step {current + 1} / {steps.Length}    {WorldTravelUI.StepViaLabel(steps[current])}"));
            if (travel.UiCurrentCommand is { } command)
                ImGui.TextWrapped($"{L.T(command.ActionLabel)}    T{command.TargetTerritoryId}");
        }
        else ImGui.TextDisabled(L.T("No active travel request"));
        if (travel.LastRouteFailure != null) ImGui.TextWrapped(L.F($"Last travel failure    {L.Message(travel.LastRouteFailure)}"));
    }
}
