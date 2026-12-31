using System;
using System.Diagnostics;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

internal enum RebuildScope { Flight, Ground, Jumps, All }
internal enum BuildState { Unavailable, Busy, Ready, Failed }

internal interface IZoneBuilder
{
    string Key { get; }
    uint Territory { get; }
    bool GroundEnabled { get; }
    bool JumpsEnabled { get; }
    bool JumpsReady { get; }
    bool CanStart { get; }
    BuildState Flight { get; }
    BuildState Ground { get; }
    object FlightOwner { get; }
    object? GroundOwner { get; }
    void BuildFlight();
    void RefreshGround();
    void BuildGround(bool transfersOnly, bool reuseJumps);
    bool RestoreFlight();
    void RestoreGround();
}

internal sealed class ZoneGeneration(IZoneBuilder zone)
{
    private string key = "";
    private uint territory;
    private object? flight, ground;
    private bool includeGround, includeJumps, reuseJumps;
    private long started;
    private double elapsed;
    private TaskCompletionSource? jumpsCompletion;
    internal RebuildScope? Active { get; private set; }
    internal string Status { get; private set; } = "";
    internal double Seconds => Active == null ? elapsed : Stopwatch.GetElapsedTime(started).TotalSeconds;

    internal string Reload()
    {
        if (Active != null || !zone.CanStart || zone.Territory == 0 || zone.Flight == BuildState.Busy || !zone.RestoreFlight())
            return "Wait for the territory and stop active movement first.";
        return "Zone load requested. Missing or outdated data will be built.";
    }

    internal string RefreshGround()
    {
        if (Active != null || !zone.CanStart || zone.Key.Length == 0 || zone.Territory == 0 || zone.Flight != BuildState.Ready)
            return "Wait for the territory and stop active movement first.";
        if (!zone.GroundEnabled) return "Ground generation is disabled here.";
        if (zone.Ground is BuildState.Busy or BuildState.Unavailable)
            return "Wait for the ground session to finish loading.";
        zone.RefreshGround();
        return "Ground refresh requested. Checking the current layout for changes.";
    }

    internal string Start(RebuildScope scope, bool jumpsRequested = false)
    {
        if (Active != null) return "A rebuild is already running.";
        if (!zone.CanStart || zone.Territory == 0 || zone.Flight == BuildState.Busy)
            return "Wait for the territory to load and stop active movement first.";
        if (zone.Key.Length == 0) return "Select “Load or build zone data” or use /mtr reload before rebuilding.";
        bool flightFirst = scope is RebuildScope.All or RebuildScope.Flight;
        if (!flightFirst && !zone.GroundEnabled) return "Ground generation is disabled here.";
        if (scope == RebuildScope.Jumps && !jumpsRequested && !zone.JumpsEnabled) return "Enable jumps before rebuilding transfers.";
        includeGround = scope != RebuildScope.Flight && zone.GroundEnabled;
        includeJumps = jumpsRequested || zone.JumpsEnabled;
        reuseJumps = jumpsRequested;
        if (includeGround && zone.Ground is BuildState.Busy or BuildState.Unavailable)
            return "Wait for the ground session to finish loading.";
        key = zone.Key;
        territory = zone.Territory;
        Active = scope;
        IsFlightStage = flightFirst;
        started = Stopwatch.GetTimestamp();
        ground = includeGround ? zone.GroundOwner : null;
        if (flightFirst) zone.BuildFlight();
        flight = zone.FlightOwner;
        if (flightFirst)
            Status = includeGround ? "Building territory and flight, then ground" : "Building territory and flight";
        else
            BeginGround();
        return Status;
    }

    internal Task BuildJumps()
    {
        if (Active == RebuildScope.Jumps)
        {
            if (!OwnsZone || !OwnsGround || !zone.GroundEnabled || !zone.JumpsEnabled)
                throw new InvalidOperationException("The jump rebuild no longer owns the current zone.");
        }
        else
        {
            if (Active == null && zone.GroundEnabled && zone.JumpsReady) return Task.CompletedTask;
            var message = Start(RebuildScope.Jumps, jumpsRequested: true);
            if (Active != RebuildScope.Jumps)
                throw new InvalidOperationException(message);
        }
        return (jumpsCompletion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    private void BeginGround()
    {
        bool transfers = Active == RebuildScope.Jumps;
        zone.BuildGround(transfers, reuseJumps);
        ground = zone.GroundOwner;
        Status = transfers ? reuseJumps ? "Loading or building transfers" : "Regenerating transfers" : includeJumps ? "Building ground and transfers" : "Building ground";
    }

    private bool OwnsZone => territory == zone.Territory && key == zone.Key && ReferenceEquals(flight, zone.FlightOwner);
    private bool OwnsGround => ReferenceEquals(ground, zone.GroundOwner);
    internal bool IsFlightStage { get; private set; }

    internal void Update()
    {
        if (Active == null) return;
        if (!OwnsZone || includeGround && (!OwnsGround || !zone.GroundEnabled || includeJumps != zone.JumpsEnabled))
        {
            Finish("Rebuild interrupted by a zone or session change.");
            return;
        }
        if (IsFlightStage)
        {
            if (zone.Flight == BuildState.Busy) return;
            if (zone.Flight != BuildState.Ready) { Finish("Territory build failed."); return; }
            if (!includeGround) { Finish("Territory and flight ready."); return; }
            if (!zone.CanStart) { Finish("Ground rebuild skipped because the zone is busy."); return; }
            IsFlightStage = false;
            BeginGround();
            return;
        }
        if (zone.Ground == BuildState.Busy) return;
        bool ready = zone.Ground == BuildState.Ready;
        Finish(ready ? "Rebuild complete." : "Ground generation or cache write failed. See log.", ready);
    }

    internal string Cancel()
    {
        if (Active == null) return "No manual rebuild running.";
        if (OwnsZone)
        {
            if (IsFlightStage && zone.Flight == BuildState.Busy) zone.RestoreFlight();
            else if (!IsFlightStage && OwnsGround && zone.Ground == BuildState.Busy) zone.RestoreGround();
        }
        Finish("Rebuild stopped. Completed stages are retained.");
        return Status;
    }

    private void Finish(string message, bool succeeded = false)
    {
        elapsed = Seconds;
        Active = null;
        IsFlightStage = false;
        ground = flight = null;
        Status = message;
        var completion = jumpsCompletion;
        jumpsCompletion = null;
        if (succeeded) completion?.TrySetResult();
        else completion?.TrySetException(new InvalidOperationException(message));
    }
}
