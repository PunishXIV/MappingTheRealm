using System;
using System.Collections.Generic;
using System.Linq;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel;

namespace MappingTheRealm;

internal static class TravelTerritories
{
    private static readonly Lazy<uint[]> Districts = new(() => Svc.Data.GetExcelSheet<TerritoryType>()
        .Where(IsHousing).Select(row => row.RowId).ToArray());

    internal static uint[] HousingDistricts => Districts.Value;
    internal static bool IsHousing(uint id) => HousingDistricts.Contains(id);
    private static bool IsHousing(TerritoryType territory) =>
        territory.TerritoryIntendedUse.RowId == MappingNavigator.HousingDistrictUse;

    internal static RowRef<ExVersion> CatalogExpansion(TerritoryType territory, IEnumerable<TerritoryType> territories)
    {
        if (!IsHousing(territory) || territory.ExVersion.RowId != 0 || territory.PlaceNameZone.RowId == 0)
            return territory.ExVersion;

        var cityExpansions = territories.Where(row => row.IsInUse && row.TerritoryIntendedUse.RowId == 0 &&
                row.PlaceNameZone.RowId == territory.PlaceNameZone.RowId && row.PlaceNameRegion.RowId == territory.PlaceNameRegion.RowId)
            .Select(row => row.ExVersion).DistinctBy(expansion => expansion.RowId).Take(2).ToArray();
        return cityExpansions.Length == 1 ? cityExpansions[0] : territory.ExVersion;
    }

    internal static string TerritoryName(uint id)
    {
        var row = Svc.Data.GetExcelSheet<TerritoryType>()?.GetRowOrDefault(id);
        var name = row?.PlaceName.Value.Name.ExtractText();
        return string.IsNullOrEmpty(name) ? $"Territory {id}" : name;
    }
}
