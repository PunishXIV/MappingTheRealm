using Lumina.Excel.Sheets;

namespace MappingTheRealm.WorldTravel;

internal static class TerritoryAccess
{
    private const uint EurekaUse = 41;
    private const uint BozjaUse = 48;
    private const uint OccultCrescentUse = 61;
    private static volatile HashSet<uint> occultCrescent = [];
    private static volatile HashSet<uint> bozja = [];
    private static volatile HashSet<uint> eureka = [];
    private static volatile Dictionary<uint, uint> liveCopies = [];

    internal static void Load(IEnumerable<TerritoryType> territories)
    {
        occultCrescent = territories.Where(row => row.TerritoryIntendedUse.RowId == OccultCrescentUse).Select(row => row.RowId).ToHashSet();
        bozja = territories.Where(row => row.TerritoryIntendedUse.RowId == BozjaUse).Select(row => row.RowId).ToHashSet();
        eureka = territories.Where(row => row.TerritoryIntendedUse.RowId == EurekaUse).Select(row => row.RowId).ToHashSet();
    }

    internal static void AddCopy(uint copy, uint live) => liveCopies = new(liveCopies) { [copy] = live };

    internal static uint LiveCopy(uint territory) => liveCopies.GetValueOrDefault(territory, territory);

    internal static bool AreEquivalent(uint first, uint second) => first == second || LiveCopy(first) == LiveCopy(second);

    internal static bool IsOccultCrescentTerritory(uint territory) => occultCrescent.Contains(territory);
    internal static bool IsBozjaTerritory(uint territory) => bozja.Contains(territory);
    internal static bool IsEurekaTerritory(uint territory) => eureka.Contains(territory);

    internal static bool RequiresOccultCrescentExit(uint from, uint to) =>
        from != to && IsOccultCrescentTerritory(from);

    internal static bool IsRestricted(TerritoryType territory) =>
        territory.QuestBattle.RowId != 0 ||
        territory.ContentFinderCondition.RowId != 0 ||
        territory.TerritoryIntendedUse.RowId == 6;
}
