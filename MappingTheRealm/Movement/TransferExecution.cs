using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Ground;
using System;
using System.Globalization;
using System.Numerics;

namespace MappingTheRealm.Navigation.Movement;

internal enum SprintState { Ready, Waiting, OnCooldown, Failed }

internal readonly record struct MotionFrame(Vector3 Position, nint Address, TimeSpan Delta, long Timestamp)
{
    internal float Seconds => (float)Delta.TotalSeconds;
    internal unsafe bool Jumping => ((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)Address)->IsJumping();
    internal unsafe bool Sprinting => ((FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)Address)->HasStatus(50);

    internal unsafe bool ClearJog()
    {
        const uint jog = 4209;
        var player = (FFXIVClientStructs.FFXIV.Client.Game.Character.Character*)Address;
        return !player->HasStatus(jog) || FFXIVClientStructs.FFXIV.Client.Game.StatusManager.ExecuteStatusOff(jog);
    }
}

internal sealed class TransferExecution(string traceDirectory, TerritoryNavigation territory) : IDisposable
{
    private readonly JumpTrace trace = new(traceDirectory);
    private GroundTransfer? traced, sprinted;
    private JumpFit? fit;
    private object? refitScene;
    private SprintWait sprintWait;
    internal bool WaitingForSprint => sprintWait.Waiting;
    internal GroundTransferController Controller { get; } = new();
    internal string Status => WaitingForSprint ? "Waiting for Sprint" : Controller.HeavyDropInFlight ? "Heavy drop" :
        Controller.Active ? Controller.Plan.Kind.ToString() : fit != null ? "Refitting takeoff" :
        Controller.Expired ? "Expired" : "Idle";
    internal bool Busy => Controller.Active || fit != null;

    internal string Trace(float seconds)
    {
        var name = trace.StartManual(Svc.ClientState.TerritoryType, seconds);
        return string.Create(CultureInfo.InvariantCulture, $"tracing {seconds:F0} s to jumptraces/{name}");
    }

    internal void RecordManual(in MotionFrame frame, bool moving)
    {
        if (!trace.ManualActive) return;
        if (moving) { trace.End(); return; }
        var state = (frame.Jumping, frame.Sprinting) switch
        {
            (true, true) => "jumping sprint",
            (true, false) => "jumping",
            (false, true) => "sprint",
            _ => null
        };
        trace.Frame(frame.Timestamp, frame.Seconds, frame.Position, state, false);
    }

    internal void TraceLedge(GroundTransfer transfer, Vector3 start)
    {
        if (trace.ManualActive || ReferenceEquals(traced, transfer)) return;
        trace.Transfer(Svc.ClientState.TerritoryType, transfer, start);
        traced = transfer;
    }

    internal void EndAutomaticTrace()
    {
        if (!trace.ManualActive) trace.End();
    }

    internal DropProgress TrackLanding(RouteCursor route, in MotionFrame frame, out GroundTransfer? finished)
    {
        var drop = route.GroundLeg ? route.HeavyDrop : -1;
        finished = null;
        if (drop < 0 && !Controller.TrackingLanding) return DropProgress.None;
        return Controller.TrackHeavyDrop(frame.Position, frame.Seconds, frame.Jumping,
            drop < 0 ? null : route[drop].Transfer, drop < 0 ? default : route[drop].Position,
            drop < 0 ? default : route[drop + 1].Position, out finished);
    }

    internal void RecordIdle(in MotionFrame frame)
    {
        sprintWait = default;
        if (!trace.ManualActive)
            trace.Frame(frame.Timestamp, frame.Seconds, frame.Position, null, false);
    }

    internal SprintState PrepareSprint(RouteCursor route, in MotionFrame frame)
    {
        var index = route.Sprint;
        if (!route.GroundLeg || index < 0 || route.Jump != index || Controller.Active ||
            Controller.HeavyDropInFlight || frame.Jumping || !route.InSprintRange(frame.Position, out var distance))
        {
            sprintWait = default;
            sprinted = null;
            return SprintState.Ready;
        }
        var transfer = route[index].Transfer!;
        if (!ReferenceEquals(sprinted, transfer))
        {
            sprinted = transfer;
            sprintWait = default;
        }
        var active = frame.Sprinting;
        var ready = !active && GroundMovement.SprintReady();
        var cooldown = active || ready ? 0 : GroundMovement.SprintCooldown();
        var wasWaiting = sprintWait.Waiting;
        switch (sprintWait.Update(active, ready, cooldown, frame.Seconds))
        {
            case SprintDecision.Ready:
                if (wasWaiting) Svc.Log.Information("Sprint active, continuing to takeoff");
                return SprintState.Ready;
            case SprintDecision.Wait:
                if (!wasWaiting && cooldown > 0 && route is { CanRetry: true, Source: GroundRoute { SprintIsLastResort: false } })
                {
                    Svc.Log.Information("Sprint is on cooldown for {Seconds:F1} s, looking for a way without it", cooldown);
                    return SprintState.OnCooldown;
                }
                if (!wasWaiting)
                    Svc.Log.Information("Waiting for Sprint at waypoint {Index}, cooldown {Seconds:F1} s",
                        route.Index + index, cooldown);
                return SprintState.Waiting;
            case SprintDecision.Activate:
                var used = MotionDriver.UseAction(4);
                Svc.Log.Information("Sprint for the jump at waypoint {Index}, {Left:F1} m before its takeoff ({Result})",
                    route.Index + index, distance, used ? "used" : "refused");
                return used ? SprintState.Waiting : SprintState.Failed;
            default:
                Svc.Log.Error("Timed out waiting for Sprint at waypoint {Index}", route.Index + index);
                return SprintState.Failed;
        }
    }
    private static object? Scene(GroundMeshManager? mesh) => mesh?.CollisionVersion() ?? mesh;
    internal bool RefitRetired => refitScene != null && !ReferenceEquals(refitScene, Scene(territory.Ground));

    internal bool TryStep(RouteCursor route, in MotionFrame frame, Vector3 aim, bool ready, out TransferFrame output)
    {
        output = default;
        if (RefitRetired) return false;
        string? fitEvent = null;
        if (ready && route.GroundLeg && route.Count > 1 && route[0].Transfer is { Plan.Kind: not TransferKind.Drop } transfer)
        {
            if (fit != null && fit.TryApply(Controller, out fitEvent))
            {
                fit.Dispose();
                fit = null;
            }
            Controller.SprintOn = GroundMovement.Live.RunSpeed >= 7.8f;
            output = Controller.Update(frame.Position, frame.Seconds, frame.Jumping, transfer,
                route[0].Position, route[1].Position, aim);
            if (output.Active && !ReferenceEquals(traced, transfer))
            {
                trace.Transfer(Svc.ClientState.TerritoryType, transfer, route[0].Position);
                traced = transfer;
            }
            if (output.Refit is { } request)
            {
                if (territory.Ground is { } mesh)
                {
                    refitScene = Scene(mesh);
                    fit = new(mesh, request);
                }
                else fitEvent = Controller.RefitDone(null);
            }
            if (output.Press)
            {
                if (RefitRetired) return false;
                refitScene = null;
                if (!MotionDriver.UseAction(2)) output = output with { Event = "refused" };
            }
            else if (!Controller.Active && refitScene != null)
                ClearFit();
            if (fitEvent != null && output.Event != null) trace.Refit(fitEvent);
            if (output.Outcome != TransferOutcome.None || output.Event == "expired")
                Svc.Log.Information("Ground transfer {Outcome}: takeoff {Index}, kind {Kind}, position {Position}",
                    output.Event == "expired" ? "expired" : output.Outcome.ToString(), route.Index, transfer.Plan.Kind, frame.Position);
        }
        if (!trace.ManualActive)
            trace.Frame(frame.Timestamp, frame.Seconds, frame.Position, output.Event ?? fitEvent ??
                (traced?.Plan.LedgeJump == true && frame.Jumping ? "jumping" : null), output.Press);
        return true;
    }

    private void ClearFit()
    {
        fit?.Dispose();
        fit = null;
        refitScene = null;
    }

    internal void Reset()
    {
        ClearFit();
        Controller.Reset();
        traced = sprinted = null;
        sprintWait = default;
        trace.End();
    }

    public void Dispose() => Reset();
}
