using System.Numerics;

namespace MappingTheRealm.WorldTravel.Runtime;

internal static class GlobalState
{
    [ThreadStatic]
    internal static RuntimeQueryContext? Current;

    internal static void Begin(RuntimeQueryContext ctx) => Current = ctx;
    internal static void End() => Current = null;
}

internal class RuntimeQueryContext
{
    public HashSet<uint> CompletedQuestIds = new();
    public HashSet<uint> AcceptedQuestIds = new();
    public Dictionary<uint, byte> ActiveQuestSequences = new();
    public HashSet<uint> AttunedAetheryteIds = new();
    public Dictionary<uint, uint> AetheryteCosts = new();
    internal (int Count, uint? Mode, uint? Allowance) TeleportTickets;
    public HashSet<uint> CompletedAetherCurrentZoneIds = new();
    public HashSet<uint> ChocoboPorterUnlockedStandIds = new();
    public HashSet<uint> VisibleWarpOwnerIds = new();
    public HashSet<(ushort Id, ushort Phase)>? ActiveFestivals;
    public HashSet<ushort>? RunningEventIds;
    public ulong ExcludedWarp;
    public Dictionary<uint, int> MountSpeedLevels = new();
    public ushort WksDevGrade;
    public uint WksFunctionTerritoryId;
    public uint WksAethernetAttunements;
    public bool HasWksFunctionState;
    public uint? OccultAethernetAttunements;
    public uint? BozjaAethernetAttunements;
    public uint? EurekaAethernetAttunements;
    public bool TeleportUnlocked;
    public bool TeleportBlocked;
    public uint ReturnActionId;
    public long Gil;
    public byte PlayerLevel;
    public uint CurrentTerritory;
    public float PlayerX, PlayerY, PlayerZ;
    internal Vector3 PlayerPosition
    {
        get => new(PlayerX, PlayerY, PlayerZ);
        set => (PlayerX, PlayerY, PlayerZ) = (value.X, value.Y, value.Z);
    }
    public bool MountUnlocked;
    public uint NoMountTerritoryId;
    public uint NoFlightTerritoryId;
    public bool IsMounted;
    public bool IsFlying;
    public bool CanSprint;
    public bool IsSprinting;
    public HashSet<int> ReachableNodeIds = new();
    public bool HasReachability;
    public HashSet<int> GoalReachableNodeIds = new();
    public bool HasGoalReachability;
    public bool? DirectGoalReachable;
    internal FlightRouteChecks? FlightChecks;

    internal RuntimeQueryContext Clone() => new()
    {
        CompletedQuestIds = new HashSet<uint>(CompletedQuestIds),
        AcceptedQuestIds = new HashSet<uint>(AcceptedQuestIds),
        ActiveQuestSequences = new Dictionary<uint, byte>(ActiveQuestSequences),
        AttunedAetheryteIds = new HashSet<uint>(AttunedAetheryteIds),
        AetheryteCosts = new Dictionary<uint, uint>(AetheryteCosts),
        TeleportTickets = TeleportTickets,
        CompletedAetherCurrentZoneIds = new HashSet<uint>(CompletedAetherCurrentZoneIds),
        ChocoboPorterUnlockedStandIds = new HashSet<uint>(ChocoboPorterUnlockedStandIds),
        VisibleWarpOwnerIds = new HashSet<uint>(VisibleWarpOwnerIds),
        ActiveFestivals = ActiveFestivals is null ? null : new(ActiveFestivals),
        RunningEventIds = RunningEventIds is null ? null : new(RunningEventIds),
        ExcludedWarp = ExcludedWarp,
        MountSpeedLevels = new Dictionary<uint, int>(MountSpeedLevels),
        WksDevGrade = WksDevGrade,
        WksFunctionTerritoryId = WksFunctionTerritoryId,
        WksAethernetAttunements = WksAethernetAttunements,
        HasWksFunctionState = HasWksFunctionState,
        OccultAethernetAttunements = OccultAethernetAttunements,
        BozjaAethernetAttunements = BozjaAethernetAttunements,
        EurekaAethernetAttunements = EurekaAethernetAttunements,
        TeleportUnlocked = TeleportUnlocked,
        TeleportBlocked = TeleportBlocked,
        ReturnActionId = ReturnActionId,
        Gil = Gil,
        PlayerLevel = PlayerLevel,
        CurrentTerritory = CurrentTerritory,
        PlayerX = PlayerX,
        PlayerY = PlayerY,
        PlayerZ = PlayerZ,
        MountUnlocked = MountUnlocked,
        NoMountTerritoryId = NoMountTerritoryId,
        NoFlightTerritoryId = NoFlightTerritoryId,
        IsMounted = IsMounted,
        IsFlying = IsFlying,
        CanSprint = CanSprint,
        IsSprinting = IsSprinting,
        ReachableNodeIds = new HashSet<int>(ReachableNodeIds),
        HasReachability = HasReachability,
        GoalReachableNodeIds = new HashSet<int>(GoalReachableNodeIds),
        HasGoalReachability = HasGoalReachability,
        DirectGoalReachable = DirectGoalReachable,
        FlightChecks = FlightChecks,
    };
}
