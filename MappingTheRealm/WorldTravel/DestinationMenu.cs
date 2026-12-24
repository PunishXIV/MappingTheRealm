using System;
using System.Collections.Generic;

namespace MappingTheRealm.Navigation.TravelUI;

internal sealed class DestinationMenu
{
    internal sealed class Expansion(uint id, string name)
    {
        internal uint Id => id;
        internal string Name => name;
        internal List<Region> Regions { get; } = [];

        internal Region? RegionById(uint? key)
        {
            if (key is not uint value) return null;
            for (int i = 0; i < Regions.Count; ++i)
                if (Regions[i].Id == value) return Regions[i];
            return null;
        }
    }

    internal sealed class Region(uint id, string name)
    {
        internal uint Id => id;
        internal string Name => name;
        internal int FirstRow { get; set; }
        internal List<(uint Id, string Label)> Areas { get; } = [];

        internal string? AreaName(uint territory)
        {
            for (int i = 0; i < Areas.Count; ++i)
                if (Areas[i].Id == territory) return Areas[i].Label;
            return null;
        }
    }

    private int rowNumber;
    internal List<Expansion> Expansions { get; } = [];

    internal Expansion? ExpansionById(uint? key)
    {
        if (key is not uint value) return null;
        for (int i = 0; i < Expansions.Count; ++i)
            if (Expansions[i].Id == value) return Expansions[i];
        return null;
    }

    internal (uint? Expansion, uint? Region) Location(uint territory)
    {
        foreach (var expansion in Expansions)
            foreach (var region in expansion.Regions)
                if (region.AreaName(territory) != null) return (expansion.Id, region.Id);
        return default;
    }

    internal void Add(uint id, uint expansionId, string expansionName, uint regionId, string regionName, string area)
    {
        if (string.IsNullOrWhiteSpace(expansionName) || string.IsNullOrWhiteSpace(regionName) ||
            string.IsNullOrWhiteSpace(area) || regionName.Contains("???", StringComparison.Ordinal) ||
            area.Contains("???", StringComparison.Ordinal))
            return;

        var expansion = ExpansionById(expansionId);
        if (expansion is null)
        {
            expansion = new(expansionId, expansionName);
            Expansions.Add(expansion);
        }
        var region = expansion.RegionById(regionId);
        if (region is null)
        {
            region = new(regionId, regionName);
            expansion.Regions.Add(region);
        }

        int index = region.Areas.Count;
        while (index > 0 && Comparer<string>.Default.Compare(region.Areas[index - 1].Label, area) > 0)
            --index;
        if (index == 0) region.FirstRow = rowNumber;
        ++rowNumber;
        region.Areas.Insert(index, (id, area));
    }

    internal void Finish()
    {
        Dictionary<string, int>? counts = null;
        Expansions.Sort(static (a, b) => a.Id.CompareTo(b.Id));
        foreach (var expansion in Expansions)
        {
            expansion.Regions.Sort(static (a, b) =>
            {
                int order = Comparer<string>.Default.Compare(a.Name, b.Name);
                if (order != 0) return order;
                order = Comparer<string>.Default.Compare(a.Areas[0].Label, b.Areas[0].Label);
                return order != 0 ? order : a.FirstRow.CompareTo(b.FirstRow);
            });
            foreach (var region in expansion.Regions)
            {
                if (region.Areas.Count < 2)
                    continue;
                counts ??= new(StringComparer.Ordinal);
                counts.Clear();
                foreach (var area in region.Areas)
                    counts[area.Label] = counts.GetValueOrDefault(area.Label) + 1;
                for (int i = 0; i < region.Areas.Count; ++i)
                {
                    var (id, label) = region.Areas[i];
                    if (counts[label] > 1)
                        region.Areas[i] = (id, $"{label} (T{id})");
                }
            }
        }
    }
}
