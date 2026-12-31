using System;
using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Navigation.TravelUI;
using static MappingTheRealm.Navigation.TravelUI.UiWidgets;
using static MappingTheRealm.Navigation.TravelUI.WorldTravelTheme;

namespace MappingTheRealm.Navigation;

internal sealed partial class StatusHud
{
    private readonly NavigationSession session;
    private readonly Action<bool> openZones;
    private readonly BuildRow flight = new(), ground = new(), queue = new();

    private sealed class BuildRow
    {
        private readonly Stopwatch clock = new();
        private long ended;
        internal uint Territory;
        internal string Zone = "", Phase = "", Detail = "";
        internal MeshWork Work;
        internal string SimpleTitle => L.T(Phase == "Queued" ? "Build queued" : Work switch
        {
            MeshWork.Building => "Building meshes",
            MeshWork.Updating => "Updating meshes",
            _ => "Loading meshes"
        });
        internal string DetailedTitle => Phase == "Queued" ? L.T(Phase) : string.Format(
            System.Globalization.CultureInfo.CurrentCulture, L.T(Work switch
            {
                MeshWork.Building => "Building {0}",
                MeshWork.Updating => "Updating {0}",
                _ => "Loading {0}"
            }), L.T(Phase));
        internal float Fraction;
        internal int Index, Total;
        internal bool Running => clock.IsRunning;
        internal bool Visible => Running || ended != 0 && Stopwatch.GetElapsedTime(ended).TotalSeconds < 2;
        internal string Time => Clock(clock.Elapsed);

        internal void Show(uint territory, string phase, float fraction, string detail = "", MeshWork work = MeshWork.Loading)
        {
            if (!Running || Territory != territory)
            {
                clock.Restart();
                Territory = territory;
                Zone = territory == 0 ? "" : TravelTerritories.TerritoryName(territory);
            }
            else if (Phase != phase) clock.Restart();
            Phase = phase;
            Work = work;
            Fraction = Math.Clamp(fraction, -1, 1);
            Detail = detail;
        }

        internal void End(string detail = "")
        {
            if (!Running) return;
            clock.Stop();
            ended = clock.ElapsedMilliseconds < 250 ? 0 : Stopwatch.GetTimestamp();
            Detail = detail;
        }
    }

    private void UpdateBuilds()
    {
        var nav = session.Territory;
        var mesh = session.Ground;
        var here = Svc.ClientState.TerritoryType;
        var progress = nav.LoadTaskProgress;
        if (progress >= 0)
            flight.Show(here, "Flight", progress, work: nav.FlightWork);
        else if (nav.RefreshingLayout)
            flight.Show(here, "Flight", -1, work: MeshWork.Updating);
        else flight.End();

        var fishing = mesh.FishingProgress;
        if (fishing is { Finished: false } || mesh.GenerationState == BuildState.Busy)
            ShowMesh(ground, here, mesh.Progress, fishing);
        else if (mesh.PreparingGround)
            ground.Show(here, "Ground", -1);
        else ground.End(ground.Phase == "Fishing" ? fishing?.Stage ?? "" : "");

        var active = mesh.BackgroundTerritory;
        if (active == null && mesh.QueuedZones == 0)
        {
            if (queue.Running) queue.End(mesh.BackgroundResult(queue.Territory));
            return;
        }
        queue.Index = mesh.BatchProcessed + (active.HasValue ? 1 : 0);
        queue.Total = queue.Index + mesh.QueuedZones;
        if (active is not { } territory)
            queue.Show(0, "Queued", -1, mesh.QueueWait);
        else if (mesh.BackgroundProgress is { } tiles)
            ShowMesh(queue, territory, tiles, mesh.BackgroundFishingProgress);
        else if (mesh.BackgroundPhase == "Flight")
            queue.Show(territory, "Flight", mesh.BackgroundFlightProgress, work: mesh.BackgroundFlightWork);
        else
            queue.Show(territory, "Zone data", -1, mesh.BackgroundPhase ?? "");
    }

    private static void ShowMesh(BuildRow row, uint territory, MeshProgress tiles, FishingBuildActivity.Snapshot? fishing)
    {
        if (fishing is { Finished: false } f)
            row.Show(territory, "Fishing", f.Total > 0 ? (float)f.Done / f.Total : -1, f.Stage, MeshWork.Updating);
        else if (tiles.Phase == MeshPhase.Ready)
            row.Show(territory, "Ground", -1, work: tiles.Work);
        else
        {
            bool jumps = tiles.WalkReadySeconds >= 0;
            var fraction = jumps ? tiles.TransferFraction : tiles.Total > 0 ? (float)tiles.Meshed / tiles.Total : -1;
            row.Show(territory, jumps ? "Jumps" : "Ground", fraction, work: tiles.Work);
        }
    }

    private void DrawBuild(BuildRow row, string id)
    {
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(Px(400), Px(34));
        var end = start + size;
        var draw = ImGui.GetWindowDrawList();
        var label = Detailed ? row.DetailedTitle : row.SimpleTitle;
        if (Detailed && row.Zone.Length > 0) label += $" · {row.Zone}";
        if (Detailed && row == queue) label = $"{row.Index}/{row.Total}  {label}";
        var info = !Detailed ? string.Empty : row.Running && row.Fraction >= 0 ? $"{row.Fraction * 100:F0}%   {row.Time}" : row.Time;
        var y = start.Y + (size.Y - ImGui.GetTextLineHeight()) / 2;
        var right = end.X - Px(16) - ImGui.CalcTextSize(info).X;
        draw.AddRectFilled(start, end, U32(Pane), size.Y / 2);
        draw.AddRect(start, end, U32(Line2), size.Y / 2);
        var center = start + new Vector2(size.Y / 2);
        if (row.Running) Spinner(center, Px(8), Px(2));
        else Glyph(center, FontAwesomeIcon.Clock, Text3, Px(14));
        draw.PushClipRect(start, new Vector2(right - Px(8), end.Y), true);
        Bold(draw, new Vector2(start.X + size.Y, y), Text, label);
        draw.PopClipRect();
        draw.AddText(new Vector2(right, y), U32(Accent), info);
        if (Detailed && row.Running && row.Fraction > 0)
        {
            var left = new Vector2(center.X, end.Y - Px(3));
            var filled = new Vector2(center.X + (size.X - size.Y) * row.Fraction, end.Y - Px(1));
            if (IsPride(ThemePart.Accent)) RainbowFill(draw, left, filled);
            else draw.AddRectFilled(left, filled, U32(Accent), Px(1));
        }

        if (DragButton(id, size)) openZones(row == queue);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            var detail = row.Detail.Length == 0 ? "" : $"\n{L.Message(row.Detail)}";
            ImGui.SetTooltip($"{label}{detail}\n{L.T("Zone management")} › {L.T(row == queue ? "All zones" : "Current zone")}");
            if (ImGui.IsMouseClicked(ImGuiMouseButton.Right)) openZones(row == queue);
        }
    }
}
