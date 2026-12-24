using System.Collections.Generic;
using System.Globalization;
using System.Resources;

namespace MappingTheRealm.Navigation;

internal static class L
{
    internal static readonly Dictionary<string, string> Languages = new()
    {
        ["en"] = "English", ["de"] = "Deutsch", ["fr"] = "Français", ["ja"] = "日本語",
        ["ko"] = "한국어", ["zh-Hans"] = "简体中文", ["zh-Hant"] = "繁體中文"
    };

    private static ResourceManager resources = Manager("en");
    private static ResourceManager Manager(string language) =>
        new("MappingTheRealm.Localization.Strings" + (language == "en" ? "" : "." + language), typeof(L).Assembly);

    internal static void Select(string language)
    {
        if (string.IsNullOrEmpty(language)) language = Svc.PluginInterface.UiLanguage;
        var code = language.ToLowerInvariant() switch
        {
            "tw" or "zh-tw" or "zh-hant" or "zh-hk" => "zh-Hant",
            "zh" or "zh-cn" or "zh-hans" => "zh-Hans",
            "jp" => "ja",
            _ => language.Split('-')[0]
        };
        resources = Manager(Languages.ContainsKey(code) ? code : "en");
    }

    internal static string T(string key) => resources.GetString(key, CultureInfo.InvariantCulture) ?? key;
}
