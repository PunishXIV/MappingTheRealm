using System;
using System.Collections.Generic;
using System.Linq;
using MappingTheRealm.Ipc;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    private static readonly Dictionary<string,MovementOptions> RoutePolicies = new()
    {
        ["Fastest"] = new() { PreferFastest = true },
        ["Cheapest"] = new() { PreferCheapest = true },
        ["Balanced"] = new() { MinimumPaidTravelSavingsSeconds = 30 },
        ["Without teleport"] = new() { UseAetherytes = false },
        ["Immersive"] = new() { UseAetherytes = false, UseAethernet = false },
        ["Ground only"] = new() { UseFlight = false, UseAetherytes = false, UseAethernet = false, UseWarps = false, UseChocoboPorter = false }
    };
    internal IEnumerable<string> ProfileNames => configuration.Profiles.Keys.Prepend("Current settings");
    internal bool ProfileNameTaken(string name) => ProfileNames.Concat(RoutePolicies.Keys).Contains(name, StringComparer.OrdinalIgnoreCase);

    private MappingConfiguration Resolve(string? owner, MovementOptions? options)
    {
        var profile = options?.Profile ?? (owner == UiOwner ? configuration.ActiveProfile : null);
        var config = CurrentConfiguration();
        if (profile != null && profile != "Current settings")
        {
            if (!RoutePolicies.TryGetValue(profile,out var policy) && !configuration.Profiles.TryGetValue(profile,out policy))
                throw new ArgumentException($"Unknown travel profile '{profile}'.");
            config = config.WithMovementOptions(policy);
        }
        return config.WithMovementOptions(options);
    }
}
