using MappingTheRealm.Navigation.TravelUI;
using System.Globalization;
using System.Numerics;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal sealed class TravelCommands(WorldTravelUI travel)
{
    internal async Task TravelWardAsync(string[] args)
    {
        if (args.Length is < 3 or > 4 || !uint.TryParse(args[1], out var territory) ||
            !int.TryParse(args[2], out var ward) ||
            args.Length == 4 && !int.TryParse(args[3], out _))
        {
            Svc.Chat.Print("Usage: /mtr travelward <territory> <ward> [plot 1-60]");
            return;
        }
        int? plot = args.Length == 4 ? int.Parse(args[3], CultureInfo.InvariantCulture) : null;
        await travel.TravelAsync(territory, null, ward, plot);
    }

    internal async Task PlanTravelAsync(string[] args, bool execute)
    {
        float x = 0, y = 0, z = 0;
        if (args.Length is not (2 or 5) || !uint.TryParse(args[1], out var territory) ||
            (args.Length == 5 &&
             (!float.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out x) ||
              !float.TryParse(args[3], NumberStyles.Float, CultureInfo.InvariantCulture, out y) ||
              !float.TryParse(args[4], NumberStyles.Float, CultureInfo.InvariantCulture, out z))))
        {
            Svc.Chat.Print($"Usage: /mtr {(execute ? "travel" : "travelplan")} <territory> [<X> <Y> <Z>]");
            return;
        }

        if (TravelTerritories.IsHousing(territory))
        {
            Svc.Chat.Print("WorldTravel: housing destinations need a ward. Use the World Travel UI or /mtr travelward.");
            return;
        }

        Vector3? position = args.Length == 5 ? new Vector3(x, y, z) : null;
        if (position is { } point && !(float.IsFinite(point.X) && float.IsFinite(point.Y) && float.IsFinite(point.Z)))
        {
            Svc.Chat.Print("Coordinates must be finite.");
            return;
        }
        if (execute)
            await travel.TravelAsync(territory, position, null);
        else
            await travel.PreviewAsync(territory, position);
    }
}
