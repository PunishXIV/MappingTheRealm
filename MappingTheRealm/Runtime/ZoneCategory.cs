namespace MappingTheRealm.Navigation;

internal enum ZoneCategory { Overworld, Duties, Housing, Other, Unused }

internal enum ZonePreset { Visit, Overworld, Duties }

internal static class ZoneCategories
{
    internal static ZoneCategory Classify(bool inUse, uint use, bool duty, bool questBattle, bool exclusive) =>
        !inUse ? ZoneCategory.Unused : use switch
        {
            0 or 1 => ZoneCategory.Overworld,
            13 or 14 => ZoneCategory.Housing,
            _ when duty || questBattle || exclusive || use is 6 or 7 => ZoneCategory.Duties,
            _ => ZoneCategory.Other,
        };

    internal static string Name(ZoneCategory category) => category switch
    {
        ZoneCategory.Overworld => "Overworld",
        ZoneCategory.Duties => "Instances and duties",
        ZoneCategory.Housing => "Housing",
        ZoneCategory.Unused => "Unused layouts",
        _ => "Other zones",
    };

    internal static string Kind(uint use, string? contentType, bool questBattle) => use switch
    {
        0 => "Cities",
        1 => "Field zones",
        2 => "Inns",
        6 => "Starting city instances",
        7 => "Quest battles",
        13 => "Housing wards",
        14 => "Housing interiors",
        20 or 23 or 64 or 65 => "Gold Saucer",
        28 or 37 => "PvP",
        31 => "Deep dungeons",
        49 => "Island Sanctuary",
        60 => "Cosmic Exploration",
        _ when !string.IsNullOrWhiteSpace(contentType) => contentType,
        _ when questBattle => "Quest battles",
        _ => "Other",
    };

    internal static bool InPreset(ZonePreset preset, ZoneCategory category, ZoneBuildKind kind) => preset switch
    {
        ZonePreset.Overworld => category == ZoneCategory.Overworld,
        ZonePreset.Duties => category == ZoneCategory.Overworld || category == ZoneCategory.Duties && kind != ZoneBuildKind.FieldVariant,
        _ => false,
    };

    internal static bool RequiresLiveLayout(uint use) => use == 13;
}
