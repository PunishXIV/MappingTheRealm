using System;
using System.Diagnostics;

namespace MappingTheRealm.Navigation;

internal sealed class NavigationActivity(NavigationSession session)
{
    internal enum Result { None, Arrived, Failed, Stopped }

    private const double ResultSeconds = 10;
    private bool wasRunning;
    private long startedAt, finishedAt;
    private TravelReport? report;

    internal bool Running { get; private set; }
    internal string Title { get; private set; } = string.Empty;
    internal int Step { get; private set; }
    internal int Count { get; private set; }
    internal float Progress => Count == 0 ? 0 : (float)Step / Count;
    internal TimeSpan Elapsed => Running ? Stopwatch.GetElapsedTime(startedAt) : Duration;
    internal TimeSpan Duration { get; private set; }
    internal Result Outcome { get; private set; }
    internal string OutcomeTitle { get; private set; } = string.Empty;
    internal string OutcomeDetail { get; private set; } = string.Empty;
    internal bool ShowingOutcome => Outcome == Result.Failed ||
        Outcome != Result.None && Stopwatch.GetElapsedTime(finishedAt).TotalSeconds < ResultSeconds;
    internal int OutcomeSecondsLeft => (int)Math.Ceiling(ResultSeconds - Stopwatch.GetElapsedTime(finishedAt).TotalSeconds);

    internal void Dismiss() => Outcome = Result.None;

    internal void Update()
    {
        var travel = session.Travel;
        Running = travel.IsPathing || session.Movement.TaskInProgress || session.Follower.Waypoints.Count > 0;
        if (Running && !wasRunning)
        {
            startedAt = Stopwatch.GetTimestamp();
            Outcome = Result.None;
            report = null;
        }
        if (travel.IsPathing && travel.LatestReport is { } latest) report = latest;
        if (Running)
        {
            var steps = travel.UiRouteSteps;
            Count = steps.Length;
            Step = Math.Clamp(travel.UiRouteStepIndex, 0, Math.Max(0, Count - 1));
            Title = report?.Read().Status is { Length: > 0 } status ? status
                : session.Follower.Waypoints.Count > 0 ? "Moving" : "Planning route";
        }
        else if (wasRunning)
            Duration = Stopwatch.GetElapsedTime(startedAt);
        if (!Running && report?.Read() is { Active: false } done)
        {
            (Outcome, OutcomeTitle, OutcomeDetail) = done.Status switch
            {
                "Route complete" => (Result.Arrived, "Arrived", report.Title),
                "Route failed" => (Result.Failed, "Travel stopped", done.Entries.Length > 0 ? done.Entries[^1].Detail ?? "No route found." : "No route found."),
                _ => (Result.Stopped, done.Status, report.Title),
            };
            finishedAt = Stopwatch.GetTimestamp();
            report = null;
        }
        wasRunning = Running;
    }
}
