using System;
using System.Collections.Generic;

namespace MappingTheRealm.Navigation;

[Flags]
internal enum ZoneBuildCache { None = 0, Ground = 1, Jumps = 2, Layout = 4, Colliders = 8, Fishing = 16 }

internal enum ZoneBuildKind { Interior, Arena, Dungeon, City, Field, FieldVariant }

internal readonly record struct GroundBuildSample(double Seconds, int Workers, int JumpWorkers = 0);

internal readonly record struct ZoneBuildTime(double Ground, double Jumps, double Flight, double Fishing)
{
    internal double Total => Ground + Jumps + Flight + Fishing;
}

internal readonly record struct ZoneBuildEstimate(uint Territory, ZoneBuildKind Kind, int MapScale, bool Flight, bool Fishing)
{
    internal uint BaseField { get; init; }

    internal static ZoneBuildKind Classify(uint use, uint contentType, bool fieldLayout) => use switch
    {
        0 or 13 or 21 or 23 => ZoneBuildKind.City,
        1 or 41 or 47 or 48 or 49 or 60 or 61 => ZoneBuildKind.Field,
        _ when fieldLayout => ZoneBuildKind.FieldVariant,
        2 or 14 or 15 or 30 or 32 => ZoneBuildKind.Interior,
        _ when contentType is 2 or 5 or 6 or 21 or 30 or 37 => ZoneBuildKind.Dungeon,
        _ when contentType != 0 || use is 27 or 28 or 37 => ZoneBuildKind.Arena,
        _ => ZoneBuildKind.Interior,
    };

    private double Footprint => MapScale > 0 ? Math.Clamp(100d / MapScale, .65, 1.6) : 1;

    internal double GroundSeconds(int workers, bool jumps, int jumpWorkers = 0)
    {
        var (walking, transfers) = ReferenceGroundSeconds();
        return walking * WorkerScale(workers) + (jumps ? transfers * WorkerScale(jumpWorkers > 0 ? jumpWorkers : workers) : 0);
    }

    private (double Walking, double Transfers) ReferenceGroundSeconds()
    {
        return (BaseField == 0 ? Territory : BaseField) switch
        {
            134 => (13d, 18d),
            141 => (12d, 44d),
            148 => (20d, 52d),
            155 => (80d, 225d),
            628 => (7d, 41d),
            _ => Kind switch
            {
                ZoneBuildKind.Field => (14d * Footprint, 34d * Footprint),
                ZoneBuildKind.FieldVariant => (14d * Footprint, 41d * Footprint),
                ZoneBuildKind.City => (5d * Footprint, 10d * Footprint),
                ZoneBuildKind.Dungeon => (5d * Footprint, 8d * Footprint),
                ZoneBuildKind.Arena => (2d * Footprint, 4d * Footprint),
                _ => (1d * Footprint, 2d * Footprint)
            }
        };
    }

    private static double WorkerScale(int workers) => Math.Pow(11d / workers, .65);

    internal ZoneBuildTime Estimate(int groundWorkers, int flightWorkers, bool jumps, bool fishing,
        ZoneBuildCache cache, double groundFactor = 1, int jumpWorkers = 0)
    {
        var layoutCache = ZoneBuildCache.Layout | ZoneBuildCache.Colliders;
        bool reuseGround = (cache & ZoneBuildCache.Ground) != 0;
        bool buildJumps = jumps && (!reuseGround || (cache & ZoneBuildCache.Jumps) == 0);
        var (walking, transfers) = ReferenceGroundSeconds();
        double scale = WorkerScale(groundWorkers) * groundFactor;
        double jumpScale = WorkerScale(jumpWorkers > 0 ? jumpWorkers : groundWorkers) * groundFactor;
        double setup = (Kind is ZoneBuildKind.Field or ZoneBuildKind.FieldVariant ? 2 : .6) * Footprint;
        double ground = setup + (reuseGround ? .6 * Footprint : walking * scale);
        double flight = Flight && (cache & layoutCache) != layoutCache
            ? 3 * Footprint * WorkerScale(flightWorkers) : 0;
        double fishingTime = fishing && Fishing && (cache & ZoneBuildCache.Fishing) == 0 ? 8 * Footprint : 0;
        return new(ground, buildJumps ? transfers * jumpScale : 0, flight, fishingTime);
    }
}

internal sealed class ZoneBuildCalibration
{
    private readonly Dictionary<(uint Territory, bool Jumps), double> measured = [];
    private readonly Dictionary<(ZoneBuildKind Kind, bool Jumps), (double LogSum, int Count)> groups = [];

    internal void Record(ZoneBuildEstimate zone, bool jumps, GroundBuildSample sample)
    {
        double ratio = sample.Seconds / zone.GroundSeconds(sample.Workers, jumps, sample.JumpWorkers);
        measured.Add((zone.Territory, jumps), ratio);
        var key = (zone.Kind, jumps);
        var (logSum, count) = groups.GetValueOrDefault(key);
        groups[key] = (logSum + Math.Log(Math.Clamp(ratio, .25, 4)), count + 1);
    }

    internal double Factor(ZoneBuildEstimate zone, bool jumps)
    {
        if (measured.TryGetValue((zone.Territory, jumps), out double ratio)) return ratio;
        var (logSum, count) = groups.GetValueOrDefault((zone.Kind, jumps));
        return Math.Exp(logSum / (count + 3));
    }
}
