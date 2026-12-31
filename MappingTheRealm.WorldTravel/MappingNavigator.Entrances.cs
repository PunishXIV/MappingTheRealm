using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    private const string OccultCrescentScript = "custom/009/CtsMkdEntrance_00929";
    private const string IslandSanctuaryScript = "custom/007/CtsMjiEntrance_00798";
    private const string CosmicExplorationScript = "custom/009/CtsWksEntrance_00921";
    private const string FirmamentShardScript = "custom/007/CtsHwdTranspoint_00701";
    private const string BozjaScript = "custom/007/CtsMycEntranceNormal_00705";
    private const string EurekaScript = "custom/004/CtsErkKuganeEntrance_00459";

    private sealed record Entrance(CustomTalk Talk, List<ENPC> Npcs);

    private readonly Dictionary<string, Entrance> _entrances = new(StringComparer.Ordinal);

    private void ReadEntrances()
    {
        var talks = new Dictionary<uint, Entrance>();
        foreach (var talk in _gameData.GetExcelSheet<CustomTalk>()!)
        {
            var name = talk.Name.ExtractText();
            foreach (var script in new[] { OccultCrescentScript, IslandSanctuaryScript, CosmicExplorationScript, FirmamentShardScript, BozjaScript, EurekaScript })
                if (name.Length != 0 && script.EndsWith("/" + name, StringComparison.Ordinal))
                    talks[talk.RowId] = _entrances[script] = new(talk, []);
        }

        foreach (var npc in _enpcBaseSheet)
            foreach (var data in npc.ENpcData)
                if (talks.TryGetValue(data.RowId, out var entrance) && ENpcs.TryGetValue(npc.RowId, out var placed))
                    entrance.Npcs.Add(placed);
    }
}
