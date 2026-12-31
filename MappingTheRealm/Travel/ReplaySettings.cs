using System;
using System.Collections.Generic;
using System.Linq;
using MappingTheRealm.Ipc;
using MappingTheRealm.Navigation;
using MappingTheRealm.Navigation.Settings;

namespace MappingTheRealm;

internal sealed class ReplaySettings
{
    internal sealed record Value(object? Shared, object? Character, object Effective, string Source);
    internal sealed record Change(string Setting, object Before, object After, string Source, string Scope);
    internal sealed record Snapshot(string CharacterFileAtLoad, string[] InheritedAtLoad, bool RouteResolved,
        Dictionary<string, Value> Travel, object Navigation, Change[] RecentChanges);

    private readonly WorldTravelSettings shared;
    private readonly WorldTravelSettings current;
    private readonly string fileState;
    private readonly string[] inherited;
    private readonly HashSet<string> edited = [];
    private readonly Queue<Change> changes = new();
    private Dictionary<string, object> previous;

    internal ReplaySettings(WorldTravelSettings defaults, WorldTravelSettings settings, string fileState,
        IEnumerable<string>? fileKeys = null, ReplaySettings? sharedHistory = null)
    {
        shared = defaults;
        current = settings;
        this.fileState = fileState;
        previous = Saved(current);
        if (sharedHistory != null)
            lock (sharedHistory.changes)
                foreach (var change in sharedHistory.changes)
                    changes.Enqueue(change);
        inherited = current == shared ? [] : previous.Keys.Except(fileKeys ?? [], StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static Dictionary<string, object> Saved(WorldTravelSettings s) => new()
    {
        [nameof(s.UseMount)] = s.UseMount,
        [nameof(s.UseMountRoulette)] = s.UseMountRoulette,
        [nameof(s.UseFlight)] = s.UseFlight,
        [nameof(s.UseSprint)] = s.UseSprint,
        [nameof(s.MinRunDistance)] = s.MinRunDistance,
        [nameof(s.MinMountDistance)] = s.MinMountDistance,
        [nameof(s.MaxWalkDistance)] = s.MaxWalkDistance,
        [nameof(s.UseAetherytes)] = s.UseAetherytes,
        [nameof(s.MinimumTeleportDistance)] = s.MinimumTeleportDistance,
        [nameof(s.UseAethernet)] = s.UseAethernet,
        [nameof(s.UseWarps)] = s.UseWarps,
        [nameof(s.UseChocoboPorter)] = s.UseChocoboPorter,
        [nameof(s.MinimumGilReserve)] = s.MinimumGilReserve,
        [nameof(s.UsePaidTravelSavingsThreshold)] = s.UsePaidTravelSavingsThreshold,
        [nameof(s.MinimumPaidTravelSavingsSeconds)] = s.MinimumPaidTravelSavingsSeconds
    };

    internal void Modified(bool setup)
    {
        lock (changes)
        {
            var next = Saved(current);
            foreach (var (key, value) in next)
            {
                if (Equals(previous[key], value)) continue;
                edited.Add(key);
                if (changes.Count == 20) changes.Dequeue();
                changes.Enqueue(new(key, previous[key], value, setup ? "Setup" : "Settings",
                    current == shared ? "Shared" : "Character"));
            }
            previous = next;
        }
    }

    internal Snapshot Capture(MappingConfiguration? effective = null, MovementOptions? profile = null,
        MovementOptions? options = null, bool ui = false)
    {
        lock (changes)
        {
            var defaults = Saved(shared);
            var travel = new Dictionary<string, Value>();
            foreach (var (key, value) in previous)
            {
                bool fromShared = current == shared || inherited.Contains(key) && !edited.Contains(key);
                travel[key] = new(defaults[key], current == shared ? null : value, value, fromShared ? "Shared" : "Character");
            }
            void Set(string key, object value, object? preset, object? request)
            {
                var entry = travel.GetValueOrDefault(key) ?? new(null, null, value, "Default");
                var source = request != null ? (ui ? "UI" : "IPC") : preset != null ? "Profile" : entry.Source;
                travel[key] = entry with { Effective = value, Source = source };
            }
            if (effective is { } e)
            {
                Set(nameof(e.UseAetherytes), e.UseAetherytes, profile?.UseAetherytes, options?.UseAetherytes);
                Set(nameof(e.MinimumTeleportDistance), e.MinimumTeleportDistance,
                    profile?.MinimumTeleportDistance, options?.MinimumTeleportDistance);
                Set(nameof(e.MinimumGilReserve), e.MinimumGilReserve, profile?.MinimumGilReserve, options?.MinimumGilReserve);
                Set(nameof(e.MinimumPaidTravelSavingsSeconds), e.MinimumPaidTravelSavingsSeconds,
                    profile?.MinimumPaidTravelSavingsSeconds, options?.MinimumPaidTravelSavingsSeconds);
                Set(nameof(e.UseAethernet), e.UseAethernet, profile?.UseAethernet, options?.UseAethernet);
                Set(nameof(e.UseWarps), e.UseWarps, profile?.UseWarps, options?.UseWarps);
                Set(nameof(e.UseChocoboPorter), e.UseChocoboPorter, profile?.UseChocoboPorter, options?.UseChocoboPorter);
                Set(nameof(e.UseMount), e.UseMount, profile?.UseMount, options?.UseMount);
                Set(nameof(e.UseMountRoulette), e.UseMountRoulette, profile?.UseMountRoulette, options?.UseMountRoulette);
                Set(nameof(e.UseFlight), e.UseFlight, profile?.UseFlight ?? (profile?.UseMount == false ? false : null),
                    options?.UseFlight ?? (options?.UseMount == false ? false : null));
                Set(nameof(e.UseSprint), e.UseSprint, profile?.UseSprint, options?.UseSprint);
                Set(nameof(e.MinMountDistance), e.MinMountDistance, profile?.MinMountDistance, options?.MinMountDistance);
                Set(nameof(e.MinRunDistance), e.MinRunDistance, profile?.MinRunDistance, options?.MinRunDistance);
                Set(nameof(e.UseJumps), e.PlansJumps, profile?.UseJumps, options?.UseJumps);
                Set(nameof(e.UseConnectionCheck), e.UseConnectionCheck, profile?.UseConnectionCheck, options?.UseConnectionCheck);
                Set(nameof(e.StayInZone), e.StayInZone, profile?.StayInZone, options?.StayInZone);
                Set(nameof(e.PreferCheapest), e.PreferCheapest, profile?.PreferCheapest, options?.PreferCheapest);
                Set(nameof(e.PreferFastest), e.PreferFastest, profile?.PreferFastest, options?.PreferFastest);
            }
            var p = NavigationPreferences.Current;
            return new(fileState, inherited, effective != null, travel, new
            {
                p.AutoLoad, p.AutoBuild, p.Ground.AllowJumps, p.Ground.AutomaticDropLimit, p.Ground.MaxDrop,
                p.Flight.Randomness, p.Movement.Style, p.Movement.CancelOnInput, p.Movement.StopOnStall,
                p.Movement.MinimumSpeed, p.Movement.StallTimeoutMs, p.Movement.RetryOnStall
            }, changes.ToArray());
        }
    }
}
