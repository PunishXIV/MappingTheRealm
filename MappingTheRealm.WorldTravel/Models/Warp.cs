using System.Text.RegularExpressions;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel.Models;

internal class Warp(
    uint id,
    string name,
    string question,
    uint completeParam,
    uint[] questSlots,
    uint minLevelRequirement,
    ushort gilCost,
    uint warpLogicRowId,
    bool destinationInn)
{
    public uint Id { get; } = id;
    public string Name { get; } = name;
    public string Question { get; } = question;
    public uint CompleteParam { get; } = completeParam;
    internal uint[] QuestSlots { get; } = questSlots;
    public uint[] RequiredQuests { get; } = questSlots.Take(3).ToArray();
    internal uint BlockingQuest { get; } = questSlots.ElementAtOrDefault(3);
    internal bool IsBlocked => BlockingQuest != 0 && GlobalState.Current?.AcceptedQuestIds.Contains(BlockingQuest) == true;
    public uint MinLevelRequirement { get; } = minLevelRequirement;
    public ushort GilCost { get; } = gilCost;
    public uint WarpLogicRowId { get; } = warpLogicRowId;
    public bool DestinationInn { get; } = destinationInn;

    public List<WarpInstance> Instances { get; } = new();
    internal string? MenuTitle { get; init; }
    internal Regex[] Prompts { get; init; } = [];
    public uint DataId { get; set; }
    public PopRange? PopRange { get; set; }
    public WarpType WarpType { get; set; }

    public bool IsUnlocked => AvailabilityCheck();

    private Func<bool>? _availabilityCheck;
    public Func<bool> AvailabilityCheck
    {
        get => _availabilityCheck ?? DefaultAvailability;
        set => _availabilityCheck = value;
    }

    private bool DefaultAvailability()
    {
        var ctx = GlobalState.Current;
        if (ctx == null) return true;
        if (IsBlocked) return false;

        bool levelOk = ctx.PlayerLevel >= MinLevelRequirement;
        var needed = RequiredQuests.Where(q => q != 0).ToArray();
        if (needed.Length == 0) return levelOk;

        bool questOk = CompleteParam == 1
            ? needed.All(q => ctx.CompletedQuestIds.Contains(q))
            : needed.Any(q => ctx.CompletedQuestIds.Contains(q));

        return questOk && levelOk;
    }

    public override bool Equals(object? obj) => obj is Warp other && Id == other.Id;
    public override int GetHashCode() => Id.GetHashCode();
}

internal record WarpInstance(Location Location, uint OwnerId, string OwnerType, ushort FestivalId = 0, ushort FestivalPhase = 0)
{
    internal IReadOnlyList<StoryRange> Story { get; set; } = [];
    internal bool IsEvent { get; set; }

    internal bool IsShown => Story.Count == 0 || GlobalState.Current is not { } runtime ||
        runtime.CurrentTerritory == Location.TerritoryId && runtime.VisibleWarpOwnerIds.Contains(OwnerId) ||
        Story.Any(range => range.Shows(runtime));

    internal bool IsAvailable(uint warpId)
    {
        var runtime = GlobalState.Current;
        return runtime is null || (IsShown && (runtime.ExcludedWarp != ((ulong)warpId << 32 | OwnerId)) &&
            (FestivalId == 0 || IsFestivalActive(runtime)));
    }

    private bool IsFestivalActive(RuntimeQueryContext runtime) =>
        runtime.CurrentTerritory == Location.TerritoryId
            ? runtime.ActiveFestivals is null || runtime.ActiveFestivals.Contains((FestivalId, FestivalPhase))
            : !IsEvent || runtime.RunningEventIds is null || runtime.RunningEventIds.Contains(FestivalId);
}
