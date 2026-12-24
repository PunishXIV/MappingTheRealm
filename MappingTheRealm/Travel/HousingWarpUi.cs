using System;
using System.Numerics;

namespace MappingTheRealm;

internal struct HousingWarpUi
{
    internal static readonly TimeSpan WardSelectionDelay = TimeSpan.FromMilliseconds(700);

    private int wardAction;
    private DateTime nextActionAt;

    internal static bool NeedsArrivalReplan(Vector3 arrival, Vector3 plannedArrival) =>
        Vector3.DistanceSquared(arrival, plannedArrival) > 36f;

    internal static int AdvanceExit(Func<int> advanceWarp, Func<int, int> advanceWard)
    {
        var result = advanceWarp();
        return result == 0 ? advanceWard(4) : result;
    }

    internal int AdvanceEntry(DateTime now, Func<int> advanceWarp, Func<int, int> advanceWard)
    {
        if (now < nextActionAt || wardAction > 3)
            return 0;

        if (wardAction == 0)
        {
            var result = advanceWarp();
            if (result == 0)
                result = advanceWard(0);
            if (result == 10)
                wardAction = 1;
            else if (result > 0)
                nextActionAt = now.AddMilliseconds(200);
            return result;
        }

        var wardResult = advanceWard(wardAction);
        if (wardResult == wardAction + 1)
        {
            if (wardAction == 1)
                nextActionAt = now + WardSelectionDelay;
            wardAction++;
        }
        return wardResult;
    }
}
