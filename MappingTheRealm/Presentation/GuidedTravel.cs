using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Game.ClientState.Conditions;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using Aetheryte = Lumina.Excel.Sheets.Aetheryte;

namespace MappingTheRealm.Navigation;

internal sealed record GuideDestination(uint Territory, uint Map, Vector3 Position, float Radius);

internal sealed class GuidedTravel(NavigationSession session) : IDisposable
{
    private GuideDestination? destination;
    private string status = "";
    private CoreTravelStep[] steps = [];
    private int stepIndex;
    private Vector3 origin;
    private uint territory;
    private ulong character;
    private long plannedAt;
    private long arrivedAt;
    private bool crossedZone;
    private CancellationTokenSource? work;
    private Task<CoreTravelStep[]>? plan;
    private Task<List<Waypoint>>? waypoints;
    private Vector3 waypointStart;
    private Vector3? marker;
    internal IReadOnlyList<Waypoint> Path { get; private set; } = [];
    internal int FirstWaypoint { get; private set; }
    internal IReadOnlyList<CoreTravelStep> Steps => !crossedZone && work != null && stepIndex < steps.Length ? steps : [];
    internal int StepIndex => stepIndex;
    internal long StartedAt { get; private set; }

    internal void Start(GuideDestination target)
    {
        Stop();
        StartedAt = Stopwatch.GetTimestamp();
        destination = target;
        character = Svc.PlayerState.ContentId;
        status = L.T("Planning directions…");
    }

    internal void Draw()
    {
        if (destination == null) return;
        if (!Svc.ClientState.IsLoggedIn || Svc.PlayerState.ContentId != character)
        {
            Stop();
            return;
        }
        Update();
        if (crossedZone) return;
        if (arrivedAt != 0 && Stopwatch.GetElapsedTime(arrivedAt).TotalSeconds >= 3)
        {
            Stop();
            return;
        }

        var accent = ImGui.GetColorU32(WorldTravelTheme.Accent);
        var text = status;
        if (marker is { } waypoint && Svc.Objects.LocalPlayer is { } player)
            text += $"    {Vector3.Distance(player.Position, waypoint):F0} y";
        DrawInstruction(text, accent);

        if (Path.Count == 0 && marker is { } next && Svc.GameGui.WorldToScreen(next + Vector3.UnitY * 0.6f, out var screen))
        {
            var draw = ImGui.GetBackgroundDrawList(ImGuiHelpers.MainViewport);
            draw.AddTriangleFilled(screen + new Vector2(-7, -13), screen + new Vector2(7, -13), screen, accent);
            draw.AddCircleFilled(screen + new Vector2(0, -19), 3f, accent);
        }
    }

    private void DrawInstruction(string text, uint accent)
    {
        var viewport = ImGuiHelpers.MainViewport;
        var unit = ImGui.GetFontSize();
        var padding = new Vector2(unit * 0.85f, unit * 0.45f);
        var size = Vector2.Round(ImGui.CalcTextSize(text) + 2 * padding);
        var initial = new Vector2((viewport.Size.X - size.X) * 0.5f, viewport.Size.Y * 0.12f);
        ImGui.SetNextWindowPos(viewport.Pos + initial, ImGuiCond.FirstUseEver);
        ImGui.SetNextWindowSize(size, ImGuiCond.Always);
        using var zeroPadding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        using var minSize = ImRaii.PushStyle(ImGuiStyleVar.WindowMinSize, Vector2.Zero);
        var visible = ImGui.Begin("##MtrGuideInstruction", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoBackground |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoDocking);
        try
        {
            if (!visible) return;
            ImGui.InvisibleButton("##instruction", size, ImGuiButtonFlags.MouseButtonLeft | ImGuiButtonFlags.MouseButtonRight);
            if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            {
                Stop();
                return;
            }
            var pos = ImGui.GetWindowPos();
            var next = pos;
            if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
                next += ImGui.GetIO().MouseDelta;
            else if (ImGui.IsItemHovered())
                ImGui.SetTooltip(L.T("Drag to move   •   Right-click to stop guidance"));
            next = Vector2.Clamp(next, viewport.Pos, viewport.Pos + Vector2.Max(Vector2.Zero, viewport.Size - size));
            if (next != pos) ImGui.SetWindowPos(next, ImGuiCond.Always);

            var draw = ImGui.GetWindowDrawList();
            draw.AddRectFilled(pos, pos + size, 0xe11c1816, unit * 0.45f);
            draw.AddText(pos + padding, ImGui.GetColorU32(WorldTravelTheme.TextPrimary), text);
            if (Steps.Count > 0)
            {
                var bar = pos + new Vector2(padding.X, size.Y - 2);
                draw.AddRectFilled(bar, bar + new Vector2((size.X - 2 * padding.X) * (stepIndex + 1) / steps.Length, 2), accent);
            }
        }
        finally { ImGui.End(); }
    }

    private void Update()
    {
        marker = null;
        Path = [];
        if (arrivedAt != 0 || destination is not { } target) return;
        if (Svc.Objects.LocalPlayer is not { } player || TerritoryNavigation.InCutscene ||
            Svc.Condition.Any(ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51))
        {
            crossedZone = true;
            return;
        }
        var current = (uint)Svc.ClientState.TerritoryType;
        var position = player.Position;
        if (current == target.Territory && AtObjective(position, target, Svc.ClientState.MapId))
        {
            arrivedAt = Stopwatch.GetTimestamp();
            CancelPlan();
            status = L.T("Objective reached");
            return;
        }
        if (session.Travel.IsPathing || session.Movement.TaskInProgress || session.Follower.Waypoints.Count != 0 ||
            session.Territory.CurrentMap == null)
        {
            CancelPlan();
            status = L.T("Waiting for navigation…");
            return;
        }
        if (work == null || current != territory || crossedZone)
        {
            crossedZone = false;
            BeginPlan(target, current, position);
        }
        if (plan is { } pending)
        {
            if (!pending.IsCompleted) return;
            plan = null;
            if (pending.IsCompletedSuccessfully)
            {
                steps = pending.Result;
                if (steps.Length == 0) status = L.T("No route to this objective was found.");
            }
            else
            {
                if (pending.Exception is { } error) Svc.Log.Debug(error, "Quest guidance planning failed");
                status = L.T("Could not plan a route");
            }
        }

        while (stepIndex < steps.Length && steps[stepIndex].ReachedGuideStep(current, position))
        {
            stepIndex++;
            if (waypoints is { } previousPath) ObserveFault(previousPath);
            waypoints = null;
        }
        if (stepIndex >= steps.Length)
        {
            if (Vector3.DistanceSquared(origin, position) > 16f && Stopwatch.GetElapsedTime(plannedAt).TotalSeconds >= 1)
                BeginPlan(target, current, position);
            return;
        }

        var step = steps[stepIndex];
        status = $"{stepIndex + 1}/{steps.Length}   {Instruction(step)}";
        if (step.Mode == TravelMode.Walk && step.FromTerritoryId == current && step.ToTerritoryId == current)
        {
            if (waypoints == null)
            {
                waypointStart = position;
                waypoints = session.Territory.QueryOwnGroundPath(position, step.PreviewDestination, step.GroundMovement == GroundMovementMode.Flight,
                    cancel: work!.Token, rideAround: step.RideAround);
            }
            if (waypoints.IsCompletedSuccessfully)
            {
                var path = waypoints.Result;
                FirstWaypoint = Waypoint.NearestSegment(path, waypointStart, position);
                if (FirstWaypoint >= 0)
                {
                    Path = path;
                    marker = path[FirstWaypoint].Position;
                }
                else if (path.Count == 0 && step.PreviewDestination != step.To)
                {
                    steps[stepIndex] = step with { DistancedTo = null };
                    waypoints = null;
                }
                else if ((path.Count != 0 || Vector3.DistanceSquared(waypointStart, position) > 16f) &&
                    Stopwatch.GetElapsedTime(plannedAt).TotalSeconds >= 1)
                    BeginPlan(target, current, position);
                else status += L.T("   Local path unavailable");
            }
            else if (waypoints.IsFaulted || waypoints.IsCanceled)
                status = L.T("Local path unavailable");
        }
        else if (step.FromTerritoryId == current && step.Mode is not (TravelMode.Teleport or TravelMode.Return))
        {
            marker = step.From;
        }
    }

    private void BeginPlan(GuideDestination target, uint current, Vector3 position)
    {
        CancelPlan();
        work = new();
        territory = current;
        origin = position;
        plannedAt = Stopwatch.GetTimestamp();
        steps = [];
        stepIndex = 0;
        status = L.T("Planning directions…");
        plan = PlanAsync(target, current, position, work.Token);
    }

    private async Task<CoreTravelStep[]> PlanAsync(GuideDestination target, uint current, Vector3 origin, CancellationToken token)
    {
        if (current == target.Territory && target.Radius > 0)
        {
            var center = target.Position;
            var candidates = await Svc.Framework.RunOnFrameworkThread(() => AreaGroundSearch.FindCandidates(origin, center, target.Radius,
                includeHeight: false, (p, xz, y) => session.Territory.FindNearestPointOnMesh(p, xz, y, allowUnreachable: false),
                p => session.Territory.FindPointOnFloor(p with { Y = 1024f }, allowUnreachable: false))).WaitAsync(token);
            foreach (var point in candidates.Take(4))
            {
                var route = await session.Travel.PreviewFromUiAsync(current, point, token);
                if (route.Length != 0) return route;
            }
        }
        return await session.Travel.PreviewFromUiAsync(target.Territory, target.Position, token);
    }

    private static bool AtObjective(Vector3 position, GuideDestination target, uint currentMap) =>
        target.Radius > 0 ? (target.Map == 0 || currentMap == 0 || target.Map == currentMap) &&
            AreaGroundSearch.InRange(position, target.Position, target.Radius, includeHeight: false)
            : Vector3.DistanceSquared(position, target.Position) <= 9f;

    private string Instruction(CoreTravelStep step)
    {
        var zone = TerritoryLabels.Name(step.ToTerritoryId) ?? $"T{step.ToTerritoryId}";
        Aetheryte? aetheryte = null;
        if (step.Mode == TravelMode.Teleport && uint.TryParse(step.MetadataId, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            aetheryte = Svc.Data.GetExcelSheet<Aetheryte>().GetRowOrDefault(id);
        var crystal = aetheryte?.AethernetName.ValueNullable?.Name.ExtractText();
        if (string.IsNullOrWhiteSpace(crystal)) crystal = aetheryte?.PlaceName.ValueNullable?.Name.ExtractText();
        return step.Mode switch
        {
            TravelMode.Teleport => L.F($"Teleport to {crystal ?? zone}"),
            TravelMode.Return => L.T("Use Return"),
            TravelMode.Aethernet => L.F($"Aethernet to {session.Travel.ShardName(step) ?? zone}"),
            TravelMode.ExitRange => L.F($"Exit to {zone}"),
            TravelMode.Walk => step.GroundMovement switch
            {
                GroundMovementMode.Flight => L.T("Fly along the route"),
                GroundMovementMode.GroundMount => L.T("Ride along the route"),
                GroundMovementMode.Sprint => L.T("Sprint along the route"),
                _ => L.T("Follow the route"),
            },
            TravelMode.Warp or TravelMode.Portal => L.F($"Use the connection to {zone}"),
            TravelMode.ChocoboPorter => L.F($"Take the chocobo porter to {zone}"),
            _ => L.F($"Take {TravelUI.WorldTravelUI.StepViaLabel(step)} to {zone}"),
        };
    }

    private void CancelPlan()
    {
        Path = [];
        marker = null;
        if (work != null)
        {
            work.Cancel();
            work.Dispose();
            work = null;
        }
        if (plan is { } pendingPlan) ObserveFault(pendingPlan);
        if (waypoints is { } pendingPath) ObserveFault(pendingPath);
        plan = null;
        waypoints = null;
    }

    private static void ObserveFault(Task task) =>
        _ = task.ContinueWith(static failed => _ = failed.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    internal void Stop()
    {
        destination = null;
        arrivedAt = 0;
        marker = null;
        CancelPlan();
    }

    public void Dispose() => Stop();
}
