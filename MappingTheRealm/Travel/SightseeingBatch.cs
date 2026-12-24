using System;
using System.Collections.Generic;
using System.Linq;

namespace MappingTheRealm.Navigation;

internal sealed class SightseeingBatch(DiscoveryDestination[] shown)
{
    private readonly List<DiscoveryDestination> remaining = new(shown);
    private readonly HashSet<uint> retried = [];
    private readonly List<DiscoveryDestination> failed = [];

    internal int Pending => remaining.Count;
    internal string Progress => $"{shown.Length - Pending - failed.Count}/{shown.Length} confirmed";

    internal DiscoveryDestination? Next(Func<DiscoveryDestination, bool> complete, Func<DiscoveryDestination, bool> open)
    {
        remaining.RemoveAll(entry => complete(entry));
        failed.RemoveAll(entry => complete(entry));
        if (Pending == 0 && failed.Count > 0)
            throw new InvalidOperationException($"{Progress}. No log credit after two attempts for {string.Join(", ", failed.Select(v => v.Name))}.");
        return remaining.FirstOrDefault(open);
    }

    internal void Missed(DiscoveryDestination entry)
    {
        remaining.Remove(entry);
        if (retried.Add(entry.Id)) remaining.Add(entry);
        else failed.Add(entry);
    }
}
