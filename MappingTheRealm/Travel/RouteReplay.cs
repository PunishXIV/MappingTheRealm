using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MappingTheRealm.Ipc;

namespace MappingTheRealm;

internal sealed record ReplayTarget(uint Territory = 0, Vector3? Position = null, uint BaseId = 0, float Range = 0,
    float? Radius = null, bool? IncludeHeight = null, uint[]? Ids = null, int? Ward = null, int? Plot = null,
    int? Room = null, bool Subdivision = false, bool? Fly = null, Vector3[]? Points = null);

internal sealed record ReplayRequest(int Version, string Method, string Caller, uint OriginTerritory, Vector3? Origin,
    ReplayTarget? Destination, MovementOptions? Options, MappingConfiguration? Effective = null,
    int? MinimumTeleportDistance = null, float? MaxWalkDistance = null)
{
    internal bool Supported => Destination is { } d && (Method switch
    {
        "PathToNearestInteractable" or "PathToNearestEnpc" or "PathToNearestEobj" => d.Ids is { Length: > 0 },
        "PathToEnpc" => d.BaseId > 0,
        "PathToNearestMender" => true,
        _ when d.Territory == 0 => false,
        "Travel" or "PathToTerritory" => true,
        "PathToArea" => d.Position.HasValue && d.Radius > 0,
        "PathToInteractableById" => d.BaseId > 0,
        "PathToInteractable" or "Approach interactable" or "Travel to place" => d.BaseId > 0 && d.Position.HasValue,
        "PathToAnyInteractable" => d.Position.HasValue && d.Ids is { Length: > 0 },
        "PathTo" or "PathToAllowPartial" or "Travel to map flag" => d.Position.HasValue,
        "PathToHousing" => d.Position.HasValue && d.Ward > 0,
        "PathToHousingInteractable" => d.Position.HasValue && d.Ward > 0 && d.BaseId > 0,
        "Travel to plot" or "PathToHousingPlot" => d.Plot is >= 1 and <= 60 && d.Ward > 0,
        "PathToApartment" => d.Room >= 0 && d.Ward > 0,
        "MoveTo" => d.Position.HasValue && d.Fly.HasValue,
        "MoveAlongPath" => d.Points is { Length: > 0 } && d.Fly.HasValue,
        "Travel to discovery" or "Visit sightseeing vista" => d.Position.HasValue && d.Radius > 0,
        _ => false
    });
}

internal sealed record RouteReplay(int Version, string? IpcCaller, TravelReport.Frame[] Frames, TravelReport.Plan[] Paths,
    TravelReport.Snapshot Activity)
{
    internal static readonly JsonSerializerOptions Json = new() { IncludeFields = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly string[] Issues = ["fail", "stuck", "stall", "reject", "no route", "replan", "retry"];
    internal ReplayRequest? Request { get; private set; }
    internal bool Legacy { get; private set; }
    internal bool Detailed { get; private set; }
    internal long Duration => Math.Max(Frames.LastOrDefault()?.Ms ?? 0, Events.LastOrDefault());
    internal long[] Events { get; private set; } = [];
    internal int[] Failures { get; private set; } = [];

    internal static RouteReplay Load(string file)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length > 128L << 20) throw new InvalidDataException("Replay ZIP exceeds 128 MiB.");
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        byte[]? Read(string name, int limit)
        {
            if (zip.GetEntry(name) is not { } entry) return null;
            if (entry.Length > limit) throw new InvalidDataException($"{name} is too large.");
            using var input = entry.Open();
            var data = new byte[(int)entry.Length];
            input.ReadExactly(data);
            if (input.ReadByte() != -1) throw new InvalidDataException($"Invalid size for {name}.");
            return data;
        }

        var bytes = Read("route.json", 32 << 20) ?? throw new InvalidDataException("Choose an MTR replay ZIP containing route.json.");
        var r = JsonSerializer.Deserialize<RouteReplay>(bytes, Json);
        if (r is not { Version: 1, Frames: not null, Paths: not null, Activity.Entries: not null })
            throw new InvalidDataException("Unsupported or incomplete route.json.");
        static bool Safe(Vector3 v) => v.LengthSquared() <= 100000f * 100000f;
        const long maxTime = 7L * 24 * 3600000;
        long last = 0;
        foreach (var f in r.Frames)
        {
            if (f == null || !Safe(f.Position) || !float.IsFinite(f.Yaw) || f.Ms < last || f.Ms > maxTime ||
                f.Path < 0 || f.Path > r.Paths.Length || f.Next < 0)
                throw new InvalidDataException("Invalid replay frame.");
            last = f.Ms;
        }
        for (int i = 0; i < r.Paths.Length; i++)
            if (r.Paths[i] is not { Points: { } path } plan || plan.Id != i + 1 || !path.All(Safe))
                throw new InvalidDataException("Invalid replay path.");
        if (r.Frames.Length > 0 && zip.GetEntry("frames.csv") is { Length: > 0 and <= 33554432 } &&
            r.DetailedFrames(Read("frames.csv", 32 << 20)!) is { } samples)
            r = r with { Frames = samples, Detailed = true };
        r.Events = r.Activity.Entries.Select(e => e?.Summary == null ? throw new InvalidDataException("Missing event.") : (long)e.Elapsed.TotalMilliseconds).ToArray();
        if (r.Events.Any(t => t < 0 || t > maxTime) || !r.Events.SequenceEqual(r.Events.Order()))
            throw new InvalidDataException("Invalid replay timeline.");
        r.Failures = Enumerable.Range(0, r.Events.Length).Where(i =>
            Issues.Any(s =>
                r.Activity.Entries[i].Summary.Contains(s, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (Read("request.json", 2 << 20) is { } request)
        {
            r.Request = JsonSerializer.Deserialize<ReplayRequest>(request, Json);
            if (r.Request is not { Version: 1, Method.Length: <= 120, Caller.Length: <= 256 } q ||
                q.Origin is { } o && !Safe(o) || q.Destination is { } d &&
                (d.Position is { } p && !Safe(p) || d.Points?.All(Safe) == false || d.Ids?.Length > 4096 ||
                 d.Range < 0 || d.Radius < 0 || d.Ward is < 1 or > 100) ||
                q.Effective is { ExcludedAetheryteIds: null } || q.Options?.MaxGroundSnapDistance < 0 || q.Options?.InteractionRange < 0)
                throw new InvalidDataException("Invalid replay request.");
        }
        else
        {
            r.Legacy = true;
            if (Read("report.txt", 8 << 20) is { } report)
                r.Request = r.Recover(System.Text.Encoding.UTF8.GetString(report), Read("settings.json", 1 << 20));
        }
        return r;
    }

    private TravelReport.Frame[]? DetailedFrames(byte[] csv)
    {
        using var reader = new StreamReader(new MemoryStream(csv));
        if (reader.ReadLine()?.StartsWith("ms,dt,territory,map,x,y,z,yaw,", StringComparison.Ordinal) != true) return null;
        var frames = new List<TravelReport.Frame>();
        var culture = CultureInfo.InvariantCulture;
        var i = 0;
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split(',', 17);
            if (fields.Length != 17 || !long.TryParse(fields[0], culture, out var ms) ||
                ms < (frames.Count == 0 ? 0 : frames[^1].Ms) || ms > Frames[^1].Ms + 1500 ||
                !uint.TryParse(fields[2], culture, out var zone) || !uint.TryParse(fields[3], culture, out var map) ||
                !float.TryParse(fields[4], culture, out var x) || !float.TryParse(fields[5], culture, out var y) ||
                !float.TryParse(fields[6], culture, out var z) || !float.TryParse(fields[7], culture, out var yaw) ||
                !float.IsFinite(yaw) || !(new Vector3(x, y, z).LengthSquared() <= 100000f * 100000f) ||
                !int.TryParse(fields[15], culture, out var next) || next < 0 || frames.Count >= 250000)
                return null;
            while (i + 1 < Frames.Length && Frames[i + 1].Ms <= ms) i++;
            var f = Frames[i];
            if (zone != f.Zone || map != f.Map) return null;
            var mode = fields[10] == "True" ? "Jump" : fields[11] == "True" ? "Sprint" : f.Mode;
            frames.Add(f with { Ms = ms, Position = new(x, y, z), Yaw = yaw, Mode = mode, Next = next });
        }
        return frames.Count > Frames.Length && frames[^1].Ms >= Frames[^1].Ms ? frames.ToArray() : null;
    }

    internal int FrameIndex(long ms)
    {
        int lo = 0, hi = Frames.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Frames[mid].Ms <= ms) lo = mid + 1;
            else hi = mid;
        }
        return Math.Max(0, lo - 1);
    }

    internal static bool Continuous(TravelReport.Frame a, TravelReport.Frame b) =>
        a.Zone == b.Zone && a.Map == b.Map && b.Ms - a.Ms <= 1500 && Vector3.DistanceSquared(a.Position, b.Position) < 40 * 40;

    internal (Vector3 Position, float Yaw, float Speed) At(int i, long ms)
    {
        var a = Frames[i];
        if (i + 1 >= Frames.Length || !Continuous(a, Frames[i + 1])) return (a.Position, a.Yaw, 0);
        var b = Frames[i + 1];
        var dt = Math.Max(1, b.Ms - a.Ms);
        var t = Math.Clamp((float)(ms - a.Ms) / dt, 0, 1);
        return (Vector3.Lerp(a.Position, b.Position, t), a.Yaw + MathF.IEEERemainder(b.Yaw - a.Yaw, MathF.Tau) * t,
            Vector3.Distance(a.Position, b.Position) * 1000 / dt);
    }

    private ReplayRequest? Recover(string text, byte[]? settings)
    {
        var lines = text.Split('\n', 12);
        string Field(string key) => lines.FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?[key.Length..].Trim() ?? "";
        var method = Field("Request: ");
        if (method == "" || method == "Navigation recording") return null;
        var from = Field("From: ");
        var to = Field("To: ");
        static string Match(string s, string pattern) => Regex.Match(s, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200)).Groups[1].Value;
        static uint Id(string s, string prefix) => uint.TryParse(Match(s, prefix + @"(\d+)"), out var n) ? n : 0;
        static float? Number(string s) => float.TryParse(s.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) && float.IsFinite(n) ? n : null;
        static Vector3? Point(string s)
        {
            var v = Match(s, @"<([^<>]{1,120})>").Split([", ", ". ", "; "], StringSplitOptions.None);
            return v.Length == 3 && Number(v[0]) is { } x && Number(v[1]) is { } y && Number(v[2]) is { } z ? new(x, y, z) : null;
        }
        var first = Frames.FirstOrDefault();
        var zone = Id(from, @"\bT");
        var pos = Point(to);
        if (method == "Travel to map flag" && Number(Match(to, @"X ([-\d.,Ee+]+), Z")) is { } x &&
            Number(Match(to, @"Z ([-\d.,Ee+]+)")) is { } z) pos = new(x, 0, z);
        var territory = method == "MoveTo" ? zone : Id(to, @"\bT");
        var ward = Id(to, "ward ");
        var target = new ReplayTarget(territory, to.Contains("<lookup by ID>") ? Vector3.Zero : pos,
            Id(to, "base ID "), Number(Match(to, @"range ([\d.,Ee+-]+)")) ?? 0,
            Number(Match(to, @"radius ([\d.,Ee+-]+)")), Ward: ward > 0 ? (int)ward : null);
        var flags = Match(text, @"(?:^|\n)(Mount (?:True|False), flight [^\r\n]+(?:[\r\n]+Mount available here [^\r\n]+)?(?:[\r\n]+Connection checks [^\r\n]+)?)");
        bool? Flag(string name) => bool.TryParse(Match(flags, name + " (True|False)"), out var b) ? b : null;
        int? Limit(string name) => int.TryParse(Match(flags, name + @" (\d+)"), out var n) ? n : null;
        var teleportDistance = Limit("minimum teleport distance");
        float? walkDistance = null;
        var excluded = Regex.Match(flags, @"excluded aetherytes \[([\d, ]*)\]");
        var options = new MovementOptions { UseMount = Flag("Mount"), UseFlight = Flag("flight"), UseJumps = Flag("jumps"),
            UseSprint = Flag("sprint"), UseAetherytes = Flag("teleport"), UseAethernet = Flag("aethernet"),
            UseWarps = Flag("warps"), UseChocoboPorter = Flag("porter"), UseConnectionCheck = Flag("Connection checks"),
            MinMountDistance = (uint?)Limit("minimum mount distance"), MinimumGilReserve = Limit("minimum gil reserve"),
            MinimumPaidTravelSavingsSeconds = Limit("minimum paid travel savings"),
            PreferCheapest = Flag("prefer cheapest"), PreferFastest = Flag("prefer fastest"),
            ExcludedAetheryteIds = excluded.Success ? excluded.Groups[1].Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => uint.Parse(s, CultureInfo.InvariantCulture)).ToArray() : null };
        if (settings != null)
        {
            using var doc = JsonDocument.Parse(settings);
            if (doc.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("RouteResolved", out var resolved)
                && resolved.ValueKind == JsonValueKind.True && root.TryGetProperty("Travel", out var travel))
            {
                var values = travel.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetProperty("Effective"));
                if (values.TryGetValue("MinimumTeleportDistance", out var distance)) teleportDistance = distance.GetInt32();
                if (values.TryGetValue("MaxWalkDistance", out var walk)) walkDistance = walk.GetSingle();
                values.TryAdd("ExcludedAetheryteIds", JsonSerializer.SerializeToElement(options.ExcludedAetheryteIds));
                options = JsonSerializer.Deserialize<MovementOptions>(JsonSerializer.Serialize(values), Json) ?? options;
            }
        }
        return new(1, method, IpcCaller ?? Field("Caller: "), zone == 0 ? first?.Zone ?? 0 : zone,
            Point(from) ?? first?.Position, target, options, MinimumTeleportDistance: teleportDistance, MaxWalkDistance: walkDistance);
    }
}
