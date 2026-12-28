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

    private static string Time(double ms) => ms < 0 ? "No sample" : $"{ms:F2} ms";

    internal void Draw()
    {
        var recorder = session.Recording;
        using (UiWidgets.BeginCard("Navigation recorder"))
        {
            var recording = NavigationRecording.Active != null;
            using (ImRaii.Disabled(recording || recorder.Saving))
                if (ImGui.Button("Start recording")) recorder.Start(session.Travel);
            ImGui.SameLine();
            using (ImRaii.Disabled(!recording))
                if (ImGui.Button("Stop and save ZIP")) recorder.Stop();
            ImGui.SameLine();
            ImGui.TextUnformatted(recorder.Status);
            ImGui.TextWrapped("Records movement, routes, IPC requests and collision changes across zones. Review the ZIP before sharing.");
            if (recorder.SavedPath is { } path)
            {
                ImGui.TextWrapped(path);
                if (ImGui.SmallButton("Copy ZIP path")) ImGui.SetClipboardText(path);
            }
        }

        var nav = session.Territory;
        var work = nav.Work;
        var travel = session.Travel;
        var movement = session.Movement;
        var follower = session.Follower;
        var route = follower.Cursor;
        var state = travel.Stopping ? "Cancelling" : route.Count > 0 ? "Following route" :
            movement.TaskInProgress ? "Planning movement" : travel.IsPathing ? "World travel" :
            work.Running > 0 ? "Searching" : "Idle";
        ImGui.TextUnformatted($"{state}    T{Svc.ClientState.TerritoryType}");
        UiWidgets.SwitchLabel("Allow movement", ref follower.MovementAllowed);
        if (route.Count > 0)
        {
            var mode = route.Diving ? "Diving" : route.Flat ? "Ground" : "Flight";
            ImGui.TextUnformatted($"{mode}    Waypoint {route.Index + 1} / {route.Source.Count}    {route[0].Type}");
            if (Svc.Objects.LocalPlayer is { } player)
                ImGui.TextUnformatted($"Remaining along waypoints    {Remaining(route, player.Position):F1} m");
            ImGui.TextDisabled($"Next point    {route[0].Position:F2}");
            if (route.RebuildPending) ImGui.TextUnformatted("Waiting for updated tiles");
        }
        ImGui.TextUnformatted($"Jump or drop    {follower.TransferStatus}");
        ImGui.TextWrapped(follower.RecoveryStatus);
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted("Pathfinding");
        ImGui.TextUnformatted($"Running {work.Running}    Queued {work.Waiting}    Movement request pending");
        ImGui.SameLine();
        DestinationTable.StatusIcon(movement.TaskInProgress, inline: true);
        ImGui.TextUnformatted($"Last search    {Time(work.LastMilliseconds)}    Last point jump    {Time(nav.LastJumpMilliseconds)}");
        ImGui.TextDisabled("Search time includes planning and previews, excluding queue wait.");
        if (movement.LastEvent != null) ImGui.TextWrapped($"Last movement event    {movement.LastEvent}");
        if (movement.LastFailure != null) ImGui.TextWrapped($"Last movement failure    {movement.LastFailure}");
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.TextUnformatted("World travel");
        if (travel.IsPathing)
        {
            var steps = travel.UiRouteSteps;
            int current = travel.UiRouteStepIndex;
            ImGui.TextUnformatted($"Caller    {travel.RouteOwner ?? "Travel page"}");
            if (current >= 0 && current < steps.Length)
                ImGui.TextUnformatted($"Step {current + 1} / {steps.Length}    {steps[current].Mode}");
            if (travel.UiCurrentCommand is { } command)
                ImGui.TextWrapped($"{command.ActionLabel}    T{command.TargetTerritoryId}");
        }
        else ImGui.TextDisabled("No active travel request");
        if (travel.LastRouteFailure != null) ImGui.TextWrapped($"Last travel failure    {travel.LastRouteFailure}");
    }
}
