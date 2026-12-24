using Lumina.Data;
using Lumina.Excel;

namespace MappingTheRealm.Navigation;

internal static class EnglishData
{
    internal static ExcelSheet<T>? Sheet<T>() where T : struct, IExcelRow<T> =>
        Svc.Data.GameData?.GetExcelSheet<T>(Language.English);

    internal static T? Row<T>(uint id) where T : struct, IExcelRow<T> =>
        Sheet<T>()?.GetRowOrDefault(id);
}
