using System.Diagnostics;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed class FishingBuildActivity(uint territory)
{
    internal readonly record struct Snapshot(uint Territory, string Stage, int Done, int Total, double Seconds, bool Finished);

    private readonly object gate = new();
    private readonly long started = Stopwatch.GetTimestamp();
    private string stage = "Preparing fishing cache";
    private int done, total;
    private double? elapsed;

    internal Snapshot Progress
    {
        get
        {
            lock (gate) return new(territory, stage, done, total, elapsed ?? Stopwatch.GetElapsedTime(started).TotalSeconds, elapsed.HasValue);
        }
    }

    internal void Stage(string name, int count = 0)
    {
        lock (gate)
        {
            stage = name;
            done = 0;
            total = count;
        }
    }

    internal void Advance(int count = 1)
    {
        lock (gate) done += count;
    }

    internal void Finish(string message)
    {
        lock (gate)
        {
            stage = message;
            elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        }
    }
}
