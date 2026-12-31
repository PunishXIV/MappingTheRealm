using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using Serilog.Events;
using MappingTheRealm.WorldTravel.Enums;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private MappingConfiguration movementConfiguration = null!;
    private uint diagnosticsTerritory;
    private ulong diagnosticsExcludedTransition;
    private string? lastRouteDiagnostics;

    internal TravelReport? ActiveReport { private get; set; }

    internal void RecordRouteActivity(string summary, string? detail = null) =>
        ActiveReport?.Record(summary, detail);

    private void RecordRouteZone()
    {
        if (ActiveReport is not { } report || !localNavigation.IsReady)
            return;
        report.RecordZone($"{TerritoryLabels.ForLog(Svc.ClientState.TerritoryType)}\n{localNavigation.DescribeRouteCache()}");
    }

    private void RecordRoutePlan(bool found, CoreTravelStep[] steps)
    {
        if (ActiveReport is not { } report)
            return;
        RecordRouteZone();
        var config = movementConfiguration;
        report.RecordPlan(found, steps, config);
        var detail = new StringBuilder()
            .AppendLine(CultureInfo.InvariantCulture, $"Mount {config.UseMount}, flight {useFlight}, jumps {config.PlansJumps}, sprint {config.UseSprint}, teleport {config.UseAetherytes}, aethernet {config.UseAethernet}, warps {config.UseWarps}, porter {config.UseChocoboPorter}")
            .AppendLine(CultureInfo.InvariantCulture, $"Mount available here {CanMountHere()}, flight available here {TravelPlayer.CanFly}, minimum mount distance {config.MinMountDistance}, minimum teleport distance {config.MinimumTeleportDistance}, minimum gil reserve {config.MinimumGilReserve}, minimum paid travel savings {config.MinimumPaidTravelSavingsSeconds}s")
            .AppendLine(CultureInfo.InvariantCulture, $"Connection checks {config.UseConnectionCheck}, prefer cheapest {config.PreferCheapest}, prefer fastest {config.PreferFastest}, excluded aetherytes [{string.Join(", ", config.ExcludedAetheryteIds.Order())}]");
        for (var i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            var mode = step.Mode == TravelMode.Walk ? TravelReport.MovementLabel(step.GroundMovement) : step.Mode.ToString();
            detail.AppendLine(CultureInfo.InvariantCulture, $"{i + 1}. {mode} {TerritoryLabels.ForLog(step.FromTerritoryId)} {step.From} to {TerritoryLabels.ForLog(step.ToTerritoryId)} {step.To}, cost {step.Cost:F1}, fare {step.GilCost} gil, metadata {step.MetadataId}");
        }
        var summary = !found ? "No route found" : steps.Length == 0 ? "Already at destination" : $"Planned route ({steps.Length} legs)";
        report.Record(summary, detail.ToString().TrimEnd());
    }

    private void RecordCommandStart(MappingCommand command)
    {
        if (ActiveReport is not { } report)
            return;
        RecordRouteZone();
        report.Record($"{command.ActionLabel} to {TerritoryLabels.ForLog(command.TargetTerritoryId)}",
            $"Leg {CurrentRouteStepIndex + 1}/{CurrentRouteSteps.Length}, from {TerritoryLabels.ForLog(command.FromTerritoryId)}, " +
            $"position {command.Position}, fallback {command.FallbackPosition}, IDs {command.PrimaryId}/{command.SecondaryId}/{command.TertiaryId}, flags 0x{command.Flags:X}");
    }

    private static bool RouteDiagnosticsEnabled =>
        Serilog.Log.IsEnabled(LogEventLevel.Debug) && Svc.Log.Logger.IsEnabled(LogEventLevel.Debug);

    internal async Task LogRouteSnapshotAsync(string stage, CancellationToken token, ulong excluded = 0)
    {
        if (!RouteDiagnosticsEnabled && ActiveReport == null)
            return;

        try
        {
            await Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (token.IsCancellationRequested || disposed) return;
                if (stage is "start" or "failure" or "arrival")
                    RecordRouteZone();
                if (stage == "arrival" && Svc.Objects.LocalPlayer is { } player)
                    ActiveReport?.Record("Arrived", $"{TerritoryLabels.ForLog(Svc.ClientState.TerritoryType)} {player.Position}");
                LogRouteSnapshot(stage, excluded);
            }).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Svc.Log.Debug(error, "MappingTheRealm could not schedule the route snapshot");
        }
    }

    private void LogRouteSnapshot(string stage, ulong excluded = 0)
    {
        if (disposed || !RouteDiagnosticsEnabled)
            return;

        if (stage == "start")
        {
            lastRouteDiagnostics = null;
            diagnosticsTerritory = 0;
        }
        if (stage is "start" or "replan")
            diagnosticsExcludedTransition = excluded;
        if (Svc.Objects.LocalPlayer is not { } player || Svc.Condition[ConditionFlag.BetweenAreas] ||
            Svc.Condition[ConditionFlag.BetweenAreas51])
            return;

        var territory = Svc.ClientState.TerritoryType;
        if (stage == "zone change" && territory == diagnosticsTerritory)
            return;
        if (stage != "preview")
            diagnosticsTerritory = territory;

        try
        {
            var configuration = movementConfiguration;
            var excludedAetherytes = string.Join(",", configuration.ExcludedAetheryteIds.Order());
            var detail = $"T{territory}; settings={configuration}; effectiveFlight={useFlight}; " +
                $"requireGround={requireGroundTravel},requireUnmounted={requireUnmountedTravel}," +
                $"excludedAetherytes=[{excludedAetherytes}]; " +
                $"live=[mountAllowed={CanMountHere()},flightAllowed={TravelPlayer.CanFly}," +
                $"diveUnlocked={DiveMovement.IsUnlocked()},swimming={Svc.Condition[ConditionFlag.Swimming]}," +
                $"diving={Svc.Condition[ConditionFlag.Diving]},inCombat={Svc.Condition[ConditionFlag.InCombat]}]; " +
                core.GetRouteRuntimeDiagnostics(territory, stage == "preview" ? 0 : diagnosticsExcludedTransition);
            if (stage == "failure" && detail == lastRouteDiagnostics)
                return;
            if (stage != "preview")
                lastRouteDiagnostics = detail;
            Svc.Log.Debug("MappingTheRealm route snapshot ({Stage:l}) at {Position}: {State:l}",
                stage, player.Position, detail);
        }
        catch (Exception error)
        {
            Svc.Log.Debug(error, "MappingTheRealm could not capture the route snapshot for T{Territory}", territory);
        }
    }
}
