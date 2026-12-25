using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Component.GUI;
using MappingTheRealm.WorldTravel.GameData;
using Lumina.Data.Parsing.Layer;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.Runtime;
using TravelMode = MappingTheRealm.WorldTravel.Enums.TravelMode;
namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private volatile bool selectingHousingWard;
    private HousingWarpUi housingWarpUi;
    private const float HousingTransitionSeconds = 6f;

    private IReadOnlyDictionary<uint, HousingDistrict> HousingDistricts => core.HousingDistricts;

    public Task PathToHousingPlotAsync(uint territoryId, int ward, int plot, CancellationToken token = default)
    {
        ValidateHousingWard(territoryId, ward);
        var placard = ResolveHousingPlot(territoryId, plot);
        return PathToHousingInteractableAsync(territoryId, placard.Position, placard.BaseId, ward, token);
    }

    internal static (Vector3 Position, uint BaseId) ResolveHousingPlot(uint territoryId, int plot)
    {
        if (plot is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(plot), plot, "Housing plots are numbered 1 through 60.");
        var gameData = Svc.Data.GameData;
        var placards = gameData.GetExcelSheet<HousingLandSet>()!.Select(row => row.LandSet[plot - 1].PlacardId)
            .Where(id => id != 0).ToHashSet();
        var bg = gameData.GetExcelSheet<TerritoryType>()!.GetRow(territoryId).Bg.ExtractText();
        var level = bg.IndexOf("/level/", StringComparison.Ordinal);
        if (placards.Count == 0 || level < 0)
            throw new InvalidOperationException($"Housing plot {plot} has no placard in game data.");
        var path = "bg/" + bg[..(level + 1)] + "level/planmap.lgb";
        var plan = gameData.GetFile<NavigationLgbFile>(path);
        if (plan is not null)
            foreach (var layer in plan.Layers)
                foreach (var obj in layer.InstanceObjects)
                    if (placards.Contains(obj.InstanceId) && obj.AssetType == LayerEntryType.EventObject &&
                        obj.Object is LayerCommon.EventInstanceObject eobj)
                        return (new Vector3(obj.Transform.Translation.X, obj.Transform.Translation.Y,
                            obj.Transform.Translation.Z), eobj.ParentData.BaseId);
        throw new InvalidOperationException($"Housing plot {plot} placard was not found in game data.");
    }

    private bool TryGetHousingDistrict(uint territoryId, out HousingDistrict district) =>
        HousingDistricts.TryGetValue(territoryId, out district!);

    private bool IsHousingEntryWarp(MappingCommand command) =>
        command.FromTerritoryId != command.TargetTerritoryId && HousingDistricts.ContainsKey(command.TargetTerritoryId);

    private int AdvanceRouteWarpUi(MappingCommand command)
    {
        if (IsHousingEntryWarp(command))
            return housingWarpUi.AdvanceEntry(DateTime.UtcNow, () => core.AdvanceWarpUi(command.PrimaryId),
                action => core.AdvanceHousingWardUi(command.TargetTerritoryId, 0, action));

        if (command.FromTerritoryId != command.TargetTerritoryId && HousingDistricts.ContainsKey(command.FromTerritoryId))
            return HousingWarpUi.AdvanceExit(() => core.AdvanceWarpUi(command.PrimaryId),
                action => core.AdvanceHousingWardUi(command.FromTerritoryId, 0, action));

        return core.AdvanceWarpUi(command.PrimaryId);
    }

    private async Task EnsureDefaultHousingWardAsync(uint territoryId, CancellationToken token)
    {
        var ward = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            var current = Svc.ClientState.TerritoryType == territoryId ? core.CurrentHousingWard : -1;
            return current is >= 0 and < 30 ? current + 1 : 1;
        }).WaitAsync(token).ConfigureAwait(false);
        await EnsureHousingWardAsync(territoryId, ward, token).ConfigureAwait(false);
    }

    private void ValidateHousingWard(uint territoryId, int ward)
    {
        if (!HousingDistricts.ContainsKey(territoryId))
            throw new ArgumentOutOfRangeException(nameof(territoryId), territoryId,
                "The requested territory is not an outdoor residential district.");
        if (ward is < 1 or > 30)
            throw new ArgumentOutOfRangeException(nameof(ward), ward, "Housing wards are numbered 1 through 30.");
    }

    private Task<(bool Inside, bool InWard, HousingEntrance? Entrance)> HousingOriginAsync(uint territoryId, int ward, CancellationToken token)
    {
        ValidateHousingWard(territoryId, ward);
        var district = HousingDistricts[territoryId];
        return Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            if (Svc.ClientState.TerritoryType != territoryId)
                return (false, false, (HousingEntrance?)null);
            return core.CurrentHousingWard == ward - 1
                ? (true, true, (HousingEntrance?)null)
                : (true, false, ClosestInternalEntrance(district));
        }).WaitAsync(token);
    }

    internal async Task<CoreTravelStep[]> PreviewHousingAsync(uint territory, int ward, Vector3? goal, CancellationToken token)
    {
        var (inside, inWard, gate) = await HousingOriginAsync(territory, ward, token).ConfigureAwait(false);
        if (inWard) return await PreviewRouteAsync(territory, goal, token).ConfigureAwait(false);
        var district = HousingDistricts[territory];
        var entrance = gate ?? await FindHousingEntranceAsync(district, ward, token).ConfigureAwait(false);
        var approach = core.GetAetheryteApproach(entrance.TerritoryId, entrance.BaseId) ?? entrance.Position;
        var (source, player) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
        if (player == null || inside != (source == territory)) throw new InvalidOperationException("Origin changed. Refresh the route.");
        var before = TerritoryAccess.RequiresOccultCrescentExit(source, entrance.TerritoryId)
            ? await FindOccultCrescentOnwardRouteAsync(entrance.TerritoryId, approach, token).ConfigureAwait(false)
            : await PreviewRouteAsync(entrance.TerritoryId, approach, token).ConfigureAwait(false);
        if (before.Length == 0 && (source != entrance.TerritoryId || Vector3.DistanceSquared(player.Value, approach) >= 1) &&
            !(entrance.BaseId != 0 && source == entrance.TerritoryId && await Svc.Framework.RunOnFrameworkThread(
                () => FindRouteTargetInRange(entrance.BaseId, entrance.Position) != null).WaitAsync(token).ConfigureAwait(false)))
            throw new InvalidOperationException("No route to the housing entrance.");

        var arrival = TravelData.HousingArrival(territory, entrance.WarpId)
            ?? district.Internal.MinBy(e => e.Position.LengthSquared())!.Position;
        var transfer = new CoreTravelStep(entrance.TerritoryId, approach, territory, arrival, null, TravelMode.Warp,
            HousingTransitionSeconds * (entrance.WarpId != 0 && ward != 1 ? 2 : 1), $"ward:{ward}");
        if (goal is not { } target || Vector3.DistanceSquared(arrival, target) < 1) return [..before, transfer];
        var after = inside
            ? await PreviewRouteAsync(territory, target, token, arrival).ConfigureAwait(false)
            : await PreviewDistrictLegAsync(territory, arrival, target, token).ConfigureAwait(false);
        if (after.Length == 0) throw new InvalidOperationException($"No route from the estimated ward {ward} arrival to this point.");
        return [..before, transfer, ..after];
    }

    internal async Task<CoreTravelStep[]> PreviewDistrictLegAsync(uint territory, Vector3 start, Vector3 target, CancellationToken token)
    {
        var (live, position) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
        if (live == territory) return await PreviewRouteAsync(territory, target, token, start).ConfigureAwait(false);
        return await RunSnapshotQueryAsync(live, position ?? throw new InvalidOperationException("Player unavailable."),
            snapshot => MappingTheRealmCore.ConvertSteps(TravelData.PreviewRemoteDistrict(snapshot, territory, start, target)),
            token, flightChecks: new FlightRouteChecks()).ConfigureAwait(false);
    }

    private async Task EnsureHousingWardAsync(uint territoryId, int ward, CancellationToken token)
    {
        var (startedInsideDistrict, alreadyInWard, internalEntrance) = await HousingOriginAsync(territoryId, ward, token).ConfigureAwait(false);
        var district = HousingDistricts[territoryId];
        if (alreadyInWard)
            return;
        if (movementConfiguration.StayInZone)
            throw new RouteFailure("ZoneChange", "The requested housing ward requires a zone change.");

        selectingHousingWard = true;
        try
        {
            var entrance = internalEntrance ?? await FindHousingEntranceAsync(district, ward, token).ConfigureAwait(false);

            var resumedEntrance = (startedInsideDistrict || entrance.BaseId == 0) &&
                await Svc.Framework.RunOnFrameworkThread(() =>
                {
                    token.ThrowIfCancellationRequested();
                    return Svc.ClientState.TerritoryType == entrance.TerritoryId &&
                        Svc.Objects.LocalPlayer is { } player &&
                        Vector3.Distance(player.Position, entrance.Trigger ?? entrance.Position) <= MathF.Max(entrance.Reach, 6f) &&
                        (!startedInsideDistrict || IsVisible("SelectString") || IsVisible("SelectIconString") ||
                            IsVisible("HousingSelectBlock")) &&
                        core.AdvanceHousingWardUi(territoryId, (uint)(ward - 1), 0) is 1 or 10;
                }).ConfigureAwait(false);
            if (!resumedEntrance)
                await ApproachHousingEntranceAsync(entrance, token).ConfigureAwait(false);
            await SelectHousingWardAsync(territoryId, ward, entrance, startedInsideDistrict, token).ConfigureAwait(false);
        }
        finally
        {
            selectingHousingWard = false;
        }
    }

    private async Task<HousingEntrance> FindHousingEntranceAsync(HousingDistrict district, int ward, CancellationToken token)
    {
        var candidates = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            var open = district.External.Where(IsHousingEntranceOpen).ToList();
            if (core.IsQuestComplete(district.UnlockQuestId) && core.GetAetheryteLocation(district.CityAetheryteId) is { } crystal)
                open.Insert(0, new(crystal.TerritoryId, crystal.Position, crystal.BaseId));
            return open;
        }).WaitAsync(token).ConfigureAwait(false);
        if (candidates.Count == 0)
            throw new InvalidOperationException($"No housing entrance is unlocked for {TerritoryLabels.ForLog(district.TerritoryId)}.");
        if (candidates.Count == 1)
            return candidates[0];

        var best = candidates[0];
        var bestCost = float.PositiveInfinity;
        foreach (var candidate in candidates)
        {
            var approach = core.GetAetheryteApproach(candidate.TerritoryId, candidate.BaseId) ?? candidate.Position;
            var atEntrance = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested();
                return Svc.ClientState.TerritoryType == candidate.TerritoryId && Svc.Objects.LocalPlayer is { } player &&
                    (Vector3.DistanceSquared(player.Position, approach) < 1f ||
                        candidate.BaseId != 0 && FindRouteTargetInRange(candidate.BaseId, candidate.Position) is not null);
            }).ConfigureAwait(false);
            var cost = 0f;
            if (!atEntrance)
            {
                var (from, _) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
                var route = TerritoryAccess.RequiresOccultCrescentExit(from, candidate.TerritoryId)
                    ? await FindOccultCrescentOnwardRouteAsync(candidate.TerritoryId, approach, token).ConfigureAwait(false)
                    : await PreviewRouteAsync(candidate.TerritoryId, approach, token).ConfigureAwait(false);
                if (route.Length == 0)
                    continue;
                cost = route.Sum(step => step.Cost);
            }

            if (candidate.WarpId != 0 && ward != 1)
                cost += HousingTransitionSeconds;
            if (cost >= bestCost)
                continue;
            best = candidate;
            bestCost = cost;
        }
        Svc.Log.Debug("MappingTheRealm selected housing entrance T{TerritoryId} {BaseId} at {Position} for ward {Ward} (estimated {Cost:F1}s to the entrance)",
            best.TerritoryId, best.BaseId, best.Position, ward, bestCost);
        return best;
    }

    private bool IsHousingEntranceOpen(HousingEntrance entrance) => entrance.RequiredQuests?.All(core.IsQuestComplete) != false;

    private HousingEntrance ClosestInternalEntrance(HousingDistrict district)
    {
        var player = Svc.Objects.LocalPlayer ??
            throw new InvalidOperationException("The local player is not available.");
        return district.Internal.Where(IsHousingEntranceOpen)
            .MinBy(entrance => Vector3.DistanceSquared(player.Position, entrance.Position)) ??
            throw new InvalidOperationException($"No exit is unlocked in {TerritoryLabels.ForLog(district.TerritoryId)}.");
    }

    private bool TryAdvanceHousingGateExit(uint territoryId, Vector3 approach, out string? failureReason)
    {
        failureReason = null;
        if (Svc.Objects.LocalPlayer is not { } player)
            return false;

        var now = DateTime.UtcNow;
        if (commandPhase < 3)
        {
            var gate = HousingDistricts[territoryId].Internal.Where(entrance => entrance.Trigger != null)
                .MinBy(entrance => Vector3.DistanceSquared(player.Position, entrance.Trigger!.Value));
            if (gate?.Trigger is not { } trigger)
                return false;
            if (Vector3.Distance(player.Position, trigger) <= gate.Reach &&
                core.AdvanceHousingWardUi(territoryId, 0, 4) == 1)
            {
                localNavigation.StopMovement();
                commandPhase = 3;
                commandLastAttempt = now;
                Svc.Log.Information("MappingTheRealm selected Leave residential district in {Territory:l}", TerritoryLabels.ForLog(territoryId));
                return true;
            }

            if (commandPhase < 2)
            {
                if (Vector3.DistanceSquared(player.Position, approach) > 1.5f * 1.5f)
                    return false;
                localNavigation.StopMovement();
                commandPhase = 2;
                commandLastAttempt = now;
                if (!localNavigation.MoveTo(trigger, fly: false))
                    failureReason = "Could not move through the residential district gate trigger.";
                return true;
            }
        }

        if (now - commandLastAttempt >= TimeSpan.FromSeconds(commandPhase == 2 ? 15 : 10))
            failureReason = commandPhase == 2
                ? "The residential district gate exit menu did not open."
                : "The residential district gate did not start a transition.";
        return true;
    }

    private async Task ApproachHousingEntranceAsync(HousingEntrance entrance, CancellationToken token)
    {
        await PathToAsync(entrance.TerritoryId, entrance.Position, entrance.BaseId, token).ConfigureAwait(false);
        if (entrance.BaseId != 0)
            return;

        if (entrance.Trigger is not { } trigger)
            throw new InvalidOperationException("The housing entrance has neither an interactable nor a trigger.");
        var started = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            return localNavigation.PathfindAndMoveTo(trigger, false);
        }).ConfigureAwait(false);
        if (!started)
            throw new InvalidOperationException("Could not move into the residential-district ward trigger.");
    }

    private bool TryInteractWithHousingEntrance(HousingEntrance entrance)
    {
        return Svc.ClientState.TerritoryType == entrance.TerritoryId &&
               IsReadyForMovement() && AddonHelper.IsScreenAndPlayerReady() &&
               !IsVisible("Talk") && !IsVisible("SelectString") && !IsVisible("SelectIconString") &&
               !IsVisible("HousingSelectBlock") && !IsVisible("SelectYesno") &&
               TryInteractWithRouteTarget(entrance.BaseId, entrance.Position);

    }

    private static unsafe bool IsVisible(string name) =>
        AddonHelper.TryGetAddonByName(name, out AtkUnitBase* addon) && addon->IsVisible;

    private async Task SelectHousingWardAsync(
        uint territoryId, int ward, HousingEntrance entrance, bool startedInsideDistrict, CancellationToken token)
    {
        var timeout = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        var reopenedInsideDistrict = startedInsideDistrict;
        var interacted = false;
        var nextInteraction = DateTime.UtcNow;
        while (DateTime.UtcNow < timeout)
        {
            token.ThrowIfCancellationRequested();
            if (!reopenedInsideDistrict && await Svc.Framework.RunOnFrameworkThread(() =>
                    Svc.ClientState.TerritoryType == territoryId).WaitAsync(token).ConfigureAwait(false))
            {
                await WaitUntilMovementReadyAsync(token).ConfigureAwait(false);
                var (inWard, nextEntrance) = await Svc.Framework.RunOnFrameworkThread(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (Svc.ClientState.TerritoryType != territoryId)
                        return (false, (HousingEntrance?)null);
                    return core.CurrentHousingWard == ward - 1
                        ? (true, (HousingEntrance?)null)
                        : (false, ClosestInternalEntrance(HousingDistricts[territoryId]));
                }).WaitAsync(token).ConfigureAwait(false);
                if (inWard)
                    return;
                if (nextEntrance is not { } next)
                    continue;
                entrance = next;
                await ApproachHousingEntranceAsync(entrance, token).ConfigureAwait(false);
                reopenedInsideDistrict = true;
                interacted = false;
                timeout = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                nextInteraction = DateTime.UtcNow;
            }
            var result = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                if (interacted && entrance.WarpId != 0 && Svc.ClientState.TerritoryType == entrance.TerritoryId &&
                    !Svc.Condition[ConditionFlag.BetweenAreas] && !Svc.Condition[ConditionFlag.BetweenAreas51])
                {
                    var warpResult = core.AdvanceWarpUi(entrance.WarpId);
                    if (warpResult != 0) return warpResult;
                }
                return core.AdvanceHousingWardUi(territoryId, (uint)(ward - 1), 0);
            });
            if (result < 0)
                throw new InvalidOperationException($"Housing entry UI failed with result {result}.");
            if (result == 10)
                break;
            if (result == 0 && entrance.BaseId != 0 && DateTime.UtcNow >= nextInteraction)
            {
                interacted |= await Svc.Framework.RunOnFrameworkThread(() => TryInteractWithHousingEntrance(entrance))
                    .ConfigureAwait(false);
                nextInteraction = DateTime.UtcNow + TimeSpan.FromSeconds(1);
            }
            await Task.Delay(200, token).ConfigureAwait(false);
        }

        await Svc.Framework.RunOnFrameworkThread(localNavigation.StopMovement).ConfigureAwait(false);
        if (DateTime.UtcNow >= timeout)
            throw new TimeoutException("The housing ward-selection window did not open.");

        await RunHousingUiActionAsync(territoryId, ward, 1, TimeSpan.FromSeconds(5), token)
            .ConfigureAwait(false);
        await RunHousingUiActionAsync(territoryId, ward, 2, TimeSpan.FromSeconds(5), token)
            .ConfigureAwait(false);
        await RunHousingUiActionAsync(territoryId, ward, 3, TimeSpan.FromSeconds(10), token)
            .ConfigureAwait(false);

        var loadTimeout = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        while (DateTime.UtcNow < loadTimeout)
        {
            token.ThrowIfCancellationRequested();
            var complete = await Svc.Framework.RunOnFrameworkThread(() =>
                Svc.ClientState.TerritoryType == territoryId &&
                core.CurrentHousingWard == ward - 1 &&
                !Svc.Condition[ConditionFlag.BetweenAreas] &&
                !Svc.Condition[ConditionFlag.BetweenAreas51]);
            if (complete) return;
            await Task.Delay(250, token).ConfigureAwait(false);
        }
        throw new TimeoutException($"The game did not enter {TerritoryLabels.ForLog(territoryId)}, ward {ward}.");
    }

    private static async Task WaitUntilMovementReadyAsync(CancellationToken token)
    {
        var timeout = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        while (DateTime.UtcNow < timeout)
        {
            token.ThrowIfCancellationRequested();
            var ready = await Svc.Framework.RunOnFrameworkThread(() =>
                Svc.Objects.LocalPlayer is not null &&
                !Svc.Condition[ConditionFlag.BetweenAreas] &&
                !Svc.Condition[ConditionFlag.BetweenAreas51]);
            if (ready) return;
            await Task.Delay(250, token).ConfigureAwait(false);
        }
        throw new TimeoutException("The residential-district transition did not finish.");
    }

    private async Task RunHousingUiActionAsync(
        uint territoryId,
        int ward,
        int action,
        TimeSpan timeout,
        CancellationToken token)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            token.ThrowIfCancellationRequested();
            var result = await Svc.Framework.RunOnFrameworkThread(() =>
                core.AdvanceHousingWardUi(territoryId, (uint)(ward - 1), action));
            if (result < 0)
                throw new InvalidOperationException($"Housing ward UI action {action} failed with result {result}.");
            if (result > 0) return;
            await Task.Delay(100, token).ConfigureAwait(false);
        }
        throw new TimeoutException($"Housing ward UI action {action} timed out.");
    }
}
