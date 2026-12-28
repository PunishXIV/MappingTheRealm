using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Geometry;
using MappingTheRealm.IO;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal sealed class GroundCommands(NavigationSession navigation, MainWindow window)
{
    internal void Status(string[] args)
    {
        if (args.Length == 1)
            Svc.Chat.Print($"Walk-ready ground snapshot: {(navigation.Ground.WalkSnapshot(navigation.Territory.CurrentKey) != null ? "yes" : "no")}.");
        else if (args is [_, "floor"] && Svc.Objects.LocalPlayer is { } player)
        {
            var t = navigation.Territory;
            var p = player.Position + System.Numerics.Vector3.UnitY * 0.25f;
            var guards = 0;
            foreach (var (min, max) in t.ChangedColliderAreas())
                if (p.X >= min.X - 0.25f && p.X <= max.X + 0.25f && p.Z >= min.Y - 0.25f && p.Z <= max.Y + 0.25f) guards++;
            var landing = t.GroundLanding()?.Invoke(player.Position) switch
            {
                { Known: true, Point: { } point } => $"landable at {point}",
                { Known: true } => "unlandable",
                _ => "unknown"
            };
            var text = $"Flight landing at player: {landing}. Floor at {p}: landable {t.FindPointOnFloor(p, 0.25f, allowUnreachable: false)}, " +
                $"any reach {t.FindPointOnFloor(p, 0.25f)}, unlandable allowed {t.FindPointOnFloor(p, 0.25f, allowUnlandable: true)}, " +
                $"nearest {t.FindNearestPointOnMesh(p, 0.25f, 2f)}, wide floor {t.FindPointOnFloor(p, 5f, allowUnlandable: true)}, " +
                $"changed collider areas here {guards}.";
            Svc.Chat.Print(text);
            System.IO.File.WriteAllText(System.IO.Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "floor-check.txt"), text);
        }
        else Svc.Chat.Print("Usage: /mtr groundroute [floor]");
    }

    internal static void SetJumps(string[] args)
    {
        if (args.Length == 2 && args[1] is "on" or "off")
        {
            NavigationPreferences.Current.Ground.AllowJumps = args[1] == "on";
            NavigationPreferences.Current.NotifyModified();
            Svc.Chat.Print($"Ground jumps: {args[1]} (requires ground routes).");
        }
        else Svc.Chat.Print("Usage: /mtr groundjumps on|off");
    }

    internal static void MaxDrop(string[] args)
    {
        var settings = NavigationPreferences.Current.Ground;
        if (args.Length == 1)
        {
            var mode = settings.AutomaticDropLimit ? "automatic" : $"cap {settings.MaxDrop:F1} m";
            Svc.Chat.Print($"Current drop limit: {GroundMovement.Live.DropLimitText} ({mode}).");
            return;
        }
        if (args.Length == 2 && args[1].Equals("auto", StringComparison.OrdinalIgnoreCase))
            settings.AutomaticDropLimit = true;
        else if (args.Length == 2 && float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var maxDrop)
            && maxDrop is >= 1f and <= 30f)
        {
            settings.AutomaticDropLimit = false;
            settings.MaxDrop = maxDrop;
        }
        else
        {
            Svc.Chat.Print("Usage: /mtr groundmaxdrop [auto|1-30]");
            return;
        }
        NavigationPreferences.Current.NotifyModified();
        Svc.Chat.Print(settings.AutomaticDropLimit ? "Automatic drop limit enabled." : $"Drop cap: {settings.MaxDrop:F1} m.");
    }

    internal void Prebuild(string[] args)
    {
        if (args.Length == 1)
        {
            var status = navigation.Ground.PrebuildStatus;
            Svc.Chat.Print($"Ground prebuild: {status}.");
            Svc.Log.Information("Ground prebuild status: {Status}", status);
            return;
        }
        if (args.Length == 2 && args[1] == "stop")
        {
            navigation.Ground.StopPrebuild();
            Svc.Chat.Print("Ground prebuild stopped.");
            return;
        }
        if (args.Length == 2 && args[1] == "all")
        {
            _ = Task.Run(() =>
            {
                try
                {
                    var zones = navigation.Ground.PrebuildCandidates();
                    _ = Svc.Framework.Run(() => Svc.Chat.Print($"Ground prebuild: {navigation.Ground.QueuePrebuild(zones)} of {zones.Count} zones queued."));
                }
                catch (Exception exception)
                {
                    Svc.Log.Error(exception, "Ground prebuild zone list failed");
                    _ = Svc.Framework.Run(() => Svc.Chat.Print($"Ground prebuild: {exception.Message}"));
                }
            });
            return;
        }
        var territories = new List<uint>();
        for (var i = 1; i < args.Length; i++)
        {
            if (!uint.TryParse(args[i], NumberStyles.None, CultureInfo.InvariantCulture, out var territory) ||
                EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(territory) == null)
            {
                Svc.Chat.Print("Usage: /mtr groundprebuild [all|stop|<territory>...]");
                return;
            }
            territories.Add(territory);
        }
        Svc.Chat.Print($"Ground prebuild: {navigation.Ground.QueuePrebuild(territories)} zones queued.");
    }

    internal void Configure(string[] args)
    {
        if (args.Length == 2 && args[1] is "on" or "off")
        {
            var territory = Svc.ClientState.TerritoryType;
            NavigationPreferences.Current.SetGroundMesh(territory, args[1] == "on");
            Svc.Chat.Print($"Ground mesh: {(NavigationPreferences.Current.GroundMeshWanted(territory) ? "enabled" : "disabled")} for territory {territory}.");
        }
        else if (args.Length == 2 && args[1] == "rebuild")
        {
            navigation.Ground.Rebuild();
            Svc.Chat.Print("Ground mesh: rebuild requested.");
        }
        else if (args.Length == 3 && args[1] == "threads" && int.TryParse(args[2], out var threads) &&
                 threads >= 0 && threads <= Environment.ProcessorCount)
        {
            NavigationPreferences.Current.Ground.Speed = threads == 0 ? BuildSpeed.Balanced : BuildSpeed.Custom;
            NavigationPreferences.Current.Ground.BuildThreads = threads;
            NavigationPreferences.Current.NotifyModified();
            Svc.Chat.Print($"{(threads == 0 ? "Build speed: Balanced" : $"Used CPU core amount: {threads}")}. Applies to the next session; use /mtr groundmesh rebuild.");
        }
        else if (args.Length == 3 && args[1] == "lowest" && args[2] is "on" or "off")
        {
            NavigationPreferences.Current.Ground.LowestPriority = args[2] == "on";
            NavigationPreferences.Current.NotifyModified();
            Svc.Chat.Print($"Lowest build priority: {args[2]}. Applies to the next session; use /mtr groundmesh rebuild.");
        }
        else if (args.Length == 1)
        {
            var progress = navigation.Ground.Progress;
            Svc.Chat.Print($"Ground mesh: {navigation.Ground.Status}" +
                (progress.Phase == MeshPhase.Ready ? $"; {progress.NonEmpty} tiles, {progress.Polygons} polygons, {progress.Seconds:F1} s" : ""));
        }
        else Svc.Chat.Print($"Usage: /mtr groundmesh [on|off|rebuild|threads <0..{Environment.ProcessorCount}>|lowest on|off]");
    }

    internal static async Task CaptureAsync(string[] args)
    {
        if (args.Length is not (2 or 5) ||
            !float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var radius) ||
            !float.IsFinite(radius) || radius <= 0 || radius > 500 ||
            (args.Length == 5 && (!float.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                                  !float.TryParse(args[3], NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                                  !float.TryParse(args[4], NumberStyles.Float, CultureInfo.InvariantCulture, out _))))
        {
            Svc.Chat.Print("Usage: /mtr groundcapture <radius (0, 500]> [X Y Z]");
            return;
        }
        try
        {
            var centre = args.Length == 5
                ? new Vector3(float.Parse(args[2], CultureInfo.InvariantCulture),
                    float.Parse(args[3], CultureInfo.InvariantCulture),
                    float.Parse(args[4], CultureInfo.InvariantCulture))
                : Svc.Objects.LocalPlayer?.Position
                    ?? throw new InvalidOperationException("No local player; provide X Y Z.");
            if (!float.IsFinite(centre.X) || !float.IsFinite(centre.Y) || !float.IsFinite(centre.Z))
                throw new ArgumentException("Capture coordinates must be finite.");
            var scene = new SceneDefinition();
            scene.FillFromActiveLayout();
            var territory = scene.TerritoryID;
            var cacheKey = TerritoryIdentity.CacheKey(scene);
            var configDirectory = Svc.PluginInterface.GetPluginConfigDirectory();
            var version = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "";
            var folder = await Task.Run(() =>
            {
                var extractor = new SceneExtractor(scene);
                var region = new Aabb(centre - new Vector3(radius), centre + new Vector3(radius));
                var inputs = SceneSoup.From(extractor, region);
                var (body, water) = GroundSoupAdapter.Build(inputs, region, new BodyParams());
                var now = DateTime.UtcNow;
                var path = Path.Combine(configDirectory, "groundcaptures", $"{territory}-{now:yyyyMMdd-HHmmss}");
                if (Directory.Exists(path)) throw new IOException($"Capture folder already exists: {path}");
                var manifest = new CaptureManifest(CaptureFile.FormatVersion, territory, 0, [], cacheKey,
                    [centre.X, centre.Y, centre.Z], radius, now, version);
                CaptureFile.Write(path, manifest, inputs.Select((input, i) => new CaptureInstance(i, input.Instance)), body, water);
                return path;
            });
            await Svc.Framework.Run(() => Svc.Chat.Print($"Ground capture: {folder}"));
        }
        catch (Exception exception)
        {
            await Svc.Framework.Run(() =>
            {
                Svc.Log.Error(exception, "Ground capture failed");
                Svc.Chat.Print($"Ground capture: {exception.Message}");
            });
        }
    }

    internal async Task PreviewAsync(string[] args)
    {
        if (args.Length != 4 ||
            !float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ||
            !float.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ||
            !float.TryParse(args[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var z) ||
            !float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
        {
            Svc.Chat.Print("Usage: /mtr groundjumproute <X> <Y> <Z>");
            return;
        }
        if (Svc.Objects.LocalPlayer is not { } player)
        {
            Svc.Chat.Print("Ground jump route: no local player.");
            return;
        }
        var report = new GroundPreviewReport();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var route = await navigation.Territory.QueryGroundRoutePreview(player.Position, new(x, y, z), default, report);
			await Svc.Framework.Run(new GroundPreviewPrinter(route, report, watch.Elapsed.TotalMilliseconds, window).Print);
        }
        catch (Exception exception)
        {
            Svc.Log.Error(exception, "Ground jump route failed");
            await Svc.Framework.Run(new GroundPreviewPrinter(exception.Message).Print);
        }
    }

    private sealed class GroundPreviewPrinter
    {
        private readonly System.Collections.Generic.List<Waypoint>? _waypoints;
        private readonly GroundPreviewReport? _report;
        private readonly double _milliseconds;
        private readonly string? _error;
		private readonly MainWindow? _window;

		public GroundPreviewPrinter(System.Collections.Generic.List<Waypoint> waypoints, GroundPreviewReport report, double milliseconds, MainWindow window)
			=> (_waypoints, _report, _milliseconds, _window) = (waypoints, report, milliseconds, window);

        public GroundPreviewPrinter(string error) => _error = error;

        public void Print()
        {
            if (_error is not null)
            {
                Svc.Chat.Print($"Ground jump route: {_error}");
                return;
            }
            var result = _report!.Route;
			_window!.SetGroundPreviewRoute(_waypoints!);
            var summary = $"Ground jump route: {result.Reason}; {_waypoints!.Count} points, {result.Length:F2} m, " +
                $"{result.Transfers.Length} transfers, {result.Rounds} validation rounds, {_milliseconds:F1} ms.";
            Svc.Chat.Print(summary);
            Svc.Log.Information(summary);
            for (var i = 0; i < _waypoints.Count; i++)
            {
                if (_waypoints[i].Transfer is not { } transfer)
                    continue;
                var plan = transfer.Plan;
                var detail = $"Ground jump route: {transfer.Kind} fitted {plan.Kind}, rest {plan.Rest:F2} m, " +
                    $"error {plan.LandingError:F2} m, direction {plan.Direction}, " +
                    $"takeoff {_waypoints[i].Position}, landing {transfer.Landing} (tile {transfer.Tile}, index {transfer.Index}).";
                Svc.Chat.Print(detail);
                Svc.Log.Information(detail);
            }
        }
    }
}
