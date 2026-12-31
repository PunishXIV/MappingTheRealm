using Lumina.Excel;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.GameData;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;
using Warp = MappingTheRealm.WorldTravel.Models.Warp;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private const uint FestiveEndeavorsQuestId = 65984;
    private const uint ReclamationQuestId = 66056;

    internal static bool IsScriptedQuestWarp(uint id) => (id & 0xFFF00000u) == 0xFFE00000u;

    internal static uint ScriptedQuestId(uint id) => id & 0x1FFFFu;

    private static readonly Dictionary<(uint Quest, uint City), (uint Prompt, byte[] Steps)> Landings = new()
    {
        [(ReclamationQuestId, 130)] = (99, [0]),
        [(66489, 132)] = (74, [0]),
        [(66488, 132)] = (100, [255]),
        [(66511, 132)] = (58, [255]),
        [(66055, 132)] = (197, [0, 1]),
        [(66055, 130)] = (199, [255]),
        [(66043, 132)] = (90, [2, 3]),
        [(66043, 128)] = (190, [6, 7]),
        [(66064, 130)] = (91, [2, 3]),
        [(66064, 128)] = (161, [6, 7]),
        [(66082, 128)] = (90, [2, 3]),
        [(66082, 132)] = (158, [6, 7]),
    };

    private sealed record QuestDoor(uint Number, byte[] Steps, uint Arrival, uint Prompt);

    private void AddScriptedQuestWarps(uint actor, uint sourceTerritory, uint destinationTerritory, uint replacedWarpId = 0,
        QuestDoor[]? doors = null)
    {
        if (_questSheet is null || !ENpcs.TryGetValue(actor, out var npc) ||
            !_territorySheet.TryGetRow(destinationTerritory, out var territory))
            return;

        var sources = npc.Location.Where(location => location.TerritoryId == sourceTerritory).ToArray();
        if (sources.Length == 0) return;

        var place = territory.PlaceName.Value.Name.ExtractText();
        if (string.IsNullOrWhiteSpace(place)) return;
        var levels = _gameData.GetExcelSheet<Level>()!;
        var sheetNames = _gameData.Excel.SheetNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var owner = WarpNpcs.GetValueOrDefault(actor) ?? new WarpNPC(actor, npc.Name);
        var hasActorRow = _enpcBaseSheet.TryGetRow(actor, out var actorRow);
        var selected = doors?.ToDictionary(door => 65536u + door.Number);
        foreach (var quest in _questSheet)
        {
            var door = selected?.GetValueOrDefault(quest.RowId);
            if (selected != null && door is null) continue;
            var landing = door is null && sourceTerritory == destinationTerritory;
            uint? promptRow = null;
            var sequences = Array.Empty<byte>();
            if (door != null)
            {
                promptRow = door.Prompt;
                sequences = door.Steps;
            }
            else if (landing)
            {
                if (!Landings.TryGetValue((quest.RowId, sourceTerritory), out var stop)) continue;
                (promptRow, sequences) = stop;
            }

            var parameters = quest.QuestParams;
            if (!parameters.Any(p => p.ScriptArg == actor && p.ScriptInstruction.ExtractText().StartsWith("ACTOR", StringComparison.Ordinal)) ||
                (sourceTerritory != destinationTerritory &&
                 !parameters.Any(p => p.ScriptArg == destinationTerritory && p.ScriptInstruction.ExtractText().StartsWith("TERRITORYTYPE", StringComparison.Ordinal))))
                continue;

            var visible = GetPortalQuestSequences(quest.RowId, actor);
            if (!landing && door is null) sequences = visible;
            else if (!sequences.All(visible.Contains)) continue;
            if (sequences.Length == 0)
            {
                if (!hasActorRow ||
                    !actorRow.ENpcData.Any(handler => handler.Is<Quest>() && handler.RowId == quest.RowId))
                    continue;
                sequences = quest.QuestListenerParams
                    .Where(listener => listener.VisibleBool && ENpcs.TryGetValue(listener.Listener, out var target) &&
                        target.Location.Any(location => location.TerritoryId == destinationTerritory))
                    .Select(listener => listener.ActorSpawnSeq)
                    .Distinct()
                    .Take(2)
                    .ToArray();
                if (sequences.Length != 1) continue;
            }

            var arrivals = parameters
                .Where(p => p.ScriptInstruction.ExtractText().StartsWith("POPRANGE", StringComparison.Ordinal))
                .Select(p => levels.GetRowOrDefault(p.ScriptArg))
                .Where(level => level.HasValue)
                .Select(level => level.GetValueOrDefault())
                .Where(level => level.Territory.RowId == destinationTerritory)
                .Where(level => door is null || level.RowId == door.Arrival)
                .Where(level => !landing || level.RowId is 4103351 or 4103392 or 4103402)
                .DistinctBy(level => level.RowId)
                .ToArray();
            if (arrivals.Length != 1) continue;

            var key = quest.Id.ExtractText();
            if (!int.TryParse(key.AsSpan(key.LastIndexOf('_') + 1), out var number)) continue;
            var sheetName = $"quest/{number / 100:D3}/{key}";
            if (!sheetNames.Contains(sheetName)) continue;
            if (_gameData.GetExcelSheet<RawRow>(name: sheetName) is not { } localized) continue;
            var promptKeys = promptRow is null
                ? QuestScript.EntrancePrompts(_gameData.GetFile($"game_script/{sheetName}.luab")?.Data,
                    localized.Select(text => text.ReadStringColumn(0).ExtractText()).ToHashSet(StringComparer.Ordinal))
                : [];
            var prompts = localized
                .Where(text => promptRow is { } row ? text.RowId == row : promptKeys.Contains(text.ReadStringColumn(0).ExtractText()))
                .Select(text => text.ReadStringColumn(1))
                .Where(text => !string.IsNullOrWhiteSpace(text.ExtractText()))
                .ToArray();
            if (prompts.Length == 0) continue;

            var arrival = arrivals[0];
            var questId = quest.RowId;
            var id = 0xFFE00000u | questId;
            if (door != null && actor == 1043864) id |= 1u << 17;
            if (landing && questId != ReclamationQuestId)
                id |= sourceTerritory switch { 130 => 1u << 17, 132 => 2u << 17, _ => 3u << 17 };
            var entryPrerequisites = (questId == FestiveEndeavorsQuestId || landing) && sequences.Contains((byte)0)
                ? quest.PreviousQuest.Select(previous => previous.RowId).Where(previous => previous != 0).ToArray()
                : [];
            var warp = new Warp(id, place, prompts[0].ExtractText(), 0, entryPrerequisites, 0, 0, 0, false)
            {
                DataId = actor,
                MenuTitle = landing ? quest.Name.ExtractText() : null,
                Prompts = Array.ConvertAll(prompts, PromptText.Pattern),
                PopRange = new PopRange(arrival.RowId)
                {
                    Location = new Location(destinationTerritory, arrival.X, arrival.Y, arrival.Z, 0),
                },
                WarpType = WarpType.ENpc,
                AvailabilityCheck = () => GlobalState.Current is { } state &&
                    (state.ActiveQuestSequences.TryGetValue(questId, out var sequence)
                        ? sequences.Contains(sequence)
                        : entryPrerequisites.Length > 0 && !state.AcceptedQuestIds.Contains(questId) &&
                          !state.CompletedQuestIds.Contains(questId) && entryPrerequisites.All(state.CompletedQuestIds.Contains)),
            };
            if (!Warps.TryAdd(id, warp)) continue;

            if (replacedWarpId != 0 && Warps.TryGetValue(replacedWarpId, out var regularWarp))
            {
                var regularAvailable = regularWarp.AvailabilityCheck;
                regularWarp.AvailabilityCheck = () => regularAvailable() && !warp.IsUnlocked;
            }

            foreach (var source in sources)
            {
                warp.Instances.Add(new WarpInstance(source, actor, "npc"));
                if (!owner.Location.Contains(source))
                    owner.Location.Add(source);
            }
            owner.Warps.Add(warp);
            WarpNpcs[actor] = owner;
        }
    }
}
