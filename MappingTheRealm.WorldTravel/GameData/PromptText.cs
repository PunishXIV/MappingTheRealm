using System.Text.RegularExpressions;
using Lumina.Text.Payloads;
using Lumina.Text.ReadOnly;

namespace MappingTheRealm.WorldTravel.GameData;

internal static class PromptText
{
    internal static Regex Pattern(ReadOnlySeString text) => new($@"^\s*{string.Concat(text.Select(Part))}\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    private static string Part(ReadOnlySePayload payload) => payload.Type == ReadOnlySePayloadType.Text
        ? string.Join(@"\s+", Regex.Split(payload.ToString(), @"\s+").Select(Regex.Escape))
        : payload.MacroCode switch
        {
            MacroCode.NewLine or MacroCode.NonBreakingSpace or MacroCode.SoftHyphen => @"[\s\u00AD]*",
            MacroCode.Hyphen => "-",
            _ => ".*?",
        };
}
