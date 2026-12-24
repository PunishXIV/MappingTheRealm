namespace MappingTheRealm.WorldTravel.Runtime;

internal static class MappingConfig
{
    public static bool UseAetherytes = true;
    public static bool UseAethernet = true;
    public static bool UseMount = true;
    public static bool UseFlight = true;
    public static uint MountId = 1;
    public static bool UseWarps = true;
    public static bool UseChocoboPorter = true;
    public static float DistanceToNPCs = 5.4f;
    public static uint MaxWalkDistance = 9999;
    public static uint MinRunDistance = 30;
    public static uint MinMountDistance;
    public static int MinimumGilReserve;
    public static int MinimumPaidTravelSavingsSeconds;
    public static bool PreferCheapest, PreferFastest;
    public static bool UseConnectionCheck = true;
    public static HashSet<uint> ExcludedAetheryteIds { get; set; } = [];
}
