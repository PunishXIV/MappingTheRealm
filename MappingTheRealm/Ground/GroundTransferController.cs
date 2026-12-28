using System;
using System.Globalization;
using System.Numerics;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Transfers;

namespace MappingTheRealm.Navigation.Terrain;

public enum TransferOutcome { None, Landed, FellBack, OffLevel, Failed }
internal enum DropProgress { None, Recovering, Landed, Missed }
public enum WalkToggle { Leave, On, Off }
public readonly record struct TransferRefit(Vector3 Standing, Vector3 Takeoff, Vector3 Landing, Vector2 Direction, float Rest);
public readonly record struct TransferFrame(bool Active, Vector3 Aim, WalkToggle Walk, bool Press,
    TransferRefit? Refit, TransferOutcome Outcome, string? Event, bool FineApproach = false);

internal struct OffLevelWatch
{
    private float _bestHorizontal, _bestHeight;
    private double _seconds;
    private bool _watching;

    public bool Update(Vector3 position, Vector3 takeoff, float dt)
    {
        var horizontal = Vector2.Distance(new(position.X, position.Z), new(takeoff.X, takeoff.Z));
        var height = MathF.Abs(position.Y - takeoff.Y);
        if (horizontal > 3 || height <= 1)
        {
            Reset();
            return false;
        }
        if (!_watching)
        {
            _bestHorizontal = horizontal;
            _bestHeight = height;
            _watching = true;
            return false;
        }
        var progress = false;
        if (horizontal < _bestHorizontal - 0.1f)
        {
            _bestHorizontal = horizontal;
            progress = true;
        }
        if (height < _bestHeight - 0.1f)
        {
            _bestHeight = height;
            progress = true;
        }
        _seconds = progress ? 0 : _seconds + dt;
        return _seconds >= 1.5;
    }

    public void Reset()
    {
        _watching = false;
        _seconds = 0;
    }
}

public sealed class GroundTransferController
{
    private static readonly float NearApex = new JumpPhysics().Apex - BodyQueries.FringeSag;
    private const float MovingPressShort = 0.03f;
    private const float SprintPressSpeed = 7.4f;
    private static readonly float WindUp = new JumpPhysics().WindUp;
    private GroundTransfer? _current;
    private GroundTransfer? _expired;
    private JumpPlan _plan;
    private Vector3 _last;
    private bool _haveLast, _linedUp, _settled, _backing, _refitRequested, _pressed, _airborneSeen, _risen;
    private bool _canDeferLaunch;
    private int _still, _grounded;
    private float _bestShortfall, _touchdownSeconds;
    private float _runUpTime, _running, _blocked, _lastSpeed, _sincePress = -1, _launchY, _missedLandingSeconds;
    private Vector3 _heavyDropTakeoff, _heavyDropLanding;
    private GroundTransfer? _heavyDrop;
    private bool _heavyDropAirborne;
    private float _heavyLandingWait, _heavyLastY, _heavyStill;

    public bool Active => _current != null;
    internal bool JumpPressed => _sincePress >= 0;
    public bool SprintOn { get; set; }
    public bool Expired => _expired != null;
    public bool IsExpired(GroundTransfer? transfer) => transfer != null && ReferenceEquals(_expired, transfer);
    public JumpPlan Plan => _plan;
    public Vector3 HeavyLandingAim => _heavyDropLanding;
    public bool HeavyDropInFlight => _heavyDrop != null && _heavyDropAirborne;
    internal bool TrackingLanding => _heavyDrop != null;

    public static bool FinalHeightMatches(bool routeHasJump, Vector3 position, Vector3 destination) =>
        !routeHasJump || MathF.Abs(position.Y - destination.Y) <= 1.5f;

    public static bool OffLevelNearWaypoint(Vector3 position, Vector3 waypoint, float heightTolerance, bool belowOnly) =>
        Vector2.Distance(new(position.X, position.Z), new(waypoint.X, waypoint.Z)) <= 0.5f &&
        (belowOnly ? position.Y < waypoint.Y - heightTolerance : MathF.Abs(position.Y - waypoint.Y) > heightTolerance);

    public void Reset()
    {
        _current = null;
        _expired = null;
        _haveLast = _linedUp = _settled = _backing = _refitRequested = _pressed = _airborneSeen = _risen = false;
        _canDeferLaunch = false;
        _still = _grounded = 0;
        _bestShortfall = _touchdownSeconds = 0;
        _runUpTime = _running = _blocked = _lastSpeed = 0;
        _sincePress = -1;
        _launchY = _missedLandingSeconds = 0;
        _heavyDrop = null;
        _heavyDropAirborne = false;
        _heavyLandingWait = _heavyStill = 0;
    }

    internal DropProgress TrackHeavyDrop(Vector3 position, float dt, bool isJumping, GroundTransfer? drop, Vector3 takeoff, Vector3 landing,
        out GroundTransfer? finished)
    {
        finished = null;
        if (_heavyLandingWait > 0)
        {
            _heavyLandingWait = MathF.Max(0, _heavyLandingWait - dt);
            if (_heavyLandingWait > 0) return DropProgress.Recovering;
            finished = _heavyDrop;
            _heavyDrop = null;
            return DropProgress.Landed;
        }
        if (_heavyDrop == null && drop is { Plan.Kind: TransferKind.Drop } && takeoff.Y - landing.Y >= 10 &&
            MathF.Abs(position.Y - takeoff.Y) < 1 &&
            Vector2.Distance(new(position.X, position.Z), new(takeoff.X, takeoff.Z)) < 3)
        {
            _heavyDropTakeoff = takeoff;
            _heavyDropLanding = landing;
            _heavyDrop = drop;
            _heavyLastY = position.Y;
        }
        if (_heavyDrop == null)
            return DropProgress.None;
        _heavyDropAirborne |= isJumping || position.Y < _heavyDropTakeoff.Y - 1;
        if (_heavyDropAirborne && !isJumping && MathF.Abs(position.Y - _heavyDropLanding.Y) <= 0.5f)
        {
            _heavyDropAirborne = false;
            _heavyStill = 0;
            _heavyLandingWait = 2f;
            return DropProgress.Recovering;
        }
        _heavyStill = _heavyDropAirborne && !isJumping && MathF.Abs(position.Y - _heavyLastY) < 0.01f
            ? _heavyStill + dt : 0;
        _heavyLastY = position.Y;
        if (_heavyStill >= 0.2f)
        {
            finished = _heavyDrop;
            _heavyDrop = null;
            _heavyDropAirborne = false;
            _heavyStill = 0;
            return DropProgress.Missed;
        }
        return DropProgress.None;
    }

    public string RefitDone(JumpPlan? plan, float rate = 0, float landingRate = -1)
    {
        _refitRequested = false;
        _settled = true;
        _canDeferLaunch = plan.HasValue && rate * WindUp > 1;
        if (plan is { } fitted)
        {
            _plan = fitted with { Sprint = _plan.Sprint };
            var text = string.Create(CultureInfo.InvariantCulture,
                $"refit {fitted.Rest:F3} {fitted.Direction.X:F5} {fitted.Direction.Y:F5} {fitted.LandingError:F2} {rate:F0}");
            return landingRate >= 0 ? text + " " + landingRate.ToString("F2", CultureInfo.InvariantCulture) : text;
        }
        return "settled";
    }

    public TransferFrame Update(Vector3 position, float dt, bool isJumping, GroundTransfer? transfer,
        Vector3 takeoff, Vector3 landing, Vector3 ordinaryAim)
    {
        if (transfer?.Plan.Kind == TransferKind.Drop)
            return new(false, ordinaryAim, WalkToggle.Leave, false, null, TransferOutcome.None, null);
        var previous = _last;
        var hadPrevious = _haveLast;
        _last = position;
        _haveLast = true;
        if (transfer is null)
            return new(false, ordinaryAim, WalkToggle.Leave, false, null, TransferOutcome.None, null);
        if (ReferenceEquals(_expired, transfer))
            return new(false, ordinaryAim, WalkToggle.Leave, false, null, TransferOutcome.None, null);
        var here = new Vector2(position.X, position.Z);
        var at = new Vector2(takeoff.X, takeoff.Z);
        if (!ReferenceEquals(_current, transfer))
        {
            if (Vector2.Distance(here, at) > 3)
                return new(false, ordinaryAim, WalkToggle.Leave, false, null, TransferOutcome.None, null);
            if (MathF.Abs(position.Y - takeoff.Y) > 1)
                return new(false, ordinaryAim, WalkToggle.Leave, false, null, TransferOutcome.None, null);
            Reset();
            _current = transfer;
            _plan = transfer.Plan;
            _last = position;
            _haveLast = true;
        }
        if (_sincePress < 0 && (_runUpTime += dt) >= 10)
            return Finish(TransferOutcome.Failed, position, WalkToggle.Leave, "run-up timed out");
        if (_plan.Sprint && !SprintOn && _sincePress < 0)
            return Finish(TransferOutcome.Failed, position, WalkToggle.Leave, "no sprint");
        if (_sincePress >= 0)
        {
            _sincePress += dt;
            if (_sincePress < WindUp)
                _launchY = position.Y;
            else
                _risen |= position.Y > _launchY + 0.05f;
            if (isJumping)
                _airborneSeen = true;
            if (!_airborneSeen && _sincePress >= 1)
                return Finish(TransferOutcome.Failed, position, WalkToggle.Leave, "no takeoff");
            _grounded = _airborneSeen && !isJumping ? _grounded + 1 : 0;
            if (_sincePress >= 0.5f)
            {
                var horizontalError = Vector2.Distance(here, new(landing.X, landing.Z));
                var descending = landing.Y < takeoff.Y - 0.5f;
                var aboveLanding = descending && position.Y > landing.Y + 1f;
                var missedDescent = aboveLanding || descending && horizontalError > 1.5f;
                var climbing = landing.Y - takeoff.Y >= 0.5f;
                if (climbing && _grounded > 0 && MathF.Abs(position.Y - landing.Y) < 0.5f)
                    return SettleClimb(position, previous, landing, horizontalError, dt);
                _touchdownSeconds = 0;
                if (!climbing && _grounded >= 3 && !missedDescent && (transfer.Tile < 0
                    ? position.Y >= landing.Y - 1f && horizontalError <= 1.5f
                    : landing.Y - position.Y < 0.5f))
                    return Finish(TransferOutcome.Landed, position, WalkToggle.Leave, "landed");
                _missedLandingSeconds = _grounded > 0 && aboveLanding && hadPrevious &&
                    MathF.Abs(position.Y - previous.Y) < 0.01f ? _missedLandingSeconds + dt : 0;
                if (_grounded >= 3 && _missedLandingSeconds >= 0.2f)
                    return Finish(TransferOutcome.OffLevel, position, WalkToggle.Leave, "missed descent");
                if (_grounded >= 1 && climbing && MathF.Abs(position.Y - takeoff.Y) <= 0.3f)
                    return Finish(TransferOutcome.FellBack, position, WalkToggle.Leave, "fell back");
                if (_sincePress > 3)
                {
                    if (_sincePress <= 20 && (isJumping || _grounded < 3 || hadPrevious && MathF.Abs(position.Y - previous.Y) >= 0.002f))
                        return new(true, position, WalkToggle.Leave, false, null, TransferOutcome.None, null);
                    if (landing.Y - position.Y > 1)
                        return Finish(TransferOutcome.OffLevel, position, WalkToggle.Leave, "off level");
                    if (transfer.Tile < 0)
                        return Finish(TransferOutcome.Failed, position, WalkToggle.Leave, "missed");
                    _expired = transfer;
                    _current = null;
                    _sincePress = -1;
                    return new(false, ordinaryAim, WalkToggle.Leave, false, null, TransferOutcome.None, "expired");
                }
            }
            if (_sincePress >= 0)
                return new(true, _risen && (!isJumping || hadPrevious && MathF.Abs(position.Y - previous.Y) < 0.002f ||
                    transfer.Plan.StandingDistance.HasValue && Vector2.Dot(here - new Vector2(landing.X, landing.Z), _plan.Direction) >= 0)
                    ? position
                    : !_risen && _plan.Kind == TransferKind.StandingJump
                        ? new(position.X + _plan.Direction.X, takeoff.Y, position.Z + _plan.Direction.Y)
                        : FlightAim(position, takeoff, landing),
                    WalkToggle.Leave, false, null, TransferOutcome.None, null);
        }
        var dir = _plan.Direction;
        var along = Vector2.Dot(here - at, dir);
        if (_pressed)
            return new(true, FlightAim(position, takeoff, landing), WalkToggle.Leave, false, null, TransferOutcome.None, null);
        if (!isJumping && MathF.Abs(position.Y - takeoff.Y) > 1)
        {
            Reset();
            return new(false, ordinaryAim, WalkToggle.Leave, false, null, TransferOutcome.None, null);
        }
        if (_plan.Kind is TransferKind.Jump or TransferKind.WalkJump)
        {
            var speed = hadPrevious && dt > 0 ? Vector2.Dot(here - new Vector2(previous.X, previous.Z), dir) / dt : 0;
            var wasMoving = _lastSpeed >= 1;
            _lastSpeed = speed;
            if (along >= -MovingPressShort || _backing)
                _blocked = 0;
            var walk = _plan.Kind == TransferKind.WalkJump && Vector2.Distance(here, at) <= 1.5f
                ? WalkToggle.On : _plan.Kind == TransferKind.Jump ? WalkToggle.Off : WalkToggle.Leave;
            var start = at - dir * TransferGenerator.RunUp;
            if (_plan.Sprint && !_backing && !isJumping && speed >= SprintPressSpeed &&
                landing.Y > takeoff.Y && previous.Y > position.Y && along < 0 &&
                along + MathF.Min(speed * dt, JumpPhysics.SprintSpeed / 30) >= 0)
                return Press(position, landing, walk);
            if (along >= -MovingPressShort && !_backing)
            {
                if (!isJumping && (along >= 0 && speed >= (_plan.Sprint ? SprintPressSpeed : 1) ||
                    !_plan.Sprint && along < 0 && wasMoving && speed < 1))
                    return Press(position, landing, walk);
                if (isJumping || speed < 1 || along >= 0)
                {
                    _backing = true;
                    return AlignRunUp(here, start, takeoff.Y, dir, walk, "backing");
                }
            }
            if (_backing)
            {
                if (Vector2.Distance(here, start) > 0.15f)
                    return AlignRunUp(here, start, takeoff.Y, dir, walk);
                _backing = false;
                _linedUp = true;
            }
            _blocked = !_backing && along < -MovingPressShort && Vector2.Distance(here, at) <= 0.15f &&
                hadPrevious && Vector3.DistanceSquared(position, previous) < 1e-4f ? _blocked + dt : 0;
            if (_blocked >= 0.5f)
                return Finish(TransferOutcome.Failed, position, walk, "blocked");
            var off = MathF.Abs((here.X - at.X) * dir.Y - (here.Y - at.Y) * dir.X);
            if (off <= 0.15f || Vector2.Distance(here, start) <= 0.15f)
                _linedUp = true;
            if (!_linedUp)
                return AlignRunUp(here, start, takeoff.Y, dir, walk);
            var aim = DirectionAim(here, at, takeoff.Y, dir);
            return new(true, aim, walk, false, null, TransferOutcome.None, null);
        }
        var shortRunUp = transfer.Plan.Rest > 0 && !transfer.Plan.StandingDistance.HasValue &&
            landing.Y - takeoff.Y >= NearApex;
        var precise = transfer.Plan.StandingDistance.HasValue || shortRunUp;
        const float positioningError = 0.01f;
        var stop = at - dir * (_plan.StandingDistance ?? (precise ? _plan.Rest : _plan.Rest + 0.1f));
        var stopAim = new Vector3(stop.X, takeoff.Y, stop.Y);
        if (!_settled)
        {
            var walk = Vector2.Distance(here, stop) <= 1.5f ? WalkToggle.On : WalkToggle.Leave;
            var tolerance = precise ? positioningError : 0.1f;
            if (Vector2.Distance(here, stop) > tolerance && !_refitRequested)
            {
                _still = 0;
                return new(true, stopAim, walk, false, null, TransferOutcome.None, null, precise);
            }
            _still = hadPrevious && Vector3.DistanceSquared(position, previous) < 1e-4f ? _still + 1 : 0;
            if (_still < 3 || _refitRequested)
                return new(true, position, walk, false, null, TransferOutcome.None, null);
            _refitRequested = true;
            return new(true, position, walk, false,
                new(position, takeoff, landing, dir, _plan.Rest), TransferOutcome.None, "refit");
        }
        if (_canDeferLaunch && _running == 0 && dt >= WindUp && hadPrevious &&
            Vector3.DistanceSquared(position, previous) < 1e-4f)
        {
            _canDeferLaunch = false;
            return new(true, position, WalkToggle.Leave, false, null, TransferOutcome.None, null);
        }
        if (_plan.Rest <= 0 || 30 * _running >= TransferGenerator.PressSpeed(_plan.Rest) ||
            along >= (shortRunUp ? positioningError : 0))
            return Press(position, landing, WalkToggle.Off);
        _running += dt;
        var runAim = here + dir;
        return new(true, new(runAim.X, takeoff.Y, runAim.Y), WalkToggle.Off, false, null, TransferOutcome.None, null);
    }

    private TransferFrame SettleClimb(Vector3 position, Vector3 previous, Vector3 landing, float error, float dt)
    {
        var remaining = new Vector2(landing.X - position.X, landing.Z - position.Z);
        var shortfall = Vector2.Dot(remaining, _plan.Direction);
        var movement = new Vector2(position.X - previous.X, position.Z - previous.Z);
        var retreating = Vector2.Dot(movement, _plan.Direction) < -0.1f * dt;
        var settled = movement.LengthSquared() <= 0.002f * 0.002f &&
            (error <= 0.2f || shortfall < 0 && error <= 0.8f &&
                (remaining - shortfall * _plan.Direction).LengthSquared() <= 0.2f * 0.2f);
        _bestShortfall = _touchdownSeconds == 0 ? shortfall : MathF.Min(_bestShortfall, shortfall);
        _touchdownSeconds += dt;

        if (_grounded >= 3)
        {
            if (shortfall - _bestShortfall > 0.12f)
                return Finish(TransferOutcome.FellBack, position, WalkToggle.Leave, "sliding back");
            if (!retreating && (settled || error <= 0.4f && shortfall <= 0.12f))
                return Finish(TransferOutcome.Landed, position, WalkToggle.Leave, "landed");
            if (_touchdownSeconds >= 0.4f)
                return Finish(TransferOutcome.Failed, position, WalkToggle.Leave, "unstable landing");
        }

        var aim = !settled && shortfall > 0.12f && error <= 0.75f ? landing : position;
        return new(true, aim, WalkToggle.Leave, false, null, TransferOutcome.None, null);
    }

    private static TransferFrame AlignRunUp(Vector2 here, Vector2 start, float y, Vector2 direction, WalkToggle walk, string? reason = null)
    {
        var fine = Vector2.DistanceSquared(here, start) <= 0.5f * 0.5f;
        var aim = fine ? new Vector3(start.X, y, start.Y) : DirectionAim(here, start, y, direction);
        return new(true, aim, fine ? WalkToggle.On : walk, false, null, TransferOutcome.None, reason, fine);
    }

    private static Vector3 DirectionAim(Vector2 here, Vector2 target, float y, Vector2 planDirection)
    {
        var toward = target - here;
        var direction = toward.LengthSquared() < 1e-6f ? planDirection : Vector2.Normalize(toward);
        return new(here.X + direction.X, y, here.Y + direction.Y);
    }

    private static Vector3 FlightAim(Vector3 position, Vector3 takeoff, Vector3 landing)
    {
        var here = new Vector2(position.X, position.Z);
        var at = new Vector2(takeoff.X, takeoff.Z);
        var leg = new Vector2(landing.X - takeoff.X, landing.Z - takeoff.Z);
        var length = leg.Length();
        if (length < 1e-4f)
            return landing;
        var along = Vector2.Dot(here - at, leg) / length;
        if (Vector2.Distance(here, at) > 0.1f && along < 0)
            return takeoff;
        var aim = at + leg * (MathF.Min(length, MathF.Max(0, along) + 1) / length);
        return new(aim.X, landing.Y, aim.Y);
    }

    private TransferFrame Press(Vector3 position, Vector3 landing, WalkToggle walk)
    {
        _pressed = true;
        _sincePress = 0;
        _launchY = position.Y;
        _grounded = 0;
        return new(true, new(position.X + _plan.Direction.X, landing.Y, position.Z + _plan.Direction.Y),
            walk, true, null, TransferOutcome.None, "pressed");
    }

    private TransferFrame Finish(TransferOutcome outcome, Vector3 position, WalkToggle walk, string? eventName)
    {
        Reset();
        return new(false, position, walk, false, null, outcome, eventName);
    }
}
