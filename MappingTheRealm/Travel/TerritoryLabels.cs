using Lumina.Excel.Sheets;

namespace MappingTheRealm;

internal static class TerritoryLabels
{
    internal static string? Name(uint id)
    {
        var name = Svc.Data.GetExcelSheet<TerritoryType>()?.GetRowOrDefault(id)?.PlaceName.ValueNullable?.Name.ExtractText();
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    internal static string ForLog(uint id) =>
        id != 0 && Name(id) is { } name ? $"T{id} ({name})" : $"T{id}";
}
