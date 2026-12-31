using System;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;

namespace MappingTheRealm;

internal struct HousingWarpUi
{
    internal static (EstateType Type, HouseId Id)? FindPlotOwner(uint? world, uint territory, int ward, int plot,
        HouseId personal = default, HouseId company = default, HouseId apartment = default, int room = -1)
    {
        bool Matches(HouseId id) => id.WorldId != 0 && id.WorldId == world && id.TerritoryTypeId == territory &&
            id.WardIndex + 1 == ward && (room < 0
                ? !id.IsApartment && id.PlotIndex + 1 == plot
                : id.IsApartment && id.ApartmentDivision == plot - 61 && id.RoomNumber > 0 && (room == 0 || id.RoomNumber == room));
        if (room >= 0) return Matches(apartment) ? (EstateType.ApartmentRoom, apartment) : null;
        if (Matches(personal)) return (EstateType.PersonalEstate, personal);
        if (Matches(company)) return (EstateType.FreeCompanyEstate, company);
        return null;
    }

    internal static TeleportInfo? FindTeleport(ReadOnlySpan<TeleportInfo> destinations, EstateType type, HouseId id)
    {
        foreach (ref readonly var entry in destinations)
            if (entry.AetheryteId != 0 && entry.TerritoryId == id.TerritoryTypeId && entry.EstateType == type && entry.HouseId == id &&
                (type != EstateType.ApartmentRoom || entry.IsApartment))
                return entry;
        return null;
    }

    internal static bool MatchesEntrance(Vector3 door, Vector3[] markers, int index)
    {
        if ((uint)index >= markers.Length) return false;
        var distance = Vector3.DistanceSquared(door, markers[index]);
        if (!float.IsFinite(distance) || distance > 25 * 25) return false;
        for (var i = 0; i < markers.Length; i++)
            if (i != index && Vector3.DistanceSquared(door, markers[i]) <= distance) return false;
        return true;
    }

    internal static bool CanVisitRoom(uint flags) => (flags & 2) != 0;

    private int wardAction;
    private DateTime nextActionAt;

    internal static bool NeedsArrivalReplan(Vector3 arrival, Vector3 plannedArrival) =>
        Vector3.DistanceSquared(arrival, plannedArrival) > 36f;

    internal static int AdvanceExit(Func<int> advanceWarp, Func<int, int> advanceWard)
    {
        var result = advanceWarp();
        return result == 0 ? advanceWard(4) : result;
    }

    internal int AdvanceEntry(DateTime now, Func<int> advanceWarp, Func<int, int> advanceWard)
    {
        if (now < nextActionAt || wardAction > 3)
            return 0;

        if (wardAction == 0)
        {
            var result = advanceWarp();
            if (result == 0)
                result = advanceWard(0);
            if (result == 10)
                wardAction = 1;
            else if (result > 0)
                nextActionAt = now.AddMilliseconds(200);
            return result;
        }

        var wardResult = advanceWard(wardAction);
        if (wardResult == wardAction + 1)
            wardAction++;
        return wardResult;
    }
}
