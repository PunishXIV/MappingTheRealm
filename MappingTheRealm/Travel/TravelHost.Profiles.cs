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

    private MappingConfiguration Resolve(string? owner, MovementOptions? options, TravelReport? report = null)
    {
        var profile = options?.Profile;
        var config = report?.PlaybackSettings ?? CurrentConfiguration();
        MovementOptions? policy = null;
        if (profile != null && profile != "Current settings")
        {
            if (!RoutePolicies.TryGetValue(profile,out policy) && !configuration.Profiles.TryGetValue(profile,out policy))
                throw new ArgumentException($"Unknown travel profile '{profile}'.");
            config = config.WithMovementOptions(policy);
        }
        var effective = config.ForRequest(options, fromPlugin: owner != UiOwner);
        if (report?.Request is { } request)
            report.Request = request with { Effective = effective };
        if (report != null)
            report.Settings = Navigation.Settings.WorldTravelConfig.Replay.Capture(effective, policy, options, owner == UiOwner);
        return effective;
    }
}
