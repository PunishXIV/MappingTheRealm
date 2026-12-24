using Dalamud.Game.Config;
using Dalamud.Hooking;
using Dalamud.Utility.Signatures;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Numerics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using Camera = FFXIVClientStructs.FFXIV.Client.Game.Camera;

namespace MappingTheRealm.Navigation.Movement;

internal sealed unsafe class ClientControls : IDisposable
{
    [StructLayout(LayoutKind.Sequential, Size = 24)]
    private struct FlightAxes
    {
        public float Forward;
        public float Left;
        public float Up;
    }

    private delegate bool InputGate(void* controller);
    private delegate void ReadGround(void* controller, float* left, float* forward, float* turn,
        byte* strafe, byte* flags, byte additive);
    private delegate void ReadFlight(void* controller, FlightAxes* axes);
    private delegate void ReadCamera(Camera* view, int mode, float horizontal, float vertical);

    [Signature(Signatures.ReadCameraInput, DetourName = nameof(AdjustCamera))]
    private Hook<ReadCamera> camera = null!;
    [Signature(Signatures.ReadWalkInput, DetourName = nameof(AdjustGround))]
    private Hook<ReadGround> ground = null!;
    [Signature(Signatures.ReadFlyInput, DetourName = nameof(AdjustFlight))]
    private Hook<ReadFlight> flight = null!;

    private readonly ShutdownPlan shutdown = new();
    private readonly InputGate canMove;
    private readonly InputGate canTurn;
    private bool cameraRelative;
    private enum ControlState { Driving, Releasing, Released }
    private ControlState state;
    private bool? savedWalk;
    private Vector3 destination;
    private float groundInputScale;
    private float yaw, pitch;

    internal bool UserInput { get; private set; }
    internal (Vector3 Target, float Scale, bool Walking) RecordedInput
    {
        get
        {
            var control = Control.Instance();
            return (destination, state == ControlState.Driving ? groundInputScale : 0, control != null && control->IsWalking);
        }
    }

    internal ClientControls()
    {
        canMove = Marshal.GetDelegateForFunctionPointer<InputGate>(Svc.SigScanner.ScanText(Signatures.CanMove));
        canTurn = Marshal.GetDelegateForFunctionPointer<InputGate>(Svc.SigScanner.ScanText(Signatures.CanTurn));
        shutdown.Append(() => camera?.Dispose());
        shutdown.Append(() => ground?.Dispose());
        shutdown.Append(() => flight?.Dispose());
        try
        {
            Svc.Hook.InitializeFromAttributes(this);
            ReadMode();
            shutdown.Prepend(RestoreWalking);
            shutdown.Prepend(() => Svc.GameConfig.UiControlChanged -= OnControlChange);
            Svc.GameConfig.UiControlChanged += OnControlChange;
        }
        catch (Exception error)
        {
            shutdown.Rollback(error);
            throw;
        }
    }

    internal void BeginFrame(Vector3 target, bool enabled, WalkToggle walk, float inputScale = 1f)
    {
        state = ControlState.Driving;
        var ui = UIModule.Instance();
        var timers = ui == null ? null : ui->GetInputTimerModule();
        if (timers != null)
        {
            timers->AfkTimer = 0;
            timers->ContentInputTimer = 0;
            timers->InputTimer = 0;
        }

        destination = target;
        groundInputScale = inputScale;
        SetMovement(enabled);
        if (walk != WalkToggle.Leave) Walk(walk == WalkToggle.On);
    }

    internal void SuspendMovement() => SetMovement(false);

    private void SetMovement(bool enabled)
    {
        if (!enabled) UserInput = false;
        Toggle(ground, enabled);
        Toggle(flight, enabled);
    }

    internal void Aim(Vector3 direction, bool allowCameraAlignment)
    {
        yaw = MathF.Atan2(direction.X, direction.Z) + MathF.PI;
        var settings = NavigationPreferences.Current.Movement;
        pitch = settings.CameraPitch * (MathF.PI / 180);
        Toggle(camera, allowCameraAlignment && settings.AlignCamera);
    }

    internal void Release(Vector3 position)
    {
        if (state == ControlState.Released)
        {
            destination = position;
            UserInput = false;
            return;
        }

        state = ControlState.Releasing;
        destination = position;
        UserInput = false;
        RestoreWalking();
        Exception? failure = null;
        Disable(camera, ref failure);
        Disable(ground, ref failure);
        Disable(flight, ref failure);
        if (failure != null) ExceptionDispatchInfo.Throw(failure);
        state = ControlState.Released;
    }

    private static void Disable<T>(Hook<T> hook, ref Exception? failure) where T : Delegate
    {
        try { Toggle(hook, false); }
        catch (Exception error) { failure = failure == null ? error : new AggregateException(failure, error); }
    }

    private static void Toggle<T>(Hook<T> hook, bool enabled) where T : Delegate
    {
        if (hook.IsEnabled == enabled) return;
        if (enabled) hook.Enable();
        else hook.Disable();
    }

    private void Walk(bool value)
    {
        var control = Control.Instance();
        if (control == null) return;
        savedWalk ??= control->IsWalking;
        control->IsWalking = value;
    }

    internal void RestoreWalking()
    {
        if (savedWalk is not { } prior) return;
        var control = Control.Instance();
        if (control != null) control->IsWalking = prior;
        savedWalk = null;
    }

    private void OnControlChange(object? sender, ConfigChangeEvent change) => ReadMode();

    private void ReadMode() =>
        cameraRelative = Svc.GameConfig.UiControl.TryGetUInt("MoveMode", out var mode) && mode == 1;

    private SteeringInput? Resolve(bool flying)
    {
        if (Svc.Objects.LocalPlayer is not { } player) return null;
        var offset = destination - player.Position;
        var fineApproach = !flying && groundInputScale < 1;
        var precision = fineApproach ? GroundRoute.FacingArrivalTolerance : 0.01f;
        var distanceSquared = fineApproach ? offset.X * offset.X + offset.Z * offset.Z : offset.LengthSquared();
        if (distanceSquared <= precision * precision) return null;
        if (!cameraRelative) return SteeringInput.Project(offset, player.Rotation, flying);
        var manager = CameraManager.Instance();
        var active = manager == null ? null : manager->GetActiveCamera();
        if (active == null) return null;
        return SteeringInput.Project(offset, active->DirH + MathF.PI, flying);
    }

    private void AdjustGround(void* controller, float* left, float* forward, float* turn, byte* strafe, byte* flags, byte additive)
    {
        ground.Original(controller, left, forward, turn, strafe, flags, additive);
        if (state != ControlState.Driving) return;
        UserInput = *left != 0 || *forward != 0;
        if (additive != 0 || !canMove(controller) || !canTurn(controller) || UserInput) return;
        if (Resolve(false) is not { } input) return;
        *left = input.Left * groundInputScale;
        *forward = input.Forward * groundInputScale;
    }

    private void AdjustFlight(void* controller, FlightAxes* axes)
    {
        flight.Original(controller, axes);
        if (state != ControlState.Driving) return;
        UserInput = axes->Forward != 0 || axes->Left != 0 || axes->Up != 0;
        if (UserInput || Resolve(true) is not { } input) return;
        axes->Left = input.Left;
        axes->Forward = input.Forward;
        axes->Up = input.Up;
    }

    private void AdjustCamera(Camera* view, int mode, float horizontal, float vertical)
    {
        camera.Original(view, mode, horizontal, vertical);
        if (mode != 0 || state != ControlState.Driving || view == null) return;
        var framework = Framework.Instance();
        if (framework == null) return;
        var elapsed = framework->FrameDeltaTime;
        var turnTime = elapsed * NavigationPreferences.Current.Movement.CameraRate;
        view->InputDeltaH = SteeringInput.CameraStep(yaw, view->DirH, turnTime);
        view->InputDeltaV = SteeringInput.CameraStep(pitch, view->DirV, turnTime);
    }

    public void Dispose() => shutdown.Dispose();
}
