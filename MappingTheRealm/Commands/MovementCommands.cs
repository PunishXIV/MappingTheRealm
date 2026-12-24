using System.Globalization;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal sealed class MovementCommands(NavigationSession navigation)
{
    internal void Execute(string[] args)
    {
        if (navigation.Travel.IsPathing)
        {
            Svc.Chat.Print("World Travel is active. Use /mtr stop before starting a local move.");
            return;
        }

        var verb = args[0];
        if (verb == "jumpto" && !NavigationPreferences.Current.Ground.AllowJumps)
        {
            Svc.Chat.Print("/mtr jumpto requires ground jumps to be on");
            return;
        }

        Vector3? destination = verb switch
        {
            "movetarget" or "flytarget" => Svc.Targets.Target?.Position,
            "moveflag" or "flyflag" => navigation.Territory.Query == null ? null : MapUtils.FlagToPoint(navigation.Territory),
            "moveto" or "flyto" or "movedir" or "flydir" or "jumpto" => Coordinates(args),
            _ => null
        };
        if (destination is not { } target) return;
        if (verb == "jumpto") navigation.Movement.JumpTo(target);
        else navigation.Movement.MoveTo(target, verb is "flyto" or "flydir" or "flyflag" or "flytarget");
    }

    private static Vector3? Coordinates(string[] args)
    {
        static bool Read(string value, out float number) =>
            float.TryParse(value, CultureInfo.InvariantCulture, out number) && float.IsFinite(number);

        if (args.Length < 4 || (args[0] == "jumpto" && args.Length != 4) ||
            !Read(args[1], out var x) || !Read(args[2], out var y) || !Read(args[3], out var z))
        {
            Svc.Chat.Print($"Usage: /mtr {args[0]} <X> <Y> <Z>");
            return null;
        }
        var point = new Vector3(x, y, z);
        if (args[0] == "jumpto") return point;
        var origin = args[0] is "movedir" or "flydir" ? Svc.Objects.LocalPlayer?.Position ?? default : default;
        return origin + point;
    }
}
