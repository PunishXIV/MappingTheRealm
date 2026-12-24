using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel.Models;

internal sealed record StoryStep(ushort Sequence, uint[] Completed, bool AllCompleted, (uint Quest, byte Step)[] Accepted, bool AllAccepted)
{
    internal bool IsReached(RuntimeQueryContext state)
    {
        bool Active((uint Quest, byte Step) quest) =>
            state.ActiveQuestSequences.TryGetValue(quest.Quest, out var sequence) && sequence >= quest.Step;
        return (Completed.Length == 0 || (AllCompleted ? Completed.All(state.CompletedQuestIds.Contains) : Completed.Any(state.CompletedQuestIds.Contains))) &&
               (Accepted.Length == 0 || (AllAccepted ? Accepted.All(Active) : Accepted.Any(Active)));
    }
}

internal sealed record StoryLine(StoryStep[] Steps)
{
    internal int Current(RuntimeQueryContext state) =>
        Array.Find(Steps, step => step.IsReached(state))?.Sequence ?? 0;
}

internal readonly record struct StoryRange(StoryLine Line, ushort Begin, ushort End)
{
    internal bool Shows(RuntimeQueryContext state) => Line.Current(state) is var step && step >= Begin && step < End;
}
