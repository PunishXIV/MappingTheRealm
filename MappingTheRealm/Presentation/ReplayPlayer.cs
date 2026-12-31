using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Ipc;
using MappingTheRealm.Navigation.Debug;

namespace MappingTheRealm.Navigation;

internal sealed class ReplayPlayer(NavigationSession session, FileDialogManager dialogs, WorldOverlay overlay)
{
    private RouteReplay? replay;
    private Task<RouteReplay>? loading;
    private Task? travel;
    private TravelReport? previous;
    private string comparison = "";
    private string file = "", status = "";
    private bool playing, loop, ghost = true, trail = true, plan = true, failures = true, recorded = true;
    private bool height, land, confirm, staging;
    private float speed = 1, snap, vistaRadius;
    private bool? legacyFlight;
    private double time;
    private long clock, started;
    private MovementOptions changes = new();

    internal void Draw()
    {
        if (loading is { IsCompleted: true } read)
        {
            loading = null;
            if (read.IsCompletedSuccessfully)
            {
                replay = read.Result;
                ResetOptions(replay.Request);
                status = "";
                comparison = "";
                recorded = true;
                Seek(0);
            }
            else status = L.Message(read.Exception?.GetBaseException().Message) ?? L.T("Load cancelled.");
        }
        if (travel is { IsCompleted: true } done)
        {
            travel = null;
            status = (done.IsCompletedSuccessfully ? staging ? L.T("Reached start") : L.T("Live request completed") :
                L.Message(done.Exception?.GetBaseException().Message) ?? L.T("Travel stopped")) + $"  ({Stopwatch.GetElapsedTime(started).TotalSeconds:F1}s)";
            if (!staging) playing = false;
            if (!staging && session.Travel.LatestReport is { } live && live != previous && replay != null)
            {
                static string PlanTime(TravelReport.Snapshot state) =>
                    state.Entries.FirstOrDefault(e => e.Summary.StartsWith("Planned route", StringComparison.Ordinal) ||
                        e.Summary == "No route found") is { } plan ? $"{plan.Elapsed.TotalSeconds:F2}s" : L.T("Unknown");
                comparison = L.F($"First plan   Recorded {PlanTime(replay.Activity)}   /   Live {PlanTime(live.Read())}");
            }
        }
        using (ImRaii.Disabled(loading != null || travel != null))
            if (ImGui.Button(L.T("Load replay ZIP")))
                dialogs.OpenFileDialog(L.T("Open MTR replay"), ".zip", (bool ok, string path) =>
                {
                    if (!ok || travel != null || loading != null) return;
                    replay = null;
                    file = Path.GetFileName(path);
                    playing = confirm = false;
                    status = L.T("Loading replay...");
                    loading = Task.Run(() => RouteReplay.Load(path));
                });
        ImGui.SameLine();
        ImGui.TextUnformatted(file);
        if (status.Length > 0) ImGui.TextUnformatted(status);
        if (comparison.Length > 0) ImGui.TextUnformatted(comparison);
        if (replay is not { } r)
        {
            ImGui.TextWrapped(L.T("Open a route ZIP to see the recorded movement in its original zone. Playback never moves your character."));
            return;
        }
        var q = r.Request;
        ImGui.TextUnformatted($"{q?.Method ?? L.T("Session")}   /   {q?.Caller ?? r.IpcCaller ?? L.T("Unknown caller")}   /   {L.Message(r.Activity.Status)}");
        if (r.Legacy)
            ImGui.TextWrapped(L.T("Legacy replay. Request details are inferred. Missing movement settings use your defaults. Check height, landing and snap options before travel."));
        if (r.Activity.Active) ImGui.TextDisabled(L.T("Recorded before the route finished."));
        if (r.Detailed) ImGui.TextDisabled(L.T("Using per-frame movement from frames.csv."));
        Timeline(r);
        if (r.Frames.Length > 0) Scene(r);
        else ImGui.TextDisabled(L.T("No movement samples. Only events and request details are available."));
        Live(r);
        Events(r);
    }

    private void ResetOptions(ReplayRequest? request)
    {
        height = request?.Destination?.IncludeHeight ?? true;
        land = request?.Options?.LandAndDismount == true;
        snap = request?.Options?.MaxGroundSnapDistance ?? 0;
        vistaRadius = 0;
        legacyFlight = null;
        changes = new();
        confirm = false;
    }

    private void Seek(long ms)
    {
        time = ms;
        playing = false;
        clock = Stopwatch.GetTimestamp();
    }

    private void Timeline(RouteReplay r)
    {
        var now = Stopwatch.GetTimestamp();
        if (playing)
        {
            time += Stopwatch.GetElapsedTime(clock, now).TotalMilliseconds * speed;
            if (time >= r.Duration)
            {
                playing = loop && r.Duration > 0;
                time = playing ? time % r.Duration : r.Duration;
            }
        }
        clock = now;
        ImGui.Separator();
        if (ImGui.Button(L.T("Restart"))) Seek(0);
        ImGui.SameLine();
        if (ImGui.Button(playing ? L.T("Pause") : L.T("Play")))
        {
            if (time >= r.Duration) time = 0;
            playing = !playing;
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(r.Frames.Length == 0))
        {
            int i = r.FrameIndex((long)time);
            if (ImGui.Button(L.T("< Frame"))) Seek(r.Frames[Math.Max(0, i - (time <= r.Frames[i].Ms ? 1 : 0))].Ms);
            ImGui.SameLine();
            if (ImGui.Button(L.T("Frame >"))) Seek(r.Frames[Math.Min(r.Frames.Length - 1, i + 1)].Ms);
        }
        ImGui.SameLine();
        ImGui.Checkbox(L.T("Loop"), ref loop);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(108);
        ImGui.SliderFloat("##speed", ref speed, .1f, 10, "%.1fx", ImGuiSliderFlags.AlwaysClamp);
        float seconds = (float)(time / 1000);
        ImGui.SetNextItemWidth(-1);
        if (ImGui.SliderFloat("##time", ref seconds, 0, Math.Max(.001f, r.Duration / 1000f),
            $"%.2fs / {r.Duration / 1000f:F2}s", ImGuiSliderFlags.AlwaysClamp))
            Seek(Math.Min(r.Duration, (long)Math.Round(seconds * 1000)));
        ImGui.Checkbox(L.T("Ghost"), ref ghost);
        ImGui.SameLine();
        ImGui.Checkbox(L.T("Trail"), ref trail);
        ImGui.SameLine();
        ImGui.Checkbox(L.T("Plan"), ref plan);
        ImGui.SameLine();
        ImGui.Checkbox(L.T("Failures"), ref failures);
        if (r.Failures.Length > 0)
        {
            ImGui.SameLine();
            if (ImGui.SmallButton(L.T("Next issue")))
                Seek(r.Events[r.Failures.FirstOrDefault(e => r.Events[e] > time, r.Failures[0])]);
        }
    }

    private void Scene(RouteReplay r)
    {
        var i = r.FrameIndex((long)time);
        var f = r.Frames[i];
        var (pos, yaw, velocity) = r.At(i, (long)time);
        ImGui.TextUnformatted(L.F($"T{f.Zone}  {pos.X:F2}, {pos.Y:F2}, {pos.Z:F2}   {f.Mode}   {velocity:F1} y/s   Frame {i + 1}/{r.Frames.Length}"));
        if (Svc.ClientState.TerritoryType != f.Zone || Svc.Objects.LocalPlayer is not { } player)
        {
            ImGui.TextDisabled(L.F($"Visit T{f.Zone} to see this part of the replay."));
            return;
        }
        var offset = pos - player.Position;
        ImGui.TextUnformatted(L.F($"Player to ghost   {offset.Length():F2} y    Height difference   {offset.Y:+0.00;-0.00;0} y"));
        const uint green = 0xff81eb48, blue = 0xffffa442, yellow = 0xff36eaff, red = 0xff5151ff;
        if (trail)
            for (int j = i; j > Math.Max(0, i - 600); j--)
            {
                var a = r.Frames[j - 1];
                var b = r.Frames[j];
                if (!RouteReplay.Continuous(a, b)) break;
                overlay.DrawWorldLine(a.Position, b.Position, green, 3);
            }
        if (plan && f.Path > 0 && r.Paths[f.Path - 1] is { } path && path.Zone == f.Zone && f.Next < path.Points.Length)
        {
            var next = path.Points[f.Next];
            overlay.DrawWorldPointFilled(next, 6, yellow);
            overlay.DrawWorldLine(pos, next, yellow, 2);
            for (int j = f.Next + 1; j < Math.Min(path.Points.Length, f.Next + 600); j++)
                overlay.DrawWorldLine(path.Points[j - 1], path.Points[j], blue, 2);
        }
        if (failures)
            foreach (var e in r.Failures.TakeLast(128))
            {
                var sample = r.Frames[r.FrameIndex(r.Events[e])];
                if (sample.Zone == f.Zone && sample.Map == f.Map)
                    overlay.DrawWorldPointFilled(sample.Position + Vector3.UnitY * .25f, 7, red);
            }
        if (!ghost) return;
        var front = new Vector3(MathF.Sin(yaw), 0, MathF.Cos(yaw));
        var side = new Vector3(front.Z, 0, -front.X);
        var hips = pos + Vector3.UnitY * .85f;
        var shoulders = pos + Vector3.UnitY * 1.35f;
        overlay.DrawWorldSphere(shoulders + Vector3.UnitY * .25f, .16f, green, 2);
        overlay.DrawWorldLine(hips, shoulders, green, 4);
        for (int sign = -1; sign <= 1; sign += 2)
        {
            var joint = shoulders + side * (.23f * sign);
            overlay.DrawWorldLine(shoulders, joint, green, 3);
            overlay.DrawWorldLine(joint, hips + side * (.31f * sign), green, 3);
            overlay.DrawWorldLine(hips, pos + side * (.16f * sign), green, 3);
        }
        overlay.DrawWorldLine(hips, hips + front, green, 2);
        overlay.DrawWorldArrowPoint(hips + front, hips, 10, green, 2);
    }

    private void Live(RouteReplay r)
    {
        var q = r.Request;
        var origin = q?.Origin ?? r.Frames.FirstOrDefault()?.Position;
        uint zone = q?.OriginTerritory ?? r.Frames.FirstOrDefault()?.Zone ?? 0;
        ImGui.Separator();
        if (travel != null)
        {
            if (ImGui.Button(L.T("Stop live travel"))) session.Stop();
            ImGui.SameLine();
            ImGui.TextUnformatted($"{(staging ? L.T("Travelling to start") : L.T("Live comparison"))}   {Stopwatch.GetElapsedTime(started).TotalSeconds:F1}s");
            return;
        }
        if (origin != null) ImGui.TextUnformatted(L.F($"Start   T{zone} {origin}"));
        if (r.Legacy && q is { Method: "MoveTo", Destination: { } local })
        {
            ImGui.TextDisabled(L.T("Movement mode missing. Choose a mode to reproduce."));
            if (ImGui.RadioButton(L.T("Ground"), legacyFlight == false)) legacyFlight = false;
            ImGui.SameLine();
            if (ImGui.RadioButton(L.T("Flight"), legacyFlight == true)) legacyFlight = true;
            q = q with { Destination = local with { Fly = legacyFlight } };
        }
        if (r.Legacy && q is { Method: "Visit sightseeing vista", Destination: { } vista })
        {
            ImGui.SetNextItemWidth(130);
            if (ImGui.InputFloat(L.T("Missing vista radius (y)"), ref vistaRadius, .25f, 1, "%.2f") &&
                (!float.IsFinite(vistaRadius) || vistaRadius < 0)) vistaRadius = 0;
            q = q with { Destination = vista with { Radius = vistaRadius } };
        }
        var target = q?.Destination;
        if (target != null)
        {
            ImGui.TextUnformatted(L.F($"Goal   T{target.Territory} {target.Position}") +
                (target.BaseId != 0 ? $"   ID {target.BaseId}" : "") + (target.Radius != null ? L.F($"   Radius {target.Radius}") : "") +
                (target.Ward != null ? L.F($"   Ward {target.Ward}  Plot {target.Plot}  Room {target.Room}") : ""));
            if (target.Ids != null) ImGui.TextUnformatted($"IDs   {string.Join(", ", target.Ids.Take(16))}");
            if (target.BaseId != 0) ImGui.TextUnformatted(L.F($"Interaction range   {(target.Range > 0 ? target.Range : q?.Options?.InteractionRange ?? 0)} y"));
            if (target.Points != null) ImGui.TextUnformatted(L.F($"{target.Points.Length} supplied points   /   {(target.Fly == true ? L.T("Flight") : L.T("Ground"))}"));
            if (q?.Method == "Visit sightseeing vista") ImGui.TextDisabled(L.T("Travel only. No emote will be performed."));
        }
        bool canRun = q?.Supported == true;
        if (!canRun) ImGui.TextDisabled(L.T("Ghost only. No supported route request was recorded."));
        using var busy = ImRaii.Disabled(session.Travel.IsPathing || Svc.Objects.LocalPlayer == null || session.Follower.Waypoints.Count != 0);
        if (canRun)
        {
            if (ImGui.Checkbox(L.T("Recorded settings"), ref recorded)) changes = new();
            ImGui.SameLine();
            if (ImGui.SmallButton(L.T("Reset overrides"))) { ResetOptions(q); return; }
            if (q!.Method == "PathToArea")
            {
                ImGui.Checkbox(L.T("Include height"), ref height);
                ImGui.SameLine();
                ImGui.Checkbox(L.T("Land and dismount"), ref land);
            }
            if (q.Method == "PathTo")
            {
                ImGui.SetNextItemWidth(130);
                if (ImGui.InputFloat(L.T("Max ground snap (y)"), ref snap, .5f, 1, "%.2f") && (!float.IsFinite(snap) || snap < 0)) snap = 0;
            }
            if (ImGui.CollapsingHeader(L.T("Movement overrides")))
            {
                var current = session.Travel.ReplayDefaults(recorded ? q : null).WithMovementOptions(recorded ? q.Options : null);
                var config = current.WithMovementOptions(changes);
                var mount = config.UseMount;
                var fly = config.UseFlight;
                var jump = config.UseJumps;
                var sprint = config.UseSprint;
                var teleport = config.UseAetherytes;
                var warp = config.UseWarps;
                if (ImGui.Checkbox(L.T("Mount"), ref mount)) changes = changes with { UseMount = mount };
                ImGui.SameLine();
                if (ImGui.Checkbox(L.T("Fly") + "##overrideFly", ref fly)) changes = changes with { UseFlight = fly, UseMount = fly || mount };
                ImGui.SameLine();
                if (ImGui.Checkbox(L.T("Jump"), ref jump)) changes = changes with { UseJumps = jump };
                ImGui.SameLine();
                if (ImGui.Checkbox(L.T("Sprint"), ref sprint)) changes = changes with { UseSprint = sprint };
                if (ImGui.Checkbox(L.T("Teleport"), ref teleport)) changes = changes with { UseAetherytes = teleport };
                ImGui.SameLine();
                if (ImGui.Checkbox(L.T("Warps"), ref warp)) changes = changes with { UseWarps = warp };
                ImGui.TextUnformatted(L.F($"Minimum gil reserve   {config.MinimumGilReserve}   Minimum teleport distance   {config.MinimumTeleportDistance}"));
                ImGui.TextUnformatted(L.F($"Aethernet {config.UseAethernet}   Porter {config.UseChocoboPorter}   Stay in zone {config.StayInZone}"));
            }
        }
        if (origin != null && zone != 0 && ImGui.Button(L.T("Travel to start"))) { staging = true; confirm = true; }
        if (canRun)
        {
            ImGui.SameLine();
            if (ImGui.Button(L.T("Reproduce from here"))) { staging = false; confirm = true; }
        }
        if (!confirm) return;
        if (!staging && !canRun) { confirm = false; return; }
        if (!staging && (q?.Options?.EnterHouse == true || q?.Method == "PathToApartment"))
            ImGui.TextWrapped(L.T("This request includes entering a residence."));
        if (!staging && q?.Method == "MoveAlongPath")
            ImGui.TextWrapped(L.T("This request follows the waypoints supplied by the recording."));
        ImGui.TextWrapped(staging ? L.T("Move your character to the recorded start with current settings? This may spend gil.")
            : L.T("Run this route from your current position? This moves your character and may spend gil. Only run trusted replays."));
        if (ImGui.Button(L.T("Cancel"))) confirm = false;
        ImGui.SameLine();
        if (!ImGui.Button(L.T("Confirm travel"))) return;
        confirm = false;
        status = "";
        comparison = "";
        previous = session.Travel.LatestReport;
        started = Stopwatch.GetTimestamp();
        Seek(0);
        if (staging)
            travel = session.Travel.TravelFromUiAsync(zone, origin!.Value, null);
        else
        {
            var o = q!.Options ?? new MovementOptions();
            if (!recorded) o = new() { InteractionRange = o.InteractionRange, EnterHouse = o.EnterHouse };
            o = o with
            {
                UseMount = changes.UseMount ?? o.UseMount, UseFlight = changes.UseFlight ?? o.UseFlight,
                UseJumps = changes.UseJumps ?? o.UseJumps, UseSprint = changes.UseSprint ?? o.UseSprint,
                UseAetherytes = changes.UseAetherytes ?? o.UseAetherytes, UseWarps = changes.UseWarps ?? o.UseWarps,
                LandAndDismount = land, MaxGroundSnapDistance = snap
            };
            var request = q.Method == "PathToArea" ? q with { Destination = target! with { IncludeHeight = height } } : q;
            travel = session.Travel.ReproduceAsync(request, o, recorded);
            speed = 1;
            loop = false;
            playing = true;
        }
    }

    private void Events(RouteReplay r)
    {
        ImGui.Separator();
        int e = Array.BinarySearch(r.Events, (long)time);
        if (e < 0) e = ~e - 1;
        ImGui.TextDisabled(L.T("Route events"));
        for (int i = Math.Max(0, e - 3); i <= Math.Min(r.Events.Length - 1, e + 2); i++)
        {
            var row = r.Activity.Entries[i];
            using var id = ImRaii.PushId(i);
            if (ImGui.SmallButton($"{r.Events[i] / 1000f:F2}s")) Seek(r.Events[i]);
            ImGui.SameLine();
            ImGui.TextUnformatted($"{(i == e ? "> " : "")}{L.Message(row.Summary)} {row.IpcCaller}");
            if (i == e && row.Detail != null) ImGui.TextUnformatted(L.Message(row.Detail));
        }
    }
}
