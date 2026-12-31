using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private const byte AllQuestsOperator = 1;
    private uint[] _storyQuests = [];

    private void ApplyStoryVisibility()
    {
        var instances = Warps.Values.SelectMany(warp => warp.Instances).ToLookup(instance => instance.OwnerId);
        var ranges = new Dictionary<uint, List<StoryRange>>();
        var quests = new HashSet<uint>();
        foreach (var row in _gameData.GetExcelSheet<Story>()!)
        {
            StoryLine? line = null;
            foreach (var listener in row.StoryListener)
            {
                var owner = listener.Listener.RowId;
                if (owner == 0 || !instances.Contains(owner)) continue;
                if (line is null)
                {
                    line = ReadStoryLine(row);
                    foreach (var step in line.Steps)
                    {
                        quests.UnionWith(step.Completed);
                        quests.UnionWith(step.Accepted.Select(accepted => accepted.Quest));
                    }
                }
                if (!ranges.TryGetValue(owner, out var list))
                    ranges.Add(owner, list = []);
                list.Add(new(line, listener.SequenceBegin, listener.SequenceEnd));
            }
        }

        foreach (var (owner, list) in ranges)
            foreach (var instance in instances[owner])
                instance.Story = list;
        _storyQuests = [.. quests];
    }

    private void RemoveNamelessWarpNpcs()
    {
        foreach (var warp in Warps.Values)
            warp.Instances.RemoveAll(instance => instance.OwnerType == "npc" &&
                _enpcResidentSheet.TryGetRow(instance.OwnerId, out var npc) && npc.Singular.IsEmpty);
    }

    private void MarkEventWarps()
    {
        if (_questSheet is null) return;
        var events = _questSheet.Select(quest => quest.Festival.RowId).Where(id => id != 0).ToHashSet();
        foreach (var instance in Warps.Values.SelectMany(warp => warp.Instances))
            instance.IsEvent = events.Contains(instance.FestivalId);
    }

    private static StoryLine ReadStoryLine(Story row) => new(
    [
        .. row.StoryDefine
            .Select(define => new StoryStep(
                define.Sequence,
                [.. define.CompletedQuest.Where(quest => quest.RowId != 0).Select(quest => quest.RowId)],
                define.CompletedQuestOperator == AllQuestsOperator,
                [.. define.AcceptedQuest.Zip(define.AcceptedQuestSequence, (quest, step) => (quest.RowId, step)).Where(quest => quest.RowId != 0)],
                define.AcceptedQuestOperator == AllQuestsOperator))
            .Where(step => step.Sequence != 0 && (step.Completed.Length != 0 || step.Accepted.Length != 0))
            .OrderByDescending(step => step.Sequence),
    ]);
}
