using System;

namespace MappingTheRealm.Navigation;

internal readonly record struct SightseeingWindow(bool Open, int? ChangeIn)
{
    internal const int WeatherPeriod = 480;
    internal const int ForecastPeriods = 9;

    internal static long EorzeaMinutes(long unixSeconds) => unixSeconds * 12 / 35;

    internal static bool Timed(DiscoveryDestination vista) =>
        vista.StartTime != 0 || vista.EndTime is > 0 and < 2359;

    internal static bool Matches(uint required, uint actual) =>
        required == 0 || required == actual || (required is 1 or 2 && actual is 1 or 2);

    internal static SightseeingWindow Evaluate(DiscoveryDestination vista, int now, ReadOnlySpan<byte> forecast)
    {
        if (!Timed(vista) && vista.WeatherId == 0) return new(true, null);
        int start = Minutes(vista.StartTime);
        int end = Timed(vista) ? Minutes(vista.EndTime) + 1 : 1440;
        var open = false;
        int offset = 0;
        while (offset < ForecastPeriods * WeatherPeriod)
        {
            int minute = (now + offset) % 1440;
            int period = (now % WeatherPeriod + offset) / WeatherPeriod;
            if (vista.WeatherId != 0 && (period >= forecast.Length || forecast[period] == 0)) break;
            bool inTime = start < end ? minute >= start && minute < end : minute >= start || minute < end;
            bool available = inTime && (vista.WeatherId == 0 || Matches(vista.WeatherId, forecast[period]));
            if (offset == 0) open = available;
            else if (open != available) return new(open, offset);
            int next = WeatherPeriod - minute % WeatherPeriod;
            if (start > minute) next = Math.Min(next, start - minute);
            if (end > minute) next = Math.Min(next, end - minute);
            offset += next;
        }
        return new(open, null);
    }

    private static int Minutes(int hhmm) => hhmm / 100 * 60 + hhmm % 100;
}
