using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Resources;
using System.Text.RegularExpressions;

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

    internal static string F(FormattableString text) => string.Format(CultureInfo.CurrentCulture, T(text.Format), text.GetArguments());

    private static readonly (string Key, string Prefix, Regex Pattern)[] Templates = Array.ConvertAll(new[]
    {
        "Moving to {0}",
        "Teleporting to {0}",
        "Changing area to {0}",
        "Using aethernet to {0}",
        "Using warp to {0}",
        "Using chocobo porter to {0}",
        "Using portal to {0}",
        "Travelling to the moon to {0}",
        "Taking scripted ride to {0}",
        "Returning to base to {0}",
        "Planned route ({0} legs)",
        "Leg {0} complete",
        "Leg {0} interrupted",
        "Dismounting at {0}",
        "Could not visit {0}",
        "Stop {0} of {1}",
        "Opening World Visit for {0}",
        "Waiting for World Visit to {0}",
        "Step {0}/{1} ({2}, {3} -> {4}): {5}",
        "No MappingTheRealm route was found to {0}.",
        "No complete walking path reaches exit {0} from the current position.",
        "No complete flight path reaches {0} from {1}.",
        "No verified landing spot with a short walk to NPC {0} was reachable.",
        "Reached the approach, but target {0} was missing or untargetable after 5 seconds.",
        "The player changed territory to {0} before reaching the waypoint in {1}.",
        "The player arrived in {0} during the teleport step.",
        "local navigation did not accept a move to {0} within 30 seconds.",
        "Warp {0} is unavailable. Object {1} was missing or untargetable at the approach.",
        "Warp {0} showed an unexpected confirmation prompt.",
        "The game rejected warp {0} because the player was too far away.",
        "Aethernet {0} -> {1} did not transition.",
        "The Aethernet menu did not open for crystal {0}.{1}",
        "Could not select destination {0} in the Aethernet menu for crystal {1}.",
        "The shard {0} is still out of interaction range after approaching.",
        "Could not reach ground within {0} yalms of {1} after {2} route attempt(s) from {3} ground candidate(s).",
        "No reachable {0} was found by MappingTheRealm.",
        "No navigable ground was found near the map flag in {0} at X {1}, Z {2}.",
        "No partial walking route makes progress toward {0}.",
        "The live position in {0} is unavailable.",
        "Could not leave {0} to start the route.",
        "No exit is unlocked in {0}.",
        "No housing entrance is unlocked for {0}.",
        "The game did not enter {0}, ward {1}.",
        "No route from the estimated ward {0} arrival to this point.",
        "No route to stop {0}.",
        "No cached walk to stop {0}. Recheck after entering this zone.",
        "No cast-checked positions were found for {0}.",
        "None of the attempted fishing stands for {0} could be reached.",
        "The approach ended outside the walkable area at {0}.",
        "The character did not land and dismount at {0}.",
        "Arrived, but {0} was unavailable.",
        "The game rejected {0} at {1}.",
        "Could not reach a verified position inside {0}.",
        "{0} regions still undiscovered. No more candidate positions.",
        "{0} is outside the region reachable through in-game World Visit.",
        "{0} is disabled in the World Visit menu.",
        "{0} No alternative route was found to {1}.",
        "{0}/{1} confirmed. No log credit after two attempts for {2}.",
        "{0}/{1} confirmed",
        "No jump to {0} found",
        "Recording {0}",
        "Building meshes {0} of {1}",
        "Ready, {0} of {1} tiles non-empty, {2} s; walking ready after {3} s; jumps off",
        "Ready, {0} of {1} tiles non-empty, {2} s; walking ready after {3} s",
        "Walking ready after {0} s; jumps off",
        "Walking ready after {0} s; jumps wave {1}, {2} polygons",
        "Walking ready after {0} s; jumps {1} of {2}",
        "meshes {0} of {1}",
        "jumps wave {0}",
        "jumps {0} of {1}",
    }, key => (key, key[..key.IndexOf('{')], new Regex("^" + Regex.Replace(Regex.Escape(key), @"\\\{\d\}", "(.*?)") + "$", RegexOptions.Singleline)));

    [return: NotNullIfNotNull(nameof(text))]
    internal static string? Message(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        if (resources.GetString(text, CultureInfo.InvariantCulture) is { } exact) return exact;
        foreach (var (key, prefix, pattern) in Templates)
            if (text.StartsWith(prefix, StringComparison.Ordinal) && pattern.Match(text) is { Success: true } match)
                return string.Format(CultureInfo.InvariantCulture, T(key), match.Groups.Values.Skip(1).Select(g => (object)Message(g.Value)).ToArray());
        return text;
    }
}
