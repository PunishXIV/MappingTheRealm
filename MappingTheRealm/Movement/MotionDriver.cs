using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using System;
using System.Numerics;
using MappingTheRealm.Navigation.Terrain;

namespace MappingTheRealm.Navigation.Movement;

internal sealed class MotionDriver : IDisposable
{
    private readonly ClientControls controls = new();
    private DateTime takeoffAfter;
    private DateTime diveAfter;
    private int diveAttempts;
    private static unsafe delegate* unmanaged<void*, byte> dive;

    internal bool UserInput => controls.UserInput;
    internal (Vector3 Target, float Scale, bool Walking) RecordedInput => controls.RecordedInput;
    internal void RestoreWalking() => controls.RestoreWalking();
    internal void Idle(Vector3 position) => controls.Release(position);

    internal void Apply(Vector3 position, Vector3 target, WalkToggle walk, bool enabled, bool allowTakeoff,
        float groundInputScale = 1f, bool allowCameraAlignment = true)
    {
        controls.BeginFrame(target, enabled, walk, groundInputScale);
        if (allowTakeoff && target.Y > position.Y &&
            !Svc.Condition[ConditionFlag.InFlight] && !Svc.Condition[ConditionFlag.Diving])
        {
            if (!Svc.Condition[ConditionFlag.Mounted])
            {
                controls.SuspendMovement();
                return;
            }
            TakeOff();
        }
        controls.Aim(target - position, allowCameraAlignment);
    }

    internal static unsafe bool UseAction(uint id)
    {
        var actions = ActionManager.Instance();
        return actions != null && actions->UseAction(ActionType.GeneralAction, id);
    }

    private unsafe void TakeOff()
    {
        if (DateTime.Now < takeoffAfter || Svc.Condition[ConditionFlag.Diving]) return;
        var actions = ActionManager.Instance();
        if (actions == null || actions->GetActionStatus(ActionType.GeneralAction, 2) != 0) return;
        actions->UseAction(ActionType.GeneralAction, 2);
        takeoffAfter = DateTime.Now.AddMilliseconds(100);
    }

    internal bool DivePending => diveAttempts != 0 && DateTime.Now < diveAfter;

    internal void ResetDive()
    {
        diveAttempts = 0;
        diveAfter = default;
    }

    internal unsafe bool TryDive(Vector3 position)
    {
        if (DateTime.Now < diveAfter)
            return true;
        if (diveAttempts >= 3)
        {
            Svc.Log.Error($"Dive failed at {position}");
            return false;
        }
        if (dive == null && Svc.SigScanner.TryScanText(Signatures.TryDive, out var address))
            dive = (delegate* unmanaged<void*, byte>)address;
        var control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control.Instance();
        if (dive == null || control == null)
        {
            Svc.Log.Error("Dive not possible: TryDive not found");
            return false;
        }
        ++diveAttempts;
        var accepted = dive((byte*)control + 0x70B0) != 0;
        diveAfter = DateTime.Now.AddSeconds(accepted ? 5 : 1.5);
        Svc.Log.Information($"Dive try {diveAttempts} at {position}: {(accepted ? "accepted" : "refused")}");
        return true;
    }

    public void Dispose() => controls.Dispose();
}
