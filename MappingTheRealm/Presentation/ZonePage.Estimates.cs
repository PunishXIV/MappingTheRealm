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

    private (int Count, ZoneBuildTime Time) EstimateBuild(IEnumerable<Area> areas, Dictionary<string, ZoneBuildCache>? cache)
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
        int cores = prefs.Ground.WorkerCount;
        bool jumps = prefs.Ground.AllowJumps;
        double groundSeconds = 0;
        double jumpSeconds = 0;
        double flightSeconds = 0;
        double fishingSeconds = 0;
        int count = 0;
        foreach (var area in areas)
        {
            var files = cache == null ? ZoneBuildCache.None
                : cache.GetValueOrDefault(area.Key) | cache.GetValueOrDefault(area.BuildKey);
            var build = area.Build.Estimate(cores, cores, jumps,
                prefs.Ground.AutoBuildFishing, files, calibration.Factor(area.Build, jumps), prefs.Ground.JumpWorkerCount);
            double pacedTotal = Math.Max(GroundMeshManager.PrebuildPollSeconds, build.Total);
            groundSeconds += build.Ground + (pacedTotal - build.Total);
            jumpSeconds += build.Jumps;
            flightSeconds += build.Flight;
            fishingSeconds += build.Fishing;
            count++;
        }
        return (count, new(groundSeconds, jumpSeconds, flightSeconds, fishingSeconds));
    }

    private void DrawBuildEstimate(string label, IEnumerable<Area> areas, Dictionary<string, ZoneBuildCache>? cache)
    {
        var (count, time) = EstimateBuild(areas, cache);
        if (count == 0) return;
        var preferences = NavigationPreferences.Current.Ground;
        var duration = EstimateTime(time.Total);
        var culture = CultureInfo.CurrentCulture;
        var layouts = count == 1 ? L.T("1 layout") : string.Format(culture, L.T("{0} layouts"), count);
        ImGui.TextWrapped(string.Format(culture, L.T("{0} · {1} · about {2} of build time"), L.T(label), layouts, duration));
        ImGui.TextWrapped($"{L.T("Build speed")}: {L.T(preferences.Speed.ToString())}");
        var stages = new List<string>(4) { Stage("Ground and setup", time.Ground) };
        if (preferences.AllowJumps) stages.Add(Stage("Jumps", time.Jumps));
        if (time.Flight > 0) stages.Add(Stage("Flight", time.Flight));
        if (time.Fishing > 0) stages.Add(Stage("Fishing", time.Fishing));
        ImGui.TextWrapped(string.Join(" · ", stages));
        if (ImGui.IsItemHovered())
        {
            var files = L.T(cache == null ? "Uses empty-cache timings." : "Cache reuse is estimated from existing files.");
            ImGui.SetTooltip($"{files}\n{L.T("Ground includes layout setup, cache checks and queue pacing. Jump work can overlap walking mesh generation, so the split is approximate.")}\n{L.T("The estimate learns from completed cold ground builds in this session. Pauses for free memory or the current zone are excluded.")}");
        }

        static string Stage(string name, double seconds) => $"{L.T(name)} {EstimateTime(seconds)}";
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
