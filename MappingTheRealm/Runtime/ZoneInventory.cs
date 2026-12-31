using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace MappingTheRealm.Navigation;

internal readonly record struct ZoneFiles(long Ground, long Jumps, long Layout, int Variants, long States = 0)
{
    internal long Bytes => Ground + Jumps + Layout + States;

    internal long? FlightBytes(bool supported) => !supported ? null : Variants == 0 ? 0 : Layout;

    internal static Dictionary<string, ZoneFiles> Scan(string directory, CancellationToken token,
        Dictionary<string, ZoneBuildCache>? buildCache = null)
    {
        var index = new Dictionary<string, ZoneFiles>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            token.ThrowIfCancellationRequested();
            string stem = Path.GetFileNameWithoutExtension(file.Name);
            string key = stem;
            var ext = file.Extension.ToLowerInvariant();
            if (buildCache != null && file.Length > 0)
            {
                var part = ext switch
                {
                    ".ground" => ZoneBuildCache.Ground,
                    ".groundjumps" => ZoneBuildCache.Jumps,
                    ".navmesh" => ZoneBuildCache.Layout,
                    ".colliders" => ZoneBuildCache.Colliders,
                    ".groundfishingstands" => ZoneBuildCache.Fishing,
                    _ => ZoneBuildCache.None
                };
                if (part != ZoneBuildCache.None) buildCache[stem] = buildCache.GetValueOrDefault(stem) | part;
            }
            if (ext is ".navmesh" or ".colliders" or ".flightvariants")
            {
                int first = stem.IndexOf("__", StringComparison.Ordinal);
                int second = first < 0 ? -1 : stem.IndexOf("__", first + 2, StringComparison.Ordinal);
                if (second > 0) key = stem[..second];
            }
            else if (ext is not (".ground" or ".groundtiles" or ".groundvariants" or ".groundjumps" or ".groundwaves")) continue;
            else if (stem.EndsWith("_district", StringComparison.OrdinalIgnoreCase) ||
                stem.EndsWith("_division1", StringComparison.OrdinalIgnoreCase) ||
                stem.EndsWith("_division2", StringComparison.OrdinalIgnoreCase))
                key = stem[..stem.LastIndexOf('_')];
            var row = index.GetValueOrDefault(key);
            index[key] = ext switch
            {
                ".colliders" => row with { Layout = row.Layout + file.Length },
                ".navmesh" => row with { Layout = row.Layout + file.Length, Variants = row.Variants + 1 },
                ".groundvariants" or ".flightvariants" => row with { States = row.States + file.Length },
                ".ground" or ".groundtiles" => row with { Ground = row.Ground + file.Length },
                _ => row with { Jumps = row.Jumps + file.Length }
            };
        }
        return index;
    }
}
