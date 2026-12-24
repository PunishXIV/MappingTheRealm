using Lumina.Excel;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal readonly record struct ListedRide(uint Path, ushort Festival = 0, ushort Phase = 0);

internal static class RideTable
{
    private const uint DevelopmentGrade = 1;

    internal static Dictionary<uint, ListedRide> Read(ExcelModule excel)
    {
        var rides = new Dictionary<uint, ListedRide>();
        foreach (var row in excel.GetSheet<RawRow>(null, "EventGimmickPathMove"))
        {
            var trigger = Number(row, 0);
            if (trigger != 0)
                rides[trigger] = default;
        }

        var grades = new Dictionary<uint, (ushort Festival, ushort Phase)>();
        foreach (var row in excel.GetSheet<RawRow>(null, "WKSDevGrade"))
            grades[row.RowId] = ((ushort)Number(row, 7), (ushort)Number(row, 8));
        var conditions = excel.GetSheet<RawRow>(null, "EventExtraConditionSet");
        foreach (var row in excel.GetSheet<RawRow>(null, "EventMountGimmickPathMove"))
        {
            var trigger = Number(row, 0);
            if (trigger == 0 || row.ReadColumn(9) is not true)
                continue;
            var condition = conditions.GetRow(Number(row, 6));
            if (Number(condition, 0) != DevelopmentGrade)
                continue;
            var grade = Number(condition, 1);
            rides[trigger] = new(Number(row, 1), grades[grade].Festival, OpeningPhase(grades, grade));
        }
        return rides;
    }

    internal static bool CanStart(IReadOnlyDictionary<uint, ListedRide> rides, ulong range, bool duty) =>
        duty || rides.ContainsKey((uint)(range >> 32));

    internal static IEnumerable<(uint Pad, Vector3 Landing)> PadLandings(IReadOnlyDictionary<uint, Vector3> pads,
        IReadOnlyCollection<Vector3> arrivals)
    {
        const float reach = 25;
        foreach (var (id, at) in pads)
        {
            if (Partner(id) is not { } partner || Partner(partner) != id)
                continue;
            var there = pads[partner];
            Vector3? landing = null;
            foreach (var arrival in arrivals)
                if (Vector3.Distance(arrival, there) <= reach && Vector3.Distance(arrival, there) < Vector3.Distance(arrival, at) &&
                    (landing is not { } best || Vector3.Distance(arrival, there) < Vector3.Distance(best, there)))
                    landing = arrival;
            if (landing is { } found)
                yield return (id, found);
        }

        uint? Partner(uint id)
        {
            uint? nearest = null;
            foreach (var (other, at) in pads)
                if (other != id && (nearest is not { } best || Vector3.Distance(at, pads[id]) < Vector3.Distance(pads[best], pads[id])))
                    nearest = other;
            return nearest;
        }
    }

    internal static ushort OpeningPhase(IReadOnlyDictionary<uint, (ushort Festival, ushort Phase)> grades, uint grade)
    {
        var (festival, phase) = grades[grade];
        if (!grades.TryGetValue(grade - 1, out var before) || before.Festival != festival)
            return phase;
        while (phase <= before.Phase && grades.TryGetValue(++grade, out var next) && next.Festival == festival)
            phase = next.Phase;
        return phase;
    }

    private static uint Number(RawRow row, int column) => Convert.ToUInt32(row.ReadColumn(column));
}
