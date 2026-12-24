using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Movement;

internal struct FallObservation
{
    internal static double EstimateFraction(float yalms)
    {
        if (!float.IsFinite(yalms) || yalms < 10) return 0;
        var excess = Math.Min(1, (yalms - 10d) / 20d);
        return 0.10 + 0.90 * excess * excess;
    }

    internal static float DropLimit(uint hp, uint maximum, bool inCombat, float? manualCap = null)
    {
        var cap = manualCap is not float limit ? float.PositiveInfinity :
            float.IsFinite(limit) ? Math.Clamp(limit, 1, 30) : 9;
        if (inCombat || maximum == 0 || hp == 0 || hp > maximum) return Math.Min(cap, 9);
        return cap;
    }

    internal readonly record struct Sample(Vector3 Takeoff, Vector3 Landing, float FromPeak, uint Lost, uint MaxHp, uint Before)
    {
        internal float Drop => Takeoff.Y - Landing.Y;
        internal double Percent => 100d * Lost / MaxHp;
        internal int EstimatedLoss => (int)Math.Round(MaxHp * EstimateFraction(Drop));
    }

    private long lastFrame, landed;
    private uint zone, job, maxHp, before, minimum;
    private Vector3 start, floor;
    private float peak;
    private bool grounded, falling;

    internal Sample? Observe(long now, uint territory, uint classJob, Vector3 position, uint hp, uint maximum, bool airborne)
    {
        var y = position.Y;
        if (territory != zone || classJob != job || maximum != maxHp || now - lastFrame is < 0 or > 250)
            this = default;
        lastFrame = now;
        zone = territory;
        job = classJob;
        maxHp = maximum;
        if (hp == 0 || hp > maximum || !float.IsFinite(y))
        {
            Sample? loss = null;
            if (hp == 0 && !airborne && float.IsFinite(y) && (landed != 0 || falling && peak - y >= 7f))
            {
                var touchdown = landed != 0 ? floor : position;
                loss = new(start, touchdown, peak - touchdown.Y, before, maxHp, before);
            }
            this = default;
            return loss;
        }

        Sample? result = null;
        if (landed != 0)
        {
            if (airborne)
            {
                this = default;
                return null;
            }
            minimum = Math.Min(minimum, hp);
            if (now - landed < 1500) return null;
            result = new(start, floor, peak - floor.Y, before - minimum, maxHp, before);
            landed = 0;
        }
        if (airborne)
        {
            if (grounded)
            {
                falling = true;
                peak = Math.Max(peak, y);
                minimum = Math.Min(minimum, hp);
            }
            return null;
        }
        if (falling)
        {
            falling = false;
            if (peak - y >= 7f)
            {
                floor = position;
                landed = now;
                minimum = Math.Min(minimum, hp);
                return null;
            }
        }
        grounded = true;
        before = minimum = hp;
        start = position;
        peak = y;
        return result;
    }
}
