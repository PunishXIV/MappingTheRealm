using Dalamud.Bindings.ImGui;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace MappingTheRealm.Navigation;

internal sealed partial class ZonePage
{
    private ZoneBuildCalibration calibration = new();
    private int calibrationRevision = -1;
    private List<Area>? calibratedCatalog;

    private void DrawBuildEstimate(string label, IEnumerable<Area> areas, Dictionary<string, ZoneBuildCache>? cache)
    {
        var ground = session.Ground;
        var source = catalog!.Result;
        if (calibrationRevision != ground.PrebuildRevision || !ReferenceEquals(calibratedCatalog, source))
        {
            calibration = new();
            var samples = ground.GroundBuildSamples;
            foreach (var area in source)
            {
                if (samples.TryGetValue((area.Id, false), out var walking)) calibration.Record(area.Build, false, walking);
                if (samples.TryGetValue((area.Id, true), out var transfers)) calibration.Record(area.Build, true, transfers);
            }
            calibrationRevision = ground.PrebuildRevision;
            calibratedCatalog = source;
        }
        var prefs = NavigationPreferences.Current;
        int groundWorkers = prefs.Ground.WorkerCount;
        int flightWorkers = FlightMapBuilder.ResolveWorkerCount(prefs.Flight.BuildCores);
        bool jumps = prefs.Ground.AllowJumps;
        double seconds = 0;
        double groundSeconds = 0;
        double jumpSeconds = 0;
        double flightSeconds = 0;
        double fishingSeconds = 0;
        int count = 0;
        foreach (var area in areas)
        {
            var files = cache == null ? ZoneBuildCache.None
                : cache.GetValueOrDefault(area.Key) | cache.GetValueOrDefault(area.BuildKey);
            var build = area.Build.Estimate(groundWorkers, flightWorkers, jumps,
                prefs.Ground.AutoBuildFishing, files, calibration.Factor(area.Build, jumps));
            double pacedTotal = Math.Max(GroundMeshManager.PrebuildPollSeconds, build.Total);
            seconds += pacedTotal;
            groundSeconds += build.Ground + (pacedTotal - build.Total);
            jumpSeconds += build.Jumps;
            flightSeconds += build.Flight;
            fishingSeconds += build.Fishing;
            count++;
        }
        if (count == 0) return;
        var duration = EstimateTime(seconds);
        var culture = CultureInfo.CurrentCulture;
        var layouts = count == 1 ? L.T("1 layout") : string.Format(culture, L.T("{0} layouts"), count);
        ImGui.TextWrapped(string.Format(culture, L.T("{0} · {1} · about {2} of build time"), L.T(label), layouts, duration));
        var workers = string.Format(culture, L.T("{0} ground build workers · {1} flight build workers"), groundWorkers, flightWorkers);
        ImGui.TextWrapped(workers);
        var stages = new List<string>(4) { Stage("Ground and setup", groundSeconds) };
        if (jumps) stages.Add(Stage("Jumps", jumpSeconds));
        if (flightSeconds > 0) stages.Add(Stage("Flight", flightSeconds));
        if (fishingSeconds > 0) stages.Add(Stage("Fishing", fishingSeconds));
        ImGui.TextWrapped(string.Join(" · ", stages));
        if (ImGui.IsItemHovered())
        {
            var files = L.T(cache == null ? "Uses empty-cache timings." : "Cache reuse is estimated from existing files.");
            ImGui.SetTooltip($"{files}\n{L.T("Ground includes layout setup, cache checks and queue pacing. Jump work can overlap walking mesh generation, so the split is approximate.")}\n{L.T("The estimate learns from completed cold ground builds in this session. Pauses for free memory or the current zone are excluded.")}");
        }

        static string Stage(string name, double time) => $"{L.T(name)} {EstimateTime(time)}";
    }

    private static string EstimateTime(double seconds)
    {
        var culture = CultureInfo.CurrentCulture;
        if (seconds < 300)
        {
            int rounded = (int)Math.Ceiling(seconds / 5) * 5;
            if (rounded < 60) return string.Format(culture, L.T("{0} s"), rounded);
            if (rounded % 60 == 0) return string.Format(culture, L.T("{0} min"), rounded / 60);
            return string.Format(culture, L.T("{0} min {1} s"), rounded / 60, rounded % 60);
        }
        int step = seconds >= 3600 ? 15 : 1;
        int minutes = Math.Max(1, (int)Math.Round(seconds / 60 / step) * step);
        if (minutes < 60) return string.Format(CultureInfo.CurrentCulture, L.T("{0} min"), minutes);
        if (minutes % 60 == 0) return string.Format(CultureInfo.CurrentCulture, L.T("{0} h"), minutes / 60);
        return string.Format(CultureInfo.CurrentCulture, L.T("{0} h {1} min"), minutes / 60, minutes % 60);
    }
}
