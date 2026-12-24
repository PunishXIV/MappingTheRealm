using Lumina;
using Lumina.Data;

namespace MappingTheRealm.WorldTravel.GameData;

internal static class GameExcelLanguage
{
    internal static LuminaOptions Options(int clientLanguage) => new()
    {
        DefaultExcelLanguage = (Language)clientLanguage,
        PanicOnSheetChecksumMismatch = false,
    };
}
