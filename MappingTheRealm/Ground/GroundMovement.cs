using System;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;

namespace MappingTheRealm.Navigation.Terrain;

public sealed class GroundMovement
{
    public static readonly GroundMovement Live = new();
    private double _meanDelta;
    private volatile float _frameRate;
    private volatile float _runSpeed = 6f;

    private volatile float _dropLimit = 9;
    internal float DropLimit => _dropLimit;
    internal string DropLimitText => DropLimit switch { float.PositiveInfinity => "No HP limit", var limit => $"{limit:F1} m" };

    public FrameTimeRing Frames { get; } = new();
    public float RunSpeed => _runSpeed;
    public float[] Rates() => GroundMovementMath.Rates(_frameRate);

    internal static unsafe bool SprintReady()
    {
        var actions = ActionManager.Instance();
        return actions != null && actions->GetActionStatus(ActionType.GeneralAction, 4) == 0;
    }

    internal static unsafe float SprintCooldown()
    {
        var actions = ActionManager.Instance();
        if (actions == null || !actions->IsRecastTimerActive(ActionType.GeneralAction, 4)) return 0;
        var remaining = actions->GetRecastTime(ActionType.GeneralAction, 4) -
            actions->GetRecastTimeElapsed(ActionType.GeneralAction, 4);
        return float.IsFinite(remaining) && remaining > 0 ? remaining : 0;
    }

    public void Update(IFramework framework) => Observe(framework.UpdateDelta);

    internal unsafe void Observe(TimeSpan delta)
    {
        var seconds = delta.TotalSeconds;
        Frames.Add((float)seconds);
        _meanDelta = GroundMovementMath.NextMeanDelta(_meanDelta, seconds);
        if (_meanDelta > 0)
            _frameRate = (float)(1 / _meanDelta);

        var settings = NavigationPreferences.Current.Ground;
        var local = Svc.Objects.LocalPlayer;
        _dropLimit = Movement.FallObservation.DropLimit(local?.CurrentHp ?? 0, local?.MaxHp ?? 0,
            Svc.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.InCombat],
            settings.AutomaticDropLimit ? null : settings.MaxDrop);
        var player = Control.GetLocalPlayer();
        if (player is not null)
            _runSpeed = GroundMovementMath.RunSpeed(player->HasStatus(50));
    }
}
