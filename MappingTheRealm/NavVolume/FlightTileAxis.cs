namespace MappingTheRealm.Navigation;

internal readonly record struct FlightTileAxis(float Origin, float Width, float Border, int Count, int Start = 0)
{
    internal float Min(int index) => Origin + (Start + index) * Width - Border;
    internal float Max(int index) => Origin + (Start + index + 1) * Width + Border;

    internal (int First, int End) Overlap(float min, float max)
    {
        int first = 0, end = Count;
        while (first < end)
        {
            int mid = (first + end) / 2;
            if (min >= Max(mid))
                first = mid + 1;
            else
                end = mid;
        }

        int last = Count;
        while (end < last)
        {
            int mid = (end + last) / 2;
            if (max <= Min(mid))
                last = mid;
            else
                end = mid + 1;
        }
        return (first, end);
    }
}
