namespace MappingTheRealm.WorldTravel.Models;

internal record MutexWarpStage(WarpNPC Npc, Warp Warp, uint SourceTerritory, uint DestTerritory, uint StageQuest);
internal record MutexWarpGroup(string NpcName, uint SourceTerritory, uint DestTerritory, List<MutexWarpStage> Stages);
