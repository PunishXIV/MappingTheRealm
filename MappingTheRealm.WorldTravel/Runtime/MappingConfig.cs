namespace MappingTheRealm.WorldTravel.Runtime;

internal static class MappingConfig
{
    private static readonly Values Defaults = new();
    private static readonly AsyncLocal<Values?> Local = new();
    private static Values Current => Local.Value ?? Defaults;
    internal static void BeginQuery() => Local.Value = new();
    internal static void EndQuery() => Local.Value = null;

    private sealed class Values
    {
        internal bool UseAetherytes = true;
        internal bool UseAethernet = true;
        internal bool UseMount = true;
        internal bool UseFlight = true;
        internal uint MountId = 1;
        internal bool UseWarps = true;
        internal bool UseChocoboPorter = true;
        internal float DistanceToNPCs = 5.4f;
        internal uint MaxWalkDistance = 9999;
        internal uint MinRunDistance = 30;
        internal uint MinMountDistance;
        internal int MinimumGilReserve;
        internal int MinimumPaidTravelSavingsSeconds;
        internal bool PreferCheapest;
        internal bool PreferFastest;
        internal bool StayInZone;
        internal bool UseConnectionCheck = true;
        internal HashSet<uint> ExcludedAetheryteIds { get; set; } = [];
    }

    public static bool UseAetherytes { get => Current.UseAetherytes; set => Current.UseAetherytes = value; }
    public static bool UseAethernet { get => Current.UseAethernet; set => Current.UseAethernet = value; }
    public static bool UseMount { get => Current.UseMount; set => Current.UseMount = value; }
    public static bool UseFlight { get => Current.UseFlight; set => Current.UseFlight = value; }
    public static uint MountId { get => Current.MountId; set => Current.MountId = value; }
    public static bool UseWarps { get => Current.UseWarps; set => Current.UseWarps = value; }
    public static bool UseChocoboPorter { get => Current.UseChocoboPorter; set => Current.UseChocoboPorter = value; }
    public static float DistanceToNPCs { get => Current.DistanceToNPCs; set => Current.DistanceToNPCs = value; }
    public static uint MaxWalkDistance { get => Current.MaxWalkDistance; set => Current.MaxWalkDistance = value; }
    public static uint MinRunDistance { get => Current.MinRunDistance; set => Current.MinRunDistance = value; }
    public static uint MinMountDistance { get => Current.MinMountDistance; set => Current.MinMountDistance = value; }
    public static int MinimumGilReserve { get => Current.MinimumGilReserve; set => Current.MinimumGilReserve = value; }
    public static int MinimumPaidTravelSavingsSeconds { get => Current.MinimumPaidTravelSavingsSeconds; set => Current.MinimumPaidTravelSavingsSeconds = value; }
    public static bool PreferCheapest { get => Current.PreferCheapest; set => Current.PreferCheapest = value; }
    public static bool PreferFastest { get => Current.PreferFastest; set => Current.PreferFastest = value; }
    public static bool StayInZone { get => Current.StayInZone; set => Current.StayInZone = value; }
    public static bool UseConnectionCheck { get => Current.UseConnectionCheck; set => Current.UseConnectionCheck = value; }
    public static HashSet<uint> ExcludedAetheryteIds { get => Current.ExcludedAetheryteIds; set => Current.ExcludedAetheryteIds = value; }
}
