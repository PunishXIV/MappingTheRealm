using System;
using Lumina;
using Lumina.Data;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal static class EnglishData
{
    private static readonly Lazy<Language> Current = new(() => LanguageFor(Svc.Data.GameData));

    internal static Language LanguageFor(GameData data) =>
        data.GetExcelSheet<PlaceName>(Language.English) is { Count: > 0 } ? Language.English : data.Options.DefaultExcelLanguage;

    internal static ExcelSheet<T>? Sheet<T>() where T : struct, IExcelRow<T> =>
        Svc.Data.GameData?.GetExcelSheet<T>(Current.Value);

    internal static T? Row<T>(uint id) where T : struct, IExcelRow<T> =>
        Sheet<T>()?.GetRowOrDefault(id);
}
