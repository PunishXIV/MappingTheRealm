using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading.Tasks;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm;

internal sealed class TravelReport(string request, string owner, string origin, string destination)
{
    internal sealed record Entry(int Number, TimeSpan Elapsed, string Summary, string? Detail,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        string? IpcCaller = null);
    internal sealed record Snapshot(string Status, bool Active, Entry[] Entries, int Omitted);

    private const int RecentEntries = 250;
    private readonly object gate = new();
    internal volatile ReplaySettings.Snapshot? Settings;
    internal volatile ReplayRequest? Request;
    internal MappingConfiguration? PlaybackSettings { get; init; }
    private readonly List<Frame> frames = [];
    private readonly List<Plan> plans = [];
    internal sealed record ReplayMap(float X, float Z, float Span, string Jpeg);
    internal sealed record Frame(long Ms, uint Zone, uint Map, Vector3 Position, float Yaw, string Mode, int Path, int Next, int Event);
    internal sealed record Plan(int Id, long Ms, uint Zone, Vector3[] Points);
    private long nextSample;
    internal long ElapsedMs => (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    internal void Sample(uint zone, uint map, Vector3 position, float yaw, string mode, int next, Vector3[]? path)
    {
        lock (gate)
        {
            long ms = ElapsedMs;
            if (!active || path == null && ms < nextSample && map == lastMap && zone == lastTerritory) return;
            lastMap = map;
            lastTerritory = zone;
            nextSample = ms + 200;
            if (path != null)
                plans.Add(new(plans.Count + 1, ms, zone, path));
            frames.Add(new(ms, zone, map, position, yaw, mode, plans.Count, next, entries.Count));
        }
    }

    private uint lastMap, lastTerritory;

    internal Task<string> ExportAsync(string directory, Func<uint, Task<ReplayMap?>> loadMap, string? frameFile = null)
    {
        Frame[] samples;
        Plan[] paths;
        Snapshot state;
        var settings = Settings;
        var recorded = Request;
        lock (gate)
        {
            samples = frames.ToArray();
            paths = plans.ToArray();
            state = new(status, active, entries.ToArray(), 0);
        }
        return Task.Run(async () =>
        {
            var maps = new Dictionary<uint, ReplayMap>();
            foreach (var id in samples.Select(f => f.Map).Distinct())
                if (id != 0 && await loadMap(id).ConfigureAwait(false) is { } map) maps.Add(id, map);
            Directory.CreateDirectory(directory);
            var file = frameFile == null ? Path.Combine(directory, $"route-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.zip")
                : Path.ChangeExtension(frameFile, ".zip");
            using var archive = ZipFile.Open(file, ZipArchiveMode.Create);
            if (frameFile != null) archive.CreateEntryFromFile(frameFile, "frames.csv");
            void Write(string name, string body)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(body);
            }
            var json = JsonSerializer.Serialize(new { Version = 1, IpcCaller, Frames = samples, Paths = paths, Activity = state },
                new JsonSerializerOptions { IncludeFields = true });
            Write("route.json", json);
            if (recorded != null) Write("request.json", JsonSerializer.Serialize(recorded, RouteReplay.Json));
            Write("settings.json", JsonSerializer.Serialize(settings));
            Write("report.txt", Format(state));
            Write("replay.html", Replay.Replace("__MTR_MAPS__", JsonSerializer.Serialize(maps)).Replace("__MTR_DATA__", json));
            return file;
        });
    }

    private const string Replay = """
        <!doctype html><meta charset="utf-8"><title>MTR route replay</title>
        <style>body{background:#121c27;color:#edf6ff;font:16px system-ui;max-width:920px;margin:auto}canvas,input{width:100%}canvas{background:#172737}pre{white-space:pre-wrap}b{color:#61e5ca}</style>
        <h2>Mapping the Realm · route replay</h2><p><b>Actual movement</b> · Gold shows the plan · Top view</p>
        <p id="callers" hidden></p>
        <canvas id="view" width="920" height="460"></canvas>
        <input aria-label="Time" type="range" min="0" value="0" id="time"><button id="play">Play / pause</button>
        <span id="label"></span><pre id="eventText"></pre>
        <script>
        const {Frames,Paths,Activity,IpcCaller}=__MTR_DATA__, maps=__MTR_MAPS__, c=view.getContext('2d');
        const plugins=new Set([IpcCaller,...Activity.Entries.map(e=>e.IpcCaller)].filter(Boolean));
        if(plugins.size){callers.textContent='IPC · '+[...plugins].join(', ');callers.hidden=false}
        const image=new Image();let currentMap;
        image.onload=image.onerror=draw;
        time.max=Math.max(0,Frames.length-1);
        function draw(){
          const i=+time.value,f=Frames[i]; if(!f){label.textContent=Activity.Status;return}
          const path=Paths[f.Path-1];
          const plan=path?.Zone===f.Zone?path.Points:[];
          const same=s=>s.Zone===f.Zone&&s.Map===f.Map;
          let start=i,end=i;while(start&&i-start<1500&&same(Frames[start-1]))start--;while(end+1<Frames.length&&end-i<1500&&same(Frames[end+1]))end++;
          const map=maps[f.Map];
          if(map&&currentMap!==f.Map){currentMap=f.Map;image.src='data:image/jpeg;base64,'+map.Jpeg}
          const track=Frames.slice(start,end+1).map(s=>s.Position), points=track.concat(plan);
          const xs=points.map(p=>p.X),zs=points.map(p=>p.Z),x=Math.min(...xs),z=Math.min(...zs);
          const w=Math.max(...xs)-x,h=Math.max(...zs)-z;
          const scale=Math.min(840/Math.max(1,w),380/Math.max(1,h),map?4600/map.Span:Infinity);
          const xy=p=>[460+(p.X-x-w/2)*scale,230+(p.Z-z-h/2)*scale];
          function line(ps,color){
            c.beginPath();for(const p of ps)c.lineTo(...xy(p));
            c.strokeStyle='#121c27';c.lineWidth=6;c.stroke();c.strokeStyle=color;c.lineWidth=3;c.stroke();
          }
          c.clearRect(0,0,920,460);
          if(map&&image.complete&&image.naturalWidth){
            c.globalAlpha=.78;c.drawImage(image,...xy(map),map.Span*scale,map.Span*scale);c.globalAlpha=1;
          }
          line(plan,'#ecb359');line(track.slice(0,i-start+1),'#61e5ca');
          c.beginPath();c.arc(...xy(f.Position),5,0,7);c.fillStyle='white';c.fill();
          label.textContent=' '+(f.Ms/1000).toFixed(1)+' s · T'+f.Zone+' · '+f.Mode+' · Height '+f.Position.Y.toFixed(2);
          label.textContent+=map&&(!image.complete||image.naturalWidth)?' · Map '+f.Map:' · Map unavailable';
          const e=i===Frames.length-1?Activity.Entries.at(-1):Activity.Entries[f.Event-Activity.Omitted-1];
          eventText.textContent=e?e.Summary+(e.IpcCaller?' · '+e.IpcCaller:'')+'\n'+(e.Detail||''):'';
        }
        let timer;function pause(){clearTimeout(timer);timer=null}
        function tick(){let i=+time.value;if(i>=+time.max)return pause();timer=setTimeout(()=>{time.value=++i;draw();tick()},Frames[i+1].Ms-Frames[i].Ms)}
        play.onclick=()=>{if(timer)return pause();if(+time.value>=+time.max)time.value=0;draw();tick()};time.oninput=()=>{pause();draw()};draw();
        </script>
        """;
    private readonly List<Entry> entries = [];
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly DateTimeOffset startedAt = DateTimeOffset.UtcNow;
    private Snapshot? snapshot;
    private bool active = true;
    private string status = "Starting travel";
    private string? lastZone;

    private (uint Territory, Vector3 Point)? goal;
    internal (uint Territory, Vector3 Point)? Goal
    {
        get { lock (gate) return goal; }
        set { lock (gate) goal = value; }
    }

    private object? area;
    internal void RecordArea(uint territory, Vector3 center, float radius, bool includeHeight)
    {
        lock (gate)
            area = new { Territory = territory, center.X, center.Y, center.Z, Radius = radius, IncludeHeight = includeHeight };
    }
    internal string Title => $"{request} · {destination}";
    internal string Owner => owner;
    internal string? IpcCaller { get; init; }
    private TravelReport? lastRecordedRoute;

    internal void ObserveRoute(TravelReport route)
    {
        lock (gate)
        {
            if (!active || route == lastRecordedRoute || route.IpcCaller is null) return;
            lastRecordedRoute = route;
            Append("IPC route", null, route.IpcCaller);
        }
    }

    internal static string MovementLabel(GroundMovementMode mode) => mode switch
    {
        GroundMovementMode.GroundMount => "Riding",
        GroundMovementMode.Flight => "Flying",
        GroundMovementMode.Sprint => "Sprinting",
        _ => "Walking",
    };

    internal void Record(string summary, string? detail = null, bool updateStatus = true, string? ipcCaller = null)
    {
        lock (gate)
        {
            if (!active) return;
            if (updateStatus) status = summary;
            Append(summary, detail, ipcCaller);
        }
    }

    internal void RecordZone(string detail)
    {
        lock (gate)
        {
            if (!active || lastZone == detail) return;
            lastZone = detail;
            Append("Zone and cache", detail);
        }
    }

    internal void Finish(string outcome, string? reason = null)
    {
        lock (gate)
        {
            if (!active) return;
            active = false;
            status = outcome;
            Append(outcome, reason);
        }
    }

    private void Append(string summary, string? detail, string? ipcCaller = null)
    {
        entries.Add(new(entries.Count + 1, Stopwatch.GetElapsedTime(started), summary, detail, ipcCaller));
        snapshot = null;
    }

    private object? lastPlan;

    internal void RecordPlan(bool found, CoreTravelStep[] steps, MappingConfiguration config)
    {
        lock (gate)
            lastPlan = new
            {
                Found = found, config.UseMount, config.UseFlight, UseJumps = config.PlansJumps, config.UseSprint, config.UseConnectionCheck,
                config.UseAetherytes, config.UseAethernet, config.UseWarps, config.UseChocoboPorter,
                config.RequireGroundTravel, config.RequireUnmountedTravel,
                Count = steps.Length,
                Legs = steps.Take(128).Select(s => new
                {
                    s.FromTerritoryId, s.ToTerritoryId, Mode = s.Mode.ToString(), Movement = s.GroundMovement.ToString(), s.Cost
                }).ToArray()
            };
    }

    private static string? DiagnosticEvent(Entry e) => e.Summary switch
    {
        "Planning route" or "Waiting for the local mesh" or "Selected direct local route" or "No route found" or
        "Already at destination" or "Nearby teleport skipped" or "Direct flight skipped" or "Direct flight rejected" or
        "Planned flight rejected" or "Planned mounted leg crosses a restricted subarea" or "Continuing on foot" or
        "Walking" or "Flying" or "Riding" or "Sprinting" or "Diving" or "Waiting for Sprint" or
        "Waiting for interaction target" or "Descent rejected" or "Below landing surface" or "Landed near interaction target" or "Landing" or
        "Landing inside the vista" or "Landing outside the vista" or "Game error" or "Route cancelled" or "Route complete" => e.Summary,
        "Route failed" => e.Detail switch
        {
            string d when d.Contains("landing", StringComparison.OrdinalIgnoreCase) || d.Contains("descent", StringComparison.OrdinalIgnoreCase) => "Landing failed",
            string d when d.Contains("no path", StringComparison.OrdinalIgnoreCase) || d.Contains("no route", StringComparison.OrdinalIgnoreCase) => "No route found",
            string d when d.Contains("stuck", StringComparison.OrdinalIgnoreCase) ||
                d.Contains("no movement progress", StringComparison.OrdinalIgnoreCase) => "Movement stalled",
            string d when d.Contains("missing or untargetable", StringComparison.OrdinalIgnoreCase) => "Interaction target unavailable",
            _ => "Route failed"
        },
        _ when e.Summary.StartsWith("Replanning ", StringComparison.Ordinal) => "Replanning",
        _ when e.Summary.StartsWith("Planned route (", StringComparison.Ordinal) => "Route planned",
        _ when e.Summary.StartsWith("Leg ", StringComparison.Ordinal) && e.Summary.EndsWith(" interrupted", StringComparison.Ordinal) => "Leg interrupted",
        _ => null
    };

    internal object Diagnostics()
    {
        object? NextPoint(Frame frame)
        {
            if (frame.Path == 0) return null;
            var points = plans[frame.Path - 1].Points;
            if ((uint)frame.Next >= (uint)points.Length) return null;
            var p = points[frame.Next];
            return new { p.X, p.Y, p.Z };
        }

        lock (gate)
            return new
            {
                Active = active, IpcCaller, LastPlan = lastPlan,
                Area = area,
                Goal = goal is { } g && float.IsFinite(g.Point.X) && float.IsFinite(g.Point.Y) && float.IsFinite(g.Point.Z)
                    ? new { g.Territory, g.Point.X, g.Point.Y, g.Point.Z } : null,
                Events = entries.TakeLast(RecentEntries).Select(e => new { Ms = (long)e.Elapsed.TotalMilliseconds, Event = DiagnosticEvent(e) })
                    .Where(e => e.Event != null).ToArray(),
                Movement = frames.TakeLast(150).Select(f => new
                {
                    f.Ms, f.Zone, f.Map, f.Position.X, f.Position.Y, f.Position.Z,
                    Mode = f.Mode is "Foot" or "Mounted" or "Flight" or "Swim" or "Dive" ? f.Mode : "Unknown",
                    f.Path, f.Next, Waypoint = NextPoint(f)
                }).ToArray()
            };
    }

    internal Snapshot Read()
    {
        lock (gate)
            return snapshot ??= new(status, active, entries.TakeLast(RecentEntries).ToArray(), Math.Max(0, entries.Count - RecentEntries));
    }

    internal string Format() => Format(Read());

    private string Format(Snapshot state)
    {
        var report = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"MappingTheRealm {typeof(TravelReport).Assembly.GetName().Version} route report")
            .AppendLine(CultureInfo.InvariantCulture, $"Started {startedAt:O}")
            .Append("Request: ").AppendLine(request)
            .Append("Caller: ").AppendLine(owner)
            .Append("From: ").AppendLine(origin)
            .Append("To: ").AppendLine(destination)
            .Append("Status: ").AppendLine(state.Status);
        if (state.Omitted > 0) report.AppendLine(CultureInfo.InvariantCulture, $"Earlier entries omitted: {state.Omitted}");
        foreach (var entry in state.Entries)
        {
            report.AppendLine(FormattableString.Invariant($"[{entry.Elapsed.TotalSeconds:F2}s] {entry.Summary}"));
            if (entry.IpcCaller != null) report.Append("IPC caller: ").AppendLine(entry.IpcCaller);
            if (entry.Detail != null) report.AppendLine(entry.Detail);
        }
        return report.ToString();
    }
}
