using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.GameInterop;
using TravelCost = MappingTheRealm.WorldTravel.MappingNavigator.TravelCostModel;

namespace MappingTheRealm;

internal sealed partial class RouteExecutor
{
    private const uint EstateEntrance = 2002737;
    private volatile bool enteringResidence;
    private string? residenceError;

    internal async Task EnterOwnedResidenceAsync(EstateType type, CancellationToken token)
    {
        var room = type == EstateType.ApartmentRoom ? 0 : -1;
        var address = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            var id = HousingManager.GetOwnedHouseId(type);
            var plot = id.IsApartment ? id.ApartmentDivision + 61 : id.PlotIndex + 1;
            var ward = id.WardIndex + 1;
            if (id.WorldId == 0 || id.WorldId != Svc.Objects.LocalPlayer?.CurrentWorld.RowId ||
                !HousingDistricts.ContainsKey(id.TerritoryTypeId) || ward > 30 ||
                (room == 0 ? !id.IsApartment || id.RoomNumber <= 0 : id.IsApartment || plot > 60))
                throw new RouteFailure("UnknownLocation", "The requested residence is unavailable on this world.");
            return (id, ward, plot, inside: InsideResidence(id.TerritoryTypeId, ward, plot, room));
        }).WaitAsync(token).ConfigureAwait(false);
        if (!address.inside)
            await EnterHousingAsync(address.id.TerritoryTypeId, address.ward, address.plot, room, token,
                (type, address.id)).ConfigureAwait(false);
    }

    private static unsafe TeleportInfo? ResidenceTeleport(EstateType type, HouseId id)
    {
        var telepo = Telepo.Instance();
        return telepo == null || HousingManager.GetOwnedHouseId(type) != id
            ? null : HousingWarpUi.FindTeleport(telepo->TeleportList.AsSpan(), type, id);
    }

    private async Task TryTeleportToResidenceAsync(EstateType type, HouseId id, Vector3 marker, CancellationToken token)
    {
        if (!useAetherytes) return;
        var (from, origin) = await ReadRouteOriginAsync(token).ConfigureAwait(false);
        if (origin is not { } start) return;
        var destination = await Svc.Framework.RunOnFrameworkThread(() =>
        {
            token.ThrowIfCancellationRequested();
            if (from == id.TerritoryTypeId && core.CurrentHousingWard == id.WardIndex)
            {
                var distance = Vector3.Distance(start, marker);
                if (TravelCost.WalkingBeatsTeleport(distance) ||
                    TeleportTiming.IsBelowMinimumDistance(distance, movementConfiguration.MinimumTeleportDistance))
                    return null;
            }
            return ResidenceTeleport(type, id) ??
                (Navigation.NavigationSession.RefreshTeleportListIfReady(from) ? ResidenceTeleport(type, id) : null);
        }).WaitAsync(token).ConfigureAwait(false);
        if (destination is not { } entry || movementConfiguration.ExcludedAetheryteIds.Contains(entry.AetheryteId)) return;
        var fare = await RunSnapshotQueryAsync(from, start, snapshot =>
        {
            var (tickets, mode, allowance) = snapshot.TeleportTickets;
            var cost = ClientStructsRuntime.GetPlannedTeleportFare(entry.GilCost, tickets, mode, allowance);
            return snapshot.TeleportUnlocked && !snapshot.TeleportBlocked &&
                cost <= Math.Max(0L, snapshot.Gil - movementConfiguration.MinimumGilReserve) ? cost : (uint?)null;
        }, token).ConfigureAwait(false);
        if (fare == null) return;

        await ExecuteWithWarpRetryAsync(from, start, async (source, current, _) =>
        {
            var started = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                token.ThrowIfCancellationRequested();
                if (source != from || Svc.ClientState.TerritoryType != from ||
                    ResidenceTeleport(type, id) is not { } live || live.AetheryteId != entry.AetheryteId ||
                    live.SubIndex != entry.SubIndex || live.GilCost != entry.GilCost)
                    return false;
                return core.BeginTeleportExecution(source, current, id.TerritoryTypeId, marker, entry.AetheryteId, entry.SubIndex, fare.Value);
            }).WaitAsync(token).ConfigureAwait(false);
            await ResetExecutionStateAsync(started, token).ConfigureAwait(false);
            return started;
        }, type.ToString(), token).ConfigureAwait(false);
    }

    internal async Task EnterHousingAsync(uint territory, int ward, int plot, int room, CancellationToken token,
        (EstateType Type, HouseId Id)? owner = null)
    {
        var apartment = room >= 0;
        var currentWardOnly = apartment && ward == 0;
        if (currentWardOnly)
            ward = await Svc.Framework.RunOnFrameworkThread(() =>
                Svc.ClientState.TerritoryType == territory ? core.CurrentHousingWard + 1 : 0).WaitAsync(token).ConfigureAwait(false);
        ValidateHousingWard(territory, ward);
        if (apartment ? plot is not (61 or 62) : plot is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(plot));
        if (room > 90) throw new ArgumentOutOfRangeException(nameof(room));
        if (movementConfiguration.StayInZone)
            throw new RouteFailure("ZoneChange", "Entering a residence requires a territory change.");

        var sheet = Svc.Data.GameData.GetSubrowExcelSheet<HousingMapMarkerInfo>()!;
        if (!sheet.TryGetRow(territory, out var group))
            throw new RouteFailure("UnknownLocation", "Housing map markers are unavailable.");
        var markers = group.OrderBy(m => m.SubrowId).Select(m => new Vector3(m.X, m.Y, m.Z)).ToArray();
        if (markers.Length != 62) throw new RouteFailure("UnknownLocation", "Incomplete housing map markers.");

        if (owner is null)
            owner = await Svc.Framework.RunOnFrameworkThread(() =>
            {
                var world = Svc.Objects.LocalPlayer?.CurrentWorld.RowId;
                return apartment
                    ? HousingWarpUi.FindPlotOwner(world, territory, ward, plot,
                        apartment: HousingManager.GetOwnedHouseId(EstateType.ApartmentRoom), room: room)
                    : HousingWarpUi.FindPlotOwner(world, territory, ward, plot,
                        HousingManager.GetOwnedHouseId(EstateType.PersonalEstate),
                        HousingManager.GetOwnedHouseId(EstateType.FreeCompanyEstate));
            }).WaitAsync(token).ConfigureAwait(false);
        if (owner is { } estate)
            await TryTeleportToResidenceAsync(estate.Type, estate.Id, markers[plot - 1], token).ConfigureAwait(false);
        if (!currentWardOnly) await EnsureHousingWardAsync(territory, ward, token).ConfigureAwait(false);
        var expectedRoom = await Svc.Framework.RunOnFrameworkThread(() =>
            CheckResidenceAccess(territory, ward, plot, room)).WaitAsync(token).ConfigureAwait(false);
        var entrance = apartment ? 2007402u : EstateEntrance;
        (ulong GameObjectId, Vector3 Position)? FindDoor()
        {
            token.ThrowIfCancellationRequested();
            var target = Svc.Objects.FirstOrDefault(o => o.BaseId == entrance && o.IsTargetable &&
                HousingWarpUi.MatchesEntrance(o.Position, markers, plot - 1));
            return target == null ? null : (target.GameObjectId, target.Position);
        }

        var loaded = apartment ? null : await Svc.Framework.RunOnFrameworkThread(FindDoor).WaitAsync(token).ConfigureAwait(false);
        if (loaded == null)
        {
            await PathToAreaAsync(territory, markers[plot - 1], 18, true, token).ConfigureAwait(false);
            loaded = await Svc.Framework.RunOnFrameworkThread(FindDoor).WaitAsync(token).ConfigureAwait(false);
        }
        var door = loaded ?? throw new RouteFailure("TargetNotLoaded", "The requested entrance is not loaded.");
        await PathToAsync(territory, door.Position, [entrance], token, preferCloseInteraction: apartment).ConfigureAwait(false);
        await LandAndDismountAsync(territory, "the residential entrance", token).ConfigureAwait(false);

        var stage = 0;
        var next = DateTime.MinValue;
        string? occupant = null;
        residenceError = null;
        enteringResidence = true;
        try
        {
            RecordRouteActivity("Entering residence", $"Ward {ward}, {(apartment ? $"room {expectedRoom}" : $"plot {plot}")}");
            var deadline = DateTime.UtcNow.AddSeconds(45);
            while (DateTime.UtcNow < deadline)
            {
                if (await Svc.Framework.RunOnFrameworkThread(() =>
                {
                    token.ThrowIfCancellationRequested();
                    if (Svc.Condition.Any(ConditionFlag.BetweenAreas, ConditionFlag.BetweenAreas51) || !AddonHelper.IsScreenReady())
                        return false;
                    if (Svc.ClientState.TerritoryType != territory)
                        return stage != 0 && InsideResidence(territory, ward, plot, expectedRoom);
                    if (residenceError is { Length: > 0 } error)
                        throw new RouteFailure(error == GetLogMessageText(3345) || error == GetLogMessageText(3346)
                            ? "AccessDenied" : "EntryFailed", error);
                    if (core.CurrentHousingWard != ward - 1)
                        throw new RouteFailure("EntryFailed", "The housing ward changed during entry.");
                    if (DateTime.UtcNow < next) return false;
                    if (stage == 0)
                    {
                        if (IsVisible("SelectYesno") || IsVisible("SelectString") || IsVisible("MansionSelectRoom"))
                            throw new RouteFailure("Busy", "A dialog was already open before entry.");
                        if (FindRouteTargetInRange(entrance, door.Position) is not { } target ||
                            target.GameObjectId != door.GameObjectId || !HousingWarpUi.MatchesEntrance(target.Position, markers, plot - 1))
                            throw new RouteFailure("TargetNotLoaded", "The requested entrance is no longer in reach.");
                        if (owner is { } targetOwner && HousingManager.GetOwnedHouseId(targetOwner.Type) != targetOwner.Id)
                            throw new RouteFailure("AccessDenied", "Residence ownership changed during travel.");
                        CheckResidenceAccess(territory, ward, plot, room);
                        if (!SetRouteInteractionTarget(target) || !InteractWithTarget())
                            throw new RouteFailure("EntryFailed", "Could not interact with the residential entrance.");
                        stage = apartment ? 1 : 3;
                    }
                    else if (stage == 1 && SelectApartmentMenu(expectedRoom == 0))
                        stage = expectedRoom == 0 ? 3 : 2;
                    else if (stage == 2 && SelectApartmentRoom(expectedRoom, out occupant))
                        stage = 3;
                    else if (stage == 3 && ConfirmResidence(apartment, occupant, expectedRoom))
                        stage = 4;
                    next = DateTime.UtcNow.AddMilliseconds(300);
                    return false;
                }).WaitAsync(token).ConfigureAwait(false)) return;

                await Task.Delay(100, token).ConfigureAwait(false);
            }
            throw new RouteFailure("Timeout", $"The game did not confirm residence entry (stage {stage}).");
        }
        finally { enteringResidence = false; }
    }

    private static unsafe int CheckResidenceAccess(uint territory, int ward, int plot, int room)
    {
        var manager = HousingManager.Instance();
        if (manager == null || manager->OutdoorTerritory == null || Svc.ClientState.TerritoryType != territory ||
            manager->GetCurrentWard() != ward - 1 || Svc.Objects.LocalPlayer is not { } player)
            throw new RouteFailure("EntryFailed", "The requested residential ward is not loaded.");
        var world = player.CurrentWorld.RowId;
        bool Matches(HouseId id) => id.WorldId == world && id.TerritoryTypeId == territory && id.WardIndex == ward - 1;
        if (room >= 0)
        {
            var owned = HousingManager.GetOwnedHouseId(EstateType.ApartmentRoom);
            if (Matches(owned) && owned.IsApartment && owned.ApartmentDivision == plot - 61 &&
                (room == 0 || owned.RoomNumber == room)) return 0;
            if (room == 0) throw new RouteFailure("AccessDenied", "No owned apartment in the requested building.");
            return room;
        }

        var info = manager->OutdoorTerritory->Plots[plot - 1];
        if (info.State != PlotState.OwnedEstate)
            throw new RouteFailure("UnknownLocation", "No estate hall exists on this plot.");
        bool Accessible(HouseId id) => Matches(id) && !id.IsApartment && id.PlotIndex == plot - 1;
        if (!info.IsOpen && !Accessible(HousingManager.GetOwnedHouseId(EstateType.PersonalEstate)) &&
            !Accessible(HousingManager.GetOwnedHouseId(EstateType.FreeCompanyEstate)) &&
            !Accessible(HousingManager.GetOwnedHouseId(EstateType.SharedEstate, 0)) &&
            !Accessible(HousingManager.GetOwnedHouseId(EstateType.SharedEstate, 1)))
            throw new RouteFailure("AccessDenied", "This estate is closed to visitors.");
        return -1;
    }

    private static unsafe bool InsideResidence(uint territory, int ward, int plot, int room)
    {
        var manager = HousingManager.Instance();
        if (manager == null || !manager->IsInside() || !AddonHelper.IsScreenAndPlayerReady()) return false;
        var id = manager->GetCurrentIndoorHouseId();
        if (id.TerritoryTypeId != territory || id.WardIndex != ward - 1 ||
            id.WorldId != Svc.Objects.LocalPlayer?.CurrentWorld.RowId) return false;
        if (room == -1) return !id.IsApartment && id.PlotIndex == plot - 1 && id.RoomNumber == 0;
        return id.IsApartment && id.ApartmentDivision == plot - 61 && id.RoomNumber > 0 &&
            (room == 0 ? id == HousingManager.GetOwnedHouseId(EstateType.ApartmentRoom) : id.RoomNumber == room);
    }

    private static unsafe bool SelectApartmentMenu(bool own)
    {
        if (!AddonHelper.TryGetAddonByName("SelectString", out AddonSelectString* menu) ||
            !AddonHelper.IsAddonReady(&menu->AtkUnitBase)) return false;
        var sheet = Svc.Data.GetExcelSheet<RawRow>(name: "custom/003/HouFixMansionEntrance_00359");
        var text = sheet.GetRow(own ? 0u : 2u).ReadStringColumn(1).ExtractText().NormalizeWhitespaces();
        return TrySelectMenuEntry(menu, text);
    }

    private static unsafe bool ClickListItem(AtkUnitBase* addon, AtkComponentList* list, int index)
    {
        if (list == null || index < 0 || index >= list->GetItemCount() || list->GetItemDisabledState(index))
            return false;
        var node = list->AtkComponentBase.OwnerNode;
        if (node == null || !node->AtkResNode.IsVisible()) return false;
        var click = node->AtkResNode.AtkEventManager.Event;
        while (click != null && click->State.EventType != AtkEventType.ListItemClick) click = click->NextEvent;
        if (click == null) return false;
        var data = new AtkEventData();
        data.ListItemData.ListItemRenderer = list->GetItemRenderer(index);
        if (data.ListItemData.ListItemRenderer == null) return false;
        data.ListItemData.SelectedIndex = index;
        data.ListItemData.HoveredItemIndex3 = (short)index;
        list->SelectItem(index, false);
        addon->ReceiveEvent(AtkEventType.ListItemClick, (int)click->Param, click, &data);
        return true;
    }

    private static unsafe bool SelectApartmentRoom(int room, out string? occupant)
    {
        occupant = null;
        if (!AddonHelper.TryGetAddonByName("MansionSelectRoom", out AtkUnitBase* addon) ||
            !AddonHelper.IsAddonReady(addon) || addon->AtkValuesCount < 222 || addon->AtkValues == null) return false;
        var values = addon->AtkValues;
        var page = (room - 1) / 15;
        var index = (room - 1) % 15;
        if (values[5].Type != AtkValueType.UInt || page >= values[5].UInt)
            throw new RouteFailure("UnknownLocation", "No such apartment page.");
        if (values[1].Type != AtkValueType.Int || values[1].Int != page)
        {
            ClickListItem(addon, addon->GetComponentListById(3), page);
            return false;
        }
        if (values[41].Type != AtkValueType.UInt || index >= values[41].UInt) return false;
        var row = values + 42 + 12 * index;
        if (row[0].Type != AtkValueType.UInt || row[3].Type != AtkValueType.String ||
            row[4].Type != AtkValueType.ConstString || !int.TryParse(ReadPorterText((byte*)row[3].String),
                NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number != room) return false;
        if (!HousingWarpUi.CanVisitRoom(row[0].UInt))
        {
            addon->Close(true);
            throw new RouteFailure("AccessDenied", "This apartment is closed to visitors.");
        }
        occupant = ReadPorterText((byte*)row[4].String);
        return !string.IsNullOrEmpty(occupant) && ClickListItem(addon, addon->GetComponentListById(14), index);
    }

    private static unsafe bool ConfirmResidence(bool apartment, string? occupant, int room)
    {
        if (!AddonHelper.TryGetAddonByName("SelectYesno", out AddonSelectYesno* dialog) ||
            !AddonHelper.IsAddonReady(&dialog->AtkUnitBase)) return false;
        var prompt = ReadYesNoPrompt(dialog);
        if (prompt.Length == 0) prompt = ReadPorterPromptNode(dialog->PromptText);
        var expected = apartment
            ? Svc.SeStringEvaluator.EvaluateFromAddon(occupant == null ? 6782u : 6784u, [(uint)room], Svc.ClientState.ClientLanguage).ExtractText()
            : Svc.Data.GetExcelSheet<Warp>().GetRow(131148).Question.ExtractText();
        if (prompt.Length == 0 || prompt != expected.NormalizeWhitespaces() ||
            occupant != null && !prompt.Contains(occupant, StringComparison.Ordinal))
            throw new RouteFailure("EntryFailed", "The confirmation does not match the requested residence.");
        return AddonHelper.Click(&dialog->AtkUnitBase, dialog->YesButton);
    }
}
