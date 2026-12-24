using System.Numerics;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.WorldTravel;

internal sealed record NpcQuest(uint Id, string Name, byte[] SpawnSequences, uint[] Previous);
internal sealed record NpcPlacement(uint Id, string Name, uint Territory, string Zone, uint Map, Vector3 Position, NpcQuest[] Quests);

internal partial class MappingNavigator
{
    internal ILookup<uint, NpcPlacement> NpcCatalog(CancellationToken token)
    {
        var related = new Dictionary<uint, HashSet<uint>>();
        var spawn = new Dictionary<(uint Npc, uint Quest), HashSet<byte>>();
        if (_questSheet != null)
            foreach (var quest in _questSheet)
            {
                token.ThrowIfCancellationRequested();
                foreach (var listener in quest.QuestListenerParams)
                {
                    uint id = listener.Listener;
                    if (id == 0 || !ENpcs.ContainsKey(id)) continue;
                    if (!related.TryGetValue(id, out var ids)) related[id] = ids = [];
                    ids.Add(quest.RowId);
                    if (!listener.VisibleBool) continue;
                    if (!spawn.TryGetValue((id,quest.RowId), out var seq)) spawn[(id,quest.RowId)] = seq = [];
                    seq.Add(listener.ActorSpawnSeq);
                }
            }

        var rows = new List<NpcPlacement>();
        var territories = GetTerritories();
        foreach (var npc in ENpcs.Values)
        {
            token.ThrowIfCancellationRequested();
            var ids = related.GetValueOrDefault(npc.Id) ?? [];
            if (_enpcBaseSheet.TryGetRow(npc.Id, out var actor))
                foreach (var entry in actor.ENpcData)
                    if (entry.Is<Quest>()) ids.Add(entry.RowId);
            var quests = new List<NpcQuest>();
            foreach (var id in ids.Order())
                if (id != 0 && _questSheet != null && _questSheet.TryGetRow(id, out var quest))
                    quests.Add(new(id, quest.Name.ExtractText(), spawn.GetValueOrDefault((npc.Id,id))?.Order().ToArray() ?? [],
                        quest.PreviousQuest.Select(q => q.RowId).Where(q => q != 0).ToArray()));
            var links = quests.ToArray();
            var name = _enpcResidentSheet.TryGetRow(npc.Id, out var resident)
                ? resident.Singular.ExtractText().Trim() : npc.Name.Trim();
            if (string.IsNullOrEmpty(name) || name == npc.Id.ToString()) name = "Unnamed NPC";
            foreach (var location in npc.Location)
            {
                var t = location.TerritoryId;
                if (!_territorySheet.TryGetRow(t, out var zone)) continue;
                var floor = DepartureMap(t, location.Position3D);
                rows.Add(new(npc.Id, name, t, territories.GetValueOrDefault(t)?.PlaceName ?? $"T{t}",
                    floor != 0 ? floor : zone.Map.RowId, location.Position3D, links));
            }
        }
        return rows.OrderBy(r => r.Name).ThenBy(r => r.Id).ToLookup(r => r.Territory);
    }
}
