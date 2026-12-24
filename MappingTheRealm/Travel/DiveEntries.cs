using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Entry = (System.Numerics.Vector3 Surface, System.Numerics.Vector3 Underwater);

namespace MappingTheRealm;

internal static class DiveEntries
{
    private static readonly Vector3[] RingOffsets = BuildRingOffsets();

    internal static Entry[] Find(Vector3 start, Vector3 goal, Vector3 water, List<Vector3>? shorePath,
        Func<Vector3, Entry?> probe, CancellationToken token)
    {
        Span<Vector3> surfaces = stackalloc Vector3[160];
        Span<Entry> best = stackalloc Entry[8];
        Span<float> scores = stackalloc float[best.Length];
        int accepted = 0, count = 0;
        foreach (var point in SampleWaterEntries(start, water, shorePath))
        {
            token.ThrowIfCancellationRequested();
            if (probe(point) is not { } entry || NearSurface(surfaces[..accepted], entry.Surface))
                continue;
            if (accepted == surfaces.Length)
            {
                var larger = new Vector3[accepted * 2];
                surfaces.CopyTo(larger);
                surfaces = larger;
            }
            surfaces[accepted++] = entry.Surface;

            var score = Vector3.Distance(start, entry.Surface) + Vector3.Distance(entry.Underwater, goal);
            int at = count;
            while (at > 0 && score.CompareTo(scores[at - 1]) < 0)
                --at;
            if (at == best.Length)
                continue;
            if (count < best.Length)
                ++count;
            for (int i = count - 1; i > at; --i)
            {
                best[i] = best[i - 1];
                scores[i] = scores[i - 1];
            }
            best[at] = entry;
            scores[at] = score;
        }
        return best[..count].ToArray();
    }

    private static bool NearSurface(ReadOnlySpan<Vector3> surfaces, Vector3 point)
    {
        foreach (var surface in surfaces)
            if (Vector3.DistanceSquared(surface, point) < 64f)
                return true;
        return false;
    }

    private static IEnumerable<Vector3> SampleWaterEntries(Vector3 start, Vector3 water, List<Vector3>? shorePath)
    {
        yield return water;
        if (shorePath is not null)
        {
            var previous = start;
            foreach (var point in shorePath)
            {
                var length = Vector3.Distance(previous, point);
                for (var offset = 0f; offset < length; offset += 8f)
                {
                    var sample = Vector3.Lerp(previous, point, offset / length);
                    if (MathF.Abs(sample.Y - water.Y) < 2f)
                        yield return sample with { Y = water.Y };
                }
                previous = point;
            }
        }

        foreach (var offset in RingOffsets)
            yield return water + offset;
    }

    private static Vector3[] BuildRingOffsets()
    {
        ReadOnlySpan<float> radii = [4f, 8f, 16f, 32f, 64f, 128f, 256f, 384f, 448f];
        var offsets = new Vector3[radii.Length * 16];
        int index = 0;
        foreach (var radius in radii)
        {
            for (var direction = 0; direction < 16; direction++)
            {
                var angle = direction * (MathF.Tau / 16f);
                offsets[index++] = new Vector3(MathF.Cos(angle) * radius, 0, MathF.Sin(angle) * radius);
            }
        }
        return offsets;
    }
}
