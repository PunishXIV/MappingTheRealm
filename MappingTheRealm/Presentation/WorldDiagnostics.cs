using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Navigation.Debug;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal sealed class WorldDiagnostics : IDisposable
{
    private readonly ShutdownPlan lifetime = new();
    private readonly WorldOverlay overlay;
    internal WorldOverlay Overlay => overlay;
    private readonly CollisionInspector collisions;
    private readonly NavigationInspector navigation;
    private readonly DebugRoutePlanner planner;
    private readonly DebugGroundMesh ground;
    private readonly WalkableGridView walkableGrid;
    private readonly LayoutInspector layoutInspector;
    private readonly NavigationSession session;
    private readonly WorldTravelUI travel;

    internal WorldDiagnostics(NavigationSession session, WorldTravelUI travel)
    {
        this.travel = travel;
        this.session = session;
        var follower = session.Follower;
        var manager = session.Territory;

        lifetime.Append(() => navigation?.Dispose());
        lifetime.Append(() => planner?.Dispose());
        lifetime.Append(() => ground?.Dispose());
        lifetime.Append(() => walkableGrid?.Dispose());
        lifetime.Append(() => collisions?.Dispose());
        lifetime.Append(() => overlay?.Dispose());

        try
        {
            overlay = new();
            collisions = new(overlay);
            navigation = new(overlay, manager);
            planner = new(overlay, manager, follower, session.Movement, travel);
            ground = new(overlay, manager);
            walkableGrid = new(overlay);
            layoutInspector = new(overlay, collisions);
        }
        catch (Exception error)
        {
            Rollback(error);
            throw;
        }
    }

    internal void Rollback(Exception error) => lifetime.Rollback(error);
    public void Dispose() => lifetime.Dispose();

    private bool plannerVisible;

    internal void ClearPlanner() => planner.Clear();
    internal void PickAndGo() => planner.PickAndGo();
    internal (uint Territory, Vector3 Point)? BenchmarkGoal => planner.BenchmarkGoal;

    internal void DrawPlanner()
    {
        plannerVisible = true;
        planner.Draw(travel.IsPathing);
    }
    internal void DrawGround()
    {
        ground.Draw();
        navigation.DrawLinks();
    }
    internal void Preview(List<Waypoint> route) => ground.SetPreviewRoute(route);
    internal void Begin()
    {
        plannerVisible = false;
        overlay.StartFrame();
    }

    internal void Finish(bool groundVisible)
    {
        try
        {
            var showGround = groundVisible || ground.KeepDrawingWhenClosed;
            if (showGround)
                ground.DrawWorld(session.Follower.Waypoints.Count > 0 ? session.Follower.Waypoints :
                    plannerVisible ? planner.PreviewRoute : ground.PreviewRoute);
            else
            {
                ground.ReleaseInactive();
                ground.DrawFishingStands();
            }
            navigation.DrawActiveVoxelOverlays();
            collisions.Flush();
            planner.DrawWorld(plannerVisible);
            DrawRoute(showGround && session.Territory.Ground?.Current != null);
        }
        finally
        {
            travel.LocalPaths.EndFrame();
            overlay.EndFrame();
        }
    }

    private void DrawRoute(bool showGround)
    {
        var follower = session.Follower;
        var preview = plannerVisible && follower.Waypoints.Count == 0 ? planner.PreviewRoute : null;
        if (showGround && ground.PreviewRoute is { Count: > 0 } saved && !ReferenceEquals(saved, preview))
            DrawPath(saved, 1, saved[0].Position, static point => point.Position);
        if (preview is { Count: > 0 })
        {
            DrawPath(preview, preview.Count > 1 ? 1 : 0, null, static point => point.Position);
            return;
        }
        if (plannerVisible && planner.HasAutomaticPreview)
        {
            var legs = travel.LocalPaths.Get(session, Svc.ClientState.TerritoryType, travel.PreviewSteps, local: true);
            if (legs != null)
                for (int i = 0; i < legs.Length; ++i)
                    if (legs[i].Points is { Length: > 1 } path)
                        DrawPath(path, 1, i == 0 ? null : path[0], static point => point);
            return;
        }

        var guide = session.Guide;
        var guiding = guide.Path.Count != 0 && follower.Waypoints.Count == 0;
        if (!guiding && !NavigationPreferences.Current.Display.ShowWaypoints && !(showGround && ground.ShowFollowingRoute)) return;
        var points = guiding ? guide.Path : follower.Waypoints;
        var first = guiding ? guide.FirstWaypoint : 0;
        if (points.Count > 0)
            DrawPath(points, first, null, static point => point.Position);
    }

    private void DrawPath<T>(IReadOnlyList<T> points, int first, Vector3? fixedStart, Func<T, Vector3> position)
    {
        if ((fixedStart ?? Svc.Objects.LocalPlayer?.Position) is not { } startPosition) return;
        var accent = ImGui.GetColorU32(WorldTravelTheme.Route);
        var pride = WorldTravelTheme.IsPride(ThemePart.Route);
        var display = NavigationPreferences.Current.Display;
        var firstLine = overlay.LineCount;
        var ink = ImGui.GetColorU32(WorldTravelTheme.Card);
        var light = ImGui.GetColorU32(WorldTravelTheme.TextPrimary);
        var lift = Vector3.UnitY * 0.1f;
        var waypoints = points as IReadOnlyList<Waypoint>;
        var start = overlay.Vertex(startPosition + lift);
        var end = start;
        // Measure route distance from the first waypoint so the trail doesn't slide along as the player moves.
        var travelled = first < points.Count ? -Vector3.Distance(startPosition, position(points[first])) : 0;
        var trail = display.RouteStyle == RouteStyle.Line ? null :
            new RouteTrail(overlay, display.RouteStyle, display.TrailDensity, travelled, pride ? WorldTravelTheme.RainbowColor : _ => accent, ink, light);
        for (int pass = trail == null ? 0 : 1; pass < 2; pass++)
        {
            end = start;
            for (int i = first; i < points.Count; i++)
            {
                var from = end;
                end = overlay.Vertex(position(points[i]) + lift);
                var arc = waypoints != null && i > 0 &&
                    (waypoints[i - 1].Transfer != null || waypoints[i].Type == WaypointKind.ClientPathEnd);
                if (trail != null)
                    trail.Segment(from, end, arc);
                else
                    overlay.RouteSegment(from, end, arc, pass == 0, pride ? null : accent, ink, light);
            }
            if (pride && pass == 0) overlay.FillRouteGradient(firstLine, WorldTravelTheme.RainbowColor);
        }
        if (fixedStart == null && first < points.Count)
        {
            overlay.Heart(start, 12, ink);
            overlay.Heart(start, 9.5f, pride ? WorldTravelTheme.RainbowColor(0) : accent);
            overlay.Heart(start, 6, ink);
            overlay.Heart(start, 3.5f, light);
        }
        overlay.Marker(end, 10, ink);
        overlay.Marker(end, 8, pride ? WorldTravelTheme.RainbowColor(1) : accent);
        overlay.Marker(end, 5, ink);
        overlay.Marker(end, 3, light);
    }

    internal void DrawLayout() => layoutInspector.Draw();
    internal void DrawCollision() => collisions.Draw();
    internal void DrawFlight() => navigation.Draw();
    internal void DrawWalkableGrid() => walkableGrid.Draw();

    private Action? drawOverlays;

    internal void DrawDisplay() =>
        new NavigationSettingsPanel(NavigationPreferences.Current).Display(drawOverlays ??= DrawOverlays);

    internal void DrawOverlays()
    {
        var prefs = NavigationPreferences.Current;
        var changed = UiWidgets.SwitchRow(L.T("Hide behind scene geometry"), ref prefs.Display.OccludeByScene);
        using (ImRaii.Disabled(overlay.ResolutionScaled))
            changed |= UiWidgets.SwitchRow(L.T("Hide behind the game UI"), ref prefs.Display.HideBehindGameUI,
                overlay.ResolutionScaled ? L.T("UI masking requires the game and UI to render at the same resolution.") : null);
        if (changed) prefs.NotifyModified();
    }
}
