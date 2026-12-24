using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Ground;
using System.Numerics;

namespace MappingTheRealm.Navigation.Movement;

internal sealed class ProgressWatch
{
    private StallTimer stall, wedged;
    private float wrongLevelSeconds;
    private OffLevelWatch takeoff;

    internal void ResetLevel()
    {
        wrongLevelSeconds = 0;
        takeoff.Reset();
    }

    internal void Accept(RouteCursor previous, bool retry) => stall.Accept(previous, retry);

    internal void ResetStall()
    {
        stall.Reset();
        wedged.Reset();
    }

    internal bool Wedged(RouteCursor route, in MotionFrame frame, Vector3? previous, bool riding)
    {
        if (route is { GroundLeg: true, HasTransfers: true, CanRetry: true, AllowStallRetry: true } && !frame.Jumping &&
            NavigationPreferences.Current.Movement.RetryOnStall && previous is { } last)
            return wedged.Observe(frame.Position, last, frame.Delta, 0.05f, 1500, route[0].Type, riding);
        wedged.Reset();
        return false;
    }

    internal bool WrongLevel(RouteCursor route, in MotionFrame frame, bool free)
    {
        if (free && route.GroundLeg && route.Count > 1 &&
            route[0].Transfer is { Plan.Kind: not TransferKind.Drop } && !frame.Jumping)
        {
            if (takeoff.Update(frame.Position, route[0].Position, frame.Seconds))
            {
                Svc.Log.Information("Off level at takeoff {Index}: position {Position}, takeoff {Takeoff}",
                    route.Index, frame.Position, route[0].Position);
                return true;
            }
        }
        else takeoff.Reset();

        if (free && route.IsGround && route.HasTransfers && route.Count == 1 &&
            GroundTransferController.OffLevelNearWaypoint(frame.Position, route[0].Position, 1.5f, true))
            wrongLevelSeconds += frame.Seconds;
        else
            wrongLevelSeconds = 0;
        return wrongLevelSeconds >= 1;
    }

    internal bool Stalled(in MotionFrame frame, Vector3? previous, WaypointKind next, bool riding)
    {
        var settings = NavigationPreferences.Current.Movement;
        if (!settings.StopOnStall || previous is not { } last) return false;
        return stall.Observe(frame.Position, last, frame.Delta, settings.MinimumSpeed, settings.StallTimeoutMs, next, riding);
    }
}
