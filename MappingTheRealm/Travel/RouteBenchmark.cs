using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;

namespace MappingTheRealm;

internal sealed record BenchmarkCase(string Name, uint Territory, Vector3 Goal, string Mode = "Route", float Radius = 0)
{
    internal static BenchmarkCase[] World(IEnumerable<(uint Territory, string Name, Vector3 Position)> places, bool badPositions)
    {
        var cases = new List<BenchmarkCase>();
        foreach (var zone in places.GroupBy(p => p.Territory).OrderBy(g => g.Key))
        {
            var first = zone.OrderBy(p => p.Position.X).ThenBy(p => p.Position.Z).First();
            var far = zone.MaxBy(p => Vector3.DistanceSquared(p.Position, first.Position));
            cases.Add(new($"T{zone.Key} · {first.Name}", zone.Key, first.Position));
            if (far.Position != first.Position)
                cases.Add(new($"T{zone.Key} · {far.Name}", zone.Key, far.Position));
            if (badPositions)
                cases.Add(new($"T{zone.Key} · 15 below {first.Name}", zone.Key, first.Position - Vector3.UnitY * 15));
        }
        return cases.ToArray();
    }
}

internal sealed record RouteSample(double Milliseconds, bool Found, string Route, double Seconds, ulong Gil,
    double CpuMs, long Allocated, int Searches, int Rejected, double FrameworkMs, string? Error = null,
    Dictionary<string, double>? FrameworkByStageMs = null);

internal sealed record BenchmarkResult(BenchmarkCase Case, RouteSample[] Samples)
{
    internal double Mean => Samples.Average(s => s.Milliseconds);
    internal double Median => Percentile(Samples.Select(s => s.Milliseconds), .5);
    internal double P95 => Percentile(Samples.Select(s => s.Milliseconds), .95);
    internal double Worst => Samples.Max(s => s.Milliseconds);
    internal int Passed => Samples.Count(s => s.Error == null && s.Found == (Case.Mode != "Blocked"));

    internal static double Percentile(System.Collections.Generic.IEnumerable<double> values, double fraction)
    {
        var sorted = values.Order().ToArray();
        if (sorted.Length == 0) return 0;
        if (fraction == .5) return (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
        return sorted[(int)Math.Ceiling(sorted.Length * fraction) - 1];
    }
}

internal sealed record BenchmarkRun(string Map, uint Territory, Vector3 Origin, int Workers, DateTime Started,
    BenchmarkResult[] Results, double IdleFrameMs, double FrameMs, double P95FrameMs)
{
    private static readonly JsonSerializerOptions Json = new() { IncludeFields = true };
    private static string FileName(string directory, bool baseline) =>
        Path.Combine(directory, baseline ? "route-benchmark.json" : "route-benchmark-latest.json");

    internal void Save(string directory, bool baseline)
    {
        if (!IsValid) throw new InvalidDataException("Cannot save an incomplete benchmark.");
        var path = FileName(directory, baseline);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this, Json));
        File.Move(path + ".tmp", path, true);
    }

    internal static BenchmarkRun? Load(string directory, bool baseline)
    {
        var path = FileName(directory, baseline);
        if (!File.Exists(path)) return null;
        var run = JsonSerializer.Deserialize<BenchmarkRun>(File.ReadAllText(path), Json);
        return run is { IsValid: true } ? run : throw new InvalidDataException($"Invalid benchmark file {Path.GetFileName(path)}.");
    }

    internal bool IsValid => !string.IsNullOrEmpty(Map) && Territory > 0 && float.IsFinite(Origin.LengthSquared()) &&
        Results is { Length: > 0 } && Results.All(r => r is { Case: { Territory: > 0, Mode: "Ground" or "Flight" or "Route" or "Blocked" or "NPC" },
            Samples.Length: >= 1 and <= 30 } && r.Samples.All(s => s != null) &&
            float.IsFinite(r.Case.Goal.LengthSquared()) && r.Case.Radius >= 0);

    internal bool MatchesMap(string map, uint territory) => Map == map && Territory == territory;

    internal bool Matches(string map, uint territory, Vector3 origin) =>
        MatchesMap(map, territory) && Vector3.DistanceSquared(Origin, origin) <= 0.25f;
}

internal sealed class RouteMetrics
{
    internal static readonly AsyncLocal<RouteMetrics?> Current = new();
    private int searches, rejected;
    private readonly Dictionary<string, double> waits = [];
    internal int Searches => searches;
    internal int Rejected => rejected;
    internal Dictionary<string, double> SnapshotWaits()
    {
        lock (waits) return new(waits);
    }

    internal void Search(bool found)
    {
        Interlocked.Increment(ref searches);
        if (!found) Interlocked.Increment(ref rejected);
    }

    internal static Func<T> Timed<T>(Func<T> callback, [CallerMemberName] string stage = "")
    {
        if (Current.Value is not { } metrics) return callback;
        var queued = Stopwatch.GetTimestamp();
        return () =>
        {
            var ms = (Stopwatch.GetTimestamp() - queued) * 1000d / Stopwatch.Frequency;
            lock (metrics.waits)
                metrics.waits[stage] = metrics.waits.GetValueOrDefault(stage) + ms;
            var previous = Current.Value;
            Current.Value = metrics;
            try { return callback(); }
            finally { Current.Value = previous; }
        };
    }
}
