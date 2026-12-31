using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using MappingTheRealm.Ground.Search;
using MappingTheRealm.WorldTravel.Enums;

namespace MappingTheRealm.Navigation;

internal sealed partial class MapTools
{
    private readonly ZoneMapView editor = new();
    private readonly RemoteMapPaths editorPaths = new();
    private readonly List<Vector3> via = [];
    private CancellationTokenSource? editRequest;
    private readonly RouteEditorGesture gesture = new();
    private float dragY;
    private int[] legEnds = [];
    private CoreTravelStep[]? editedSteps;

    private void StopEdit()
    {
        gesture.End();
        editRequest?.Cancel();
        editRequest = null;
        editorPaths.Clear();
    }

    private async Task PreviewViaAsync()
    {
        editorPaths.Clear();
        using var request = editRequest = new();
        travel.ClearPlannerPreview(territory, point, Ward);
        try
        {
            var result = await session.Travel.PreviewViaAsync(territory, [..via, point], request.Token, Ward);
            request.Token.ThrowIfCancellationRequested();
            editedSteps = result.Steps;
            legEnds = result.Ends;
            travel.SetRoute(editedSteps, territory, point, Ward);
            status = "";
        }
        catch (Exception ex) when (!request.IsCancellationRequested) { status = L.Message(ex.GetBaseException().Message); }
        finally { if (editRequest == request) editRequest = null; }
    }

    private void DrawEditor()
    {
        if (!ImGui.CollapsingHeader(L.T("Edit route")))
        {
            gesture.End();
            editorPaths.Clear();
            if (via.Count != 0) ImGui.TextDisabled(L.F($"Travel includes {via.Count} intermediate stops."));
            return;
        }
        var em = ImGui.GetFontSize();
        if (ImGui.IsItemToggledOpen() && ImGui.GetWindowWidth() < 46 * em)
        {
            var viewport = ImGui.GetWindowViewport();
            var width = MathF.Min(50 * em, viewport.WorkSize.X);
            var pos = ImGui.GetWindowPos();
            if (pos.X + width > viewport.WorkPos.X + viewport.WorkSize.X)
                ImGui.SetWindowPos(new Vector2(viewport.WorkPos.X + viewport.WorkSize.X - width, pos.Y), ImGuiCond.Always);
            ImGui.SetWindowSize(new Vector2(width, ImGui.GetWindowHeight()), ImGuiCond.Always);
        }
        bool local = territory == Svc.ClientState.TerritoryType;
        bool enabled = !MovementBusy && (editRequest != null || !Busy);
        var mapWidth = MathF.Min(ImGui.GetContentRegionAvail().X * .53f, 30 * em);
        using (var layout = ImRaii.Table("##routeEditorLayout", 2, ImGuiTableFlags.NoSavedSettings | ImGuiTableFlags.NoPadOuterX))
        {
            if (!layout) return;
            ImGui.TableSetupColumn(L.T("Map"), ImGuiTableColumnFlags.WidthFixed, mapWidth);
            ImGui.TableSetupColumn(L.T("Controls"), ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableNextColumn();
            DrawEditorMap(local, enabled);
            ImGui.TableNextColumn();
            DrawEditorControls();
            if (!local && Ward == null)
                ImGui.TextWrapped(L.T("After the first stop, remote legs estimate cached walks. Travel replans at each stop."));
        }
        DrawStopList(enabled);
    }

    private static void DrawEditorControls()
    {
        using var table = ImRaii.Table("##routeEditorControls", 2, ImGuiTableFlags.RowBg |
            ImGuiTableFlags.BordersInner | ImGuiTableFlags.SizingStretchSame);
        if (!table) return;
        ImGui.TableSetupColumn(L.T("Action"));
        ImGui.TableSetupColumn(L.T("Behaviour"));
        ImGui.TableHeadersRow();
        Row(L.T("Mouse wheel"), L.T("Zoom the map"));
        Row(L.T("Click a stop"), L.T("Select and highlight it"));
        Row(L.T("Drag a stop"), L.T("Move it"));
        Row(L.T("Right-click a stop"), L.T("Remove it"));
        Row(L.T("Drag a route segment"), L.T("Insert a stop"));
        Row(L.T("Double-click empty space"), L.T("Append a stop"));
        Row(L.T("Click a stop in the list"), L.T("Select and center it"));
        Row(L.T("Drag a list row or use the arrows"), L.T("Change the stop order"));
        Row(L.T("Drag empty space"), L.T("Pan the map"));

        static void Row(string action, string behaviour)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextWrapped(action);
            ImGui.TableNextColumn();
            ImGui.TextWrapped(behaviour);
        }
    }

    private void DrawEditorMap(bool local, bool enabled)
    {
        editor.Load(Svc.Data.GetExcelSheet<Map>().GetRowOrDefault(map));
        var width = Math.Max(1, ImGui.GetContentRegionAvail().X);
        var origin = ImGui.GetCursorScreenPos();
        if (!editor.Draw(new(width), !gesture.Pressed)) { gesture.End(); return; }
        var draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(origin, origin + new Vector2(width), true);
        var mouse = ImGui.GetMousePos();
        Vector2 At(Vector3 p) { editor.Project(p, out var screen); return screen; }
        var near = 81f;
        int insert = -1, pin = -1;
        float y = point.Y;
        var steps = travel.PreviewSteps;
        if (travel.PreviewMatches(territory, point, Ward) && (via.Count == 0 || ReferenceEquals(steps, editedSteps)))
        {
            var paths = editorPaths.Get(session, territory, steps, local);
            int leg = 0;
            bool beforeWardChange = steps.Any(s => s.IsWardChange);
            for (int i = 0; i < steps.Count; i++)
            {
                if (via.Count > 0) while (leg < via.Count && i >= legEnds[leg]) leg++;
                var step = steps[i];
                if (step.IsWardChange) { beforeWardChange = false; continue; }
                if (step.FromTerritoryId != territory || step.ToTerritoryId != territory) continue;
                var walk = step.Mode == TravelMode.Walk;
                var line = paths?[i].Points ?? [step.From, step.PreviewDestination];
                for (int k = 1; k < line.Length; k++)
                {
                    var a = At(line[k-1]);
                    var b = At(line[k]);
                    draw.AddLine(a, b, walk ? 0xffb7e65a : 0xff559dea, 3);
                    var t = Math.Clamp(Vector2.Dot(mouse - a, b - a) / Math.Max(.001f, (b-a).LengthSquared()), 0, 1);
                    var distance = Vector2.DistanceSquared(mouse, Vector2.Lerp(a, b, t));
                    if (beforeWardChange || !walk || distance >= near) continue;
                    near = distance;
                    insert = leg;
                    y = Vector3.Lerp(line[k-1], line[k], t).Y;
                }
            }
        }
        var radius = MathF.Max(11, ImGui.GetFontSize() * .75f);
        var closest = (radius + 4) * (radius + 4);
        for (int i = 0; i < via.Count; i++)
        {
            if (!editor.Project(via[i], out var p)) continue;
            var distance = Vector2.DistanceSquared(mouse, p);
            if (distance < closest || distance == closest && i == gesture.Selected)
            {
                closest = distance;
                pin = i;
            }
        }

        int remove = -1;
        if (!enabled) gesture.End();
        else if (editor.Hovering && pin >= 0 && ImGui.IsItemClicked(ImGuiMouseButton.Right))
            remove = pin;
        else if (editor.Hovering && ImGui.IsItemClicked(ImGuiMouseButton.Left))
        {
            bool append = pin < 0 && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left);
            gesture.Begin(pin, append ? via.Count : insert, mouse, pin >= 0 ? At(via[pin]) : mouse, append);
            dragY = pin >= 0 ? via[pin].Y : y;
        }

        var cursor = gesture.Update(mouse, ImGui.GetIO().MouseDragThreshold);
        var drag = gesture.Index;
        if (gesture.Dragging)
        {
            if (drag > 0) draw.AddLine(At(via[drag-1]), cursor, 0xffffffff, 2);
            int next = drag + (gesture.Moving ? 1 : 0);
            draw.AddLine(cursor, At(next < via.Count ? via[next] : point), 0xffffffff, 2);
            if (!gesture.Moving) draw.AddCircleFilled(cursor, 6, 0xffffffff);
        }
        draw.AddCircleFilled(At(point), 7, 0xff5198fa);
        void DrawPin(int i)
        {
            var p = i == drag && gesture.Dragging ? cursor : At(via[i]);
            var label = (i+1).ToString();
            var size = ImGui.CalcTextSize(label);
            var r = MathF.Max(radius, size.X / 2 + 3);
            draw.AddCircleFilled(p, r, 0xff673723);
            if (gesture.Selected == i || pin == i && editor.Hovering)
                draw.AddCircle(p, r + 1, gesture.Selected == i ? 0xffb7e65a : 0xffffffff, 24, 2);
            draw.AddText(p - size / 2, 0xffffffff, label);
        }
        for (int i = 0; i < via.Count; i++)
            if (i != gesture.Selected) DrawPin(i);
        if (gesture.Selected >= 0) DrawPin(gesture.Selected);
        draw.PopClipRect();

        if (remove >= 0) RemoveStop(remove);
        else if (gesture.Pressed && !ImGui.IsMouseDown(ImGuiMouseButton.Left))
        {
            var moving = gesture.Moving;
            bool commit = gesture.Dragging && editor.Hovering;
            gesture.End();
            if (commit)
            {
                StopEdit();
                Run(PlaceStopAsync(editor.ToWorld(cursor), dragY, drag, moving));
            }
        }
    }

    private unsafe void DrawStopList(bool enabled)
    {
        using var disabled = ImRaii.Disabled(!enabled);
        const string payloadType = "MTR_ROUTE_STOP";
        Span<int> source = stackalloc int[2];
        int from = -1, to = -1;
        for (int i = 0; i < via.Count; i++)
        {
            using var id = ImRaii.PushId(i);
            using (ImRaii.Disabled(i == 0))
                if (ImGui.ArrowButton("##up", ImGuiDir.Up)) (from, to) = (i, i - 1);
            ImGui.SameLine();
            using (ImRaii.Disabled(i == via.Count - 1))
                if (ImGui.ArrowButton("##down", ImGuiDir.Down)) (from, to) = (i, i + 1);
            ImGui.SameLine();
            if (ImGui.SmallButton(L.T("Remove")))
            {
                RemoveStop(i);
                break;
            }
            ImGui.SameLine();
            if (ImGui.Selectable($"{i+1}. {via[i].X:F1}, {via[i].Y:F1}, {via[i].Z:F1}", gesture.Selected == i))
            {
                gesture.Selected = i;
                editor.Center(via[i]);
            }
            if (!enabled || via.Count < 2) continue;
            if (ImGui.BeginDragDropSource())
            {
                source[0] = i;
                source[1] = via.Count;
                ImGui.SetDragDropPayload(payloadType, MemoryMarshal.AsBytes(source), ImGuiCond.Once);
                ImGui.TextUnformatted(L.F($"Move stop {i + 1} to this position"));
                ImGui.EndDragDropSource();
            }
            if (ImGui.BeginDragDropTarget())
            {
                var drop = ImGui.AcceptDragDropPayload(payloadType);
                if (!drop.IsNull && drop.Delivery && drop.Data != null && drop.DataSize == 2 * sizeof(int))
                {
                    var indices = new ReadOnlySpan<int>(drop.Data, 2);
                    if (indices[1] == via.Count) (from, to) = (indices[0], i);
                }
                ImGui.EndDragDropTarget();
            }
        }
        if (gesture.Reorder(via, from, to)) RefreshStops();
        if (via.Count > 0 && ImGui.SmallButton(L.T("Clear stops")))
        {
            via.Clear();
            gesture.Clear();
            RefreshStops();
        }
    }

    private void RemoveStop(int index)
    {
        via.RemoveAt(index);
        gesture.Removed(index);
        RefreshStops();
    }

    private void RefreshStops()
    {
        StopEdit();
        status = "";
        EnablePreview();
        Run(via.Count == 0 ? travel.PreviewAsync(territory, point, planner: true, ward: Ward) : PreviewViaAsync());
    }

    private async Task PlaceStopAsync(Vector2 world, float y, int index, bool move)
    {
        var probe = new Vector3(world.X, y, world.Y);
        using var request = editRequest = new();
        var token = request.Token;
        try
        {
            Vector3[] options;
            if (territory == Svc.ClientState.TerritoryType)
            {
                var hits = new List<(long Poly, Vector3 Point)>();
                session.Ground.WalkSnapshot(session.Territory.CurrentKey)?.Locator.Floors(probe with { Y = float.MaxValue }, 0, hits);
                options = hits.Select(h => h.Point).ToArray();
            }
            else
            {
                var zone = territory;
                options = await Task.Run(() => session.Ground.RemoteCache(zone, token) is { } cache
                    ? RemoteGround.Floors(cache.Path,cache.Header,cache.SeamTolerance,probe,token) : Array.Empty<Vector3>(), token);
            }
            token.ThrowIfCancellationRequested();
            if (options.Length == 0) { status = L.T("No walkable floor at this stop."); return; }
            var stop = options.MinBy(p => MathF.Abs(p.Y - y));
            if (move) via[index] = stop;
            else via.Insert(index, stop);
            gesture.Placed(index, move);
        }
        finally { if (editRequest == request) editRequest = null; }
        EnablePreview();
        await PreviewViaAsync();
    }
}
