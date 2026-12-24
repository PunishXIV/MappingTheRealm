using Dalamud.Game.Command;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace MappingTheRealm.Navigation;

internal sealed class RealmCommands : IDisposable
{
    private readonly NavigationSession navigation;
    private readonly MainWindow window;
    private readonly DestinationSearch search;
    private readonly Dictionary<string, Action<string[]>> handlers = new(StringComparer.Ordinal);
    private readonly ShutdownPlan registered = new();

    internal RealmCommands(NavigationSession session, RealmWindow ui, long allocatedAtLoad)
    {
        navigation = session;
        window = ui.Main;
        search = ui.Search;
        var movement = new MovementCommands(session);
        var ground = new GroundCommands(session, window);
        var travel = new TravelCommands(ui.Travel);
        var help = new List<string>();

        void Add(string verb, string description, Action<string[]> handler, bool showInPublicHelp = false)
        {
            handlers.Add(verb, handler);
            if (showInPublicHelp)
                help.Add($"/mtr {verb} {description}");
        }

        Add("moveto", "<X> <Y> <Z> Walk to coordinates", movement.Execute);
        Add("jumpto", "<X> <Y> <Z> Walk to a takeoff and jump to a point", movement.Execute);
        Add("movedir", "<X> <Y> <Z> Walk by a world-space offset", movement.Execute);
        Add("movetarget", "Walk to the current target", movement.Execute, showInPublicHelp: true);
        Add("moveflag", "Walk to the map flag", movement.Execute, showInPublicHelp: true);
        Add("flyto", "<X> <Y> <Z> Fly to coordinates", movement.Execute);
        Add("flydir", "<X> <Y> <Z> Fly by a world-space offset", movement.Execute);
        Add("flytarget", "Fly to the current target", movement.Execute, showInPublicHelp: true);
        Add("flyflag", "Fly to the map flag", movement.Execute, showInPublicHelp: true);
        Add("stop", "Cancel world travel and local movement", _ => session.Stop(), showInPublicHelp: true);
        Add("reload", "Load the current territory from cache", _ => session.Territory.Reload(true));
        Add("rebuild", "[all|flight|ground|jumps|changed|status|stop] Rebuild current zone data", args =>
        {
            var generation = session.Generation;
            if (args.Length == 1) { session.Territory.Reload(false); return; }
            var result = (args.Length == 2 ? args[1] : "") switch
            {
                "changed" => generation.RefreshGround(),
                "all" => generation.Start(RebuildScope.All),
                "flight" => generation.Start(RebuildScope.Flight),
                "ground" => generation.Start(RebuildScope.Ground),
                "jumps" => generation.Start(RebuildScope.Jumps),
                "stop" => generation.Cancel(),
                "status" => $"{generation.Status} ({generation.Seconds:F1} s). Ground: {session.Ground.Status}",
                _ => "Usage: /mtr rebuild [all|flight|ground|jumps|changed|status|stop]"
            };
            Svc.Chat.Print(result);
        });
        Add("aligncamera", "[on|off] Set or toggle camera alignment", AlignCamera);
        var legacyIpc = registered.Own(new LegacyNavigationIpc(session));
        Add("vnavipc", "[on|off] Enable or disable legacy vnavmesh IPCs for this session", legacyIpc.Configure);
        Add("travelplan", "<territory> [X Y Z] Preview a route", args => _ = travel.PlanTravelAsync(args, false), showInPublicHelp: true);
        Add("travel", "<territory> [X Y Z] Start a route", args => _ = travel.PlanTravelAsync(args, true));
        Add("travelward", "<territory> <ward> [plot] Travel to housing", args => _ = travel.TravelWardAsync(args));
        Add("groundmesh", "[on|off|rebuild|threads <n>|lowest on/off] Inspect or configure ground tiles", ground.Configure);
        Add("groundprebuild", "[all|stop|<territory>...] Build other zones in the background", ground.Prebuild);
        Add("groundjumps", "on|off Enable or disable jump and drop execution", GroundCommands.SetJumps);
        Add("groundmaxdrop", "[auto|m] Show the current drop limit or set a cap (1-30 m)", GroundCommands.MaxDrop);

#if DEBUG
        Add("mem", "Collect garbage and report memory use. Briefly pauses the game.", _ => NavigationDiagnostics.ReportMemory(allocatedAtLoad));
        Add("collider", "Toggle collision visualization", _ => Toggle(ref NavigationPreferences.Current.Display.ShowCollision));
        Add("groundcapture", "<radius> [X Y Z] Capture collision geometry", args => _ = GroundCommands.CaptureAsync(args));
        Add("scenedump", "Save the current scene as JSON", _ => NavigationDiagnostics.DumpScene());
        Add("scenecompare", "Compare the current scene with game files", _ => NavigationDiagnostics.CompareScene());
        Add("groundroute", "Check whether the ground mesh is ready", ground.Status);
        Add("groundjumproute", "<X> <Y> <Z> Preview jumps and drops", args => _ = ground.PreviewAsync(args));
        Add("jumptrace", "[seconds] Record a manual jump (default 10 seconds)", Trace);
#endif

        try
        {
            legacyIpc.Start();
            Register("/mappingtherealm", new CommandInfo((_, _) => window.Toggle()) { HelpMessage = "Open MappingTheRealm." });
            Register("/mtr", new CommandInfo(HandleRealmCommand)
            {
                HelpMessage = """
                    /mtr — Open the main window.
                    /mtr find [text] - Search destinations.
                    /mtr flag — Travel to the current map flag.
                    /mtr address <number> — Travel to a saved address.
                    /mtr <district> <ward> — Travel to a housing ward.
                    /mtr <district> <ward> <plot> — Travel to a housing plot.
                    /mtr <world> — Request a World Visit by full name or a unique prefix of at least four characters.
                    """ + "\n" + string.Join("\n", help),
            });
        }
        catch (Exception error)
        {
            registered.Rollback(error);
            throw;
        }
    }

    private void Register(string name, CommandInfo info)
    {
        if (Svc.Commands.AddHandler(name, info))
            registered.Append(() => Svc.Commands.RemoveHandler(name));
        else
            Svc.Log.Warning($"MappingTheRealm could not register {name} because the command is already in use.");
    }

    public void Dispose() => registered.Dispose();

    private void HandleRealmCommand(string command, string arguments)
    {
        var input = arguments.Trim();
        var args = input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (args.Length == 0)
        {
            window.Toggle();
            return;
        }

        args[0] = args[0].ToLowerInvariant();
        if (args[0] == "find")
            search.Open(input[4..].Trim());
        else if (handlers.TryGetValue(args[0], out var handler))
            handler(args);
        else
            navigation.Travel.RunTravelCommand(input);
    }

#if DEBUG
    private void Trace(string[] args)
    {
        var seconds = args.Length > 1 && float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            && !float.IsNaN(value) ? Math.Clamp(value, 1f, 120f) : 10f;
        Svc.Chat.Print($"[{Svc.PluginInterface.Manifest.Name}] {navigation.Follower.TraceManual(seconds)}");
    }

    private static void Toggle(ref bool setting)
    {
        setting = !setting;
        NavigationPreferences.Current.NotifyModified();
    }
#endif

    private static void AlignCamera(string[] args)
    {
        var config = NavigationPreferences.Current;
        config.Movement.AlignCamera = args.Length == 1 ? !config.Movement.AlignCamera : args[1].ToLowerInvariant() switch
        {
            "true" or "yes" or "enable" or "on" => true,
            "false" or "no" or "disable" or "off" => false,
            _ => config.Movement.AlignCamera
        };
        config.NotifyModified();
    }
}
