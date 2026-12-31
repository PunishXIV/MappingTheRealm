using System;

namespace MappingTheRealm.Navigation;

internal sealed class ColliderChecks
{
    internal const string Timer = "timer", Switch = "switch", GroundMesh = "ground mesh";

    private static readonly TimeSpan FirstRepeat = TimeSpan.FromSeconds(0.1);
    private static readonly TimeSpan NextRepeat = TimeSpan.FromSeconds(0.5);
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(0.25);
    private const int Repeats = 10;

    private DateTime due = DateTime.MaxValue, resume, last;
    private string reason = "";
    private int repeats;

    internal bool Requested { get; private set; }

    internal void Request(string why, DateTime now, bool switched)
    {
        if (due == DateTime.MaxValue && now - last < Pause && !switched) return;
        if (due > now + FirstRepeat) (due, reason, repeats) = (now, why, 0);
        Requested = true;
    }

    internal bool Pending(DateTime now) => Requested && due <= now + FirstRepeat;

    internal string? Due(DateTime now, bool switched, bool ground, DateTime timer) =>
        now >= due ? reason :
        due <= now + FirstRepeat ? null :
        now >= resume && switched ? Switch :
        now >= resume && ground ? GroundMesh :
        now >= timer ? Timer : null;

    internal double? Begin(DateTime now, string trigger)
    {
        var seconds = (now - last).TotalSeconds;
        last = now;
        resume = now + Pause;
        if (trigger == Timer) return null;
        if (due > now) (reason, repeats) = (trigger, 0);
        due = DateTime.MaxValue;
        return seconds;
    }

    internal void Finish(DateTime now, string trigger, bool unsettled)
    {
        if (trigger == Timer) return;
        if (unsettled && repeats < Repeats)
            due = now + (repeats++ == 0 ? FirstRepeat : NextRepeat);
        else
            Requested = false;
    }

    internal void Hold(DateTime until, string trigger)
    {
        if (trigger == Timer) return;
        due = resume = until;
        (reason, repeats) = (trigger, 0);
        Requested = false;
    }

    internal void Reset()
    {
        (due, resume, last, reason, repeats) = (DateTime.MaxValue, default, default, "", 0);
        Requested = false;
    }
}
