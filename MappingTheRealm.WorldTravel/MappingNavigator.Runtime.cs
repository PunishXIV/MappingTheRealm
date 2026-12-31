using System.Numerics;
using LgbFile = MappingTheRealm.WorldTravel.GameData.NavigationLgbFile;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;
using MappingTheRealm.WorldTravel.Runtime;
using Aetheryte = MappingTheRealm.WorldTravel.Models.Aetheryte;
using Warp = MappingTheRealm.WorldTravel.Models.Warp;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal bool CanFly(uint territoryId, bool fromCurrentPosition = false)
    {
        if (!MappingConfig.UseFlight || !Territories.TryGetValue(territoryId, out var territory)) return false;
        if (!territory.Mountable) return false;

        var ctx = GlobalState.Current;
        if (ctx is not { MountUnlocked: true } ||
            (fromCurrentPosition && (ctx.NoMountTerritoryId == territoryId || ctx.NoFlightTerritoryId == territoryId)))
            return false;

        var flgSetId = territory.AetherCurrentCompFlgSetRowId;
        if (flgSetId == 0) return false;

        if (territory.ExVersionRowId == 0)
            return ctx.CompletedQuestIds.Contains(66060u);

        return ctx.CompletedAetherCurrentZoneIds.Contains(flgSetId);
    }

    internal bool CanMount(uint territoryId, bool fromCurrentPosition = false) =>
        MappingConfig.UseMount &&
        Territories.TryGetValue(territoryId, out var territory) &&
        territory.Mountable &&
        GlobalState.Current is { MountUnlocked: true } runtime &&
        (!fromCurrentPosition || runtime.NoMountTerritoryId != territoryId);

    internal bool IsRestrictedTerritory(uint territoryId) => _restrictedTerritories.Contains(territoryId);

    internal bool CanEnterTerritory(uint from, uint to, uint goal, TravelMode mode) =>
        from == to || !MappingConfig.StayInZone &&
        (!IsRestrictedTerritory(to) || to == goal && mode is TravelMode.Warp or TravelMode.Portal);

    internal bool CanUseInferredPortal(uint to, uint questId) =>
        questId != 0 && _territorySheet.TryGetRow(to, out var territory) &&
        territory.QuestBattle.ValueNullable?.Quest.RowId == questId;

    internal byte[] GetPortalQuestSequences(uint questId, uint portalId)
    {
        if (_questSheet is null || !_questSheet.TryGetRow(questId, out var quest))
            return [];

        return quest.QuestListenerParams
            .Where(listener => listener.Listener == portalId && listener.VisibleBool)
            .Select(listener => listener.ActorSpawnSeq)
            .Distinct()
            .ToArray();
    }

    internal void PrecomputeHops(uint goalTerritoryId)
    {
        CurrentHopsToGoal.Clear();
        var queue = new Queue<uint>();
        foreach (var territoryId in Territories.Keys.Where(id => TerritoryAccess.AreEquivalent(id, goalTerritoryId)))
        {
            CurrentHopsToGoal[territoryId] = 0;
            queue.Enqueue(territoryId);
        }

        while (queue.Count > 0)
        {
            uint current = queue.Dequeue();
            int hops = CurrentHopsToGoal[current];

            if (Territories.TryGetValue(current, out Territory? territory))
                foreach (Territory.ExitRange exit in territory.ExitRanges.Values)
                    if (exit.PopRange?.Location is { } exitDestination)
                        Enqueue(exitDestination.TerritoryId);

            foreach (Warp warp in Warps.Values)
            {
                if (warp.Instances.Count == 0 || warp.PopRange?.Location is not { } arrival)
                    continue;
                if (warp.Instances[0].Location.TerritoryId == current)
                    Enqueue(arrival.TerritoryId);
                if (arrival.TerritoryId == current && warp.WarpLogicRowId != 2)
                    foreach (var instance in warp.Instances)
                        Enqueue(instance.Location.TerritoryId);
            }

            foreach (PortalOBJ portal in PortalObjs.Values)
            {
                foreach (Location srcLoc in portal.Location)
                    if (srcLoc.TerritoryId == current)
                        foreach (Location destLoc in portal.DestLocations)
                            Enqueue(destLoc.TerritoryId);
                foreach (Location destLoc in portal.DestLocations)
                    if (destLoc.TerritoryId == current)
                        foreach (Location srcLoc in portal.Location)
                            Enqueue(srcLoc.TerritoryId);
            }

            foreach (var route in MovementProviders.OfType<MoonTravelProvider>().SelectMany(provider => provider.Routes))
                if (route.Destination.TerritoryId == current)
                    Enqueue(route.Source.TerritoryId);

            foreach (var route in MovementProviders.OfType<EventPathMoveProvider>().SelectMany(provider => provider.Routes))
                if (route.Destination.TerritoryId == current)
                    Enqueue(route.Source.TerritoryId);

            void Enqueue(uint tid)
            {
                if (!CurrentHopsToGoal.ContainsKey(tid))
                {
                    CurrentHopsToGoal[tid] = hops + 1;
                    queue.Enqueue(tid);
                }
            }
        }
    }

    private void DetectAndApplyMutexWarpGroups()
    {
        _detectedMutexGroups.Clear();

        var candidates = new List<MutexWarpStage>();

        foreach (WarpNPC npc in WarpNpcs.Values)
        {
            uint sourceTerritory = npc.Location.Count > 0 ? npc.Location[0].TerritoryId : 0;
            if (sourceTerritory == 0) continue;

            foreach (Warp warp in npc.Warps)
            {
                if (warp.PopRange?.Location == null) continue;

                uint stageQuest = 0;
                foreach (uint q in warp.RequiredQuests)
                    if (q != 0 && q > stageQuest) stageQuest = q;

                if (stageQuest == 0) continue;

                candidates.Add(new MutexWarpStage(
                    Npc: npc,
                    Warp: warp,
                    SourceTerritory: sourceTerritory,
                    DestTerritory: warp.PopRange.Location.TerritoryId,
                    StageQuest: stageQuest));
            }
        }

        var grouped = new Dictionary<(uint Src, string Name, uint Dst), List<MutexWarpStage>>();

        foreach (MutexWarpStage stage in candidates)
        {
            var key = (stage.SourceTerritory, stage.Npc.Name, stage.DestTerritory);
            if (!grouped.TryGetValue(key, out List<MutexWarpStage>? list))
            {
                list = new List<MutexWarpStage>();
                grouped[key] = list;
            }
            list.Add(stage);
        }

        foreach (var kvp in grouped)
        {
            List<MutexWarpStage> stages = kvp.Value;
            if (stages.Count <= 1) continue;

            var deduped = stages
                         .GroupBy(s => s.StageQuest)
                         .Select(g => g.First())
                         .ToList();

            if (deduped.Count <= 1) continue;

            bool allQuestsDistinct = deduped.Select(s => s.StageQuest).Distinct().Count() == deduped.Count;
            if (!allQuestsDistinct) continue;

            deduped.Sort((a, b) => a.StageQuest.CompareTo(b.StageQuest));

            MutexWarpGroup group = new(
                NpcName: kvp.Key.Name,
                SourceTerritory: kvp.Key.Src,
                DestTerritory: kvp.Key.Dst,
                Stages: deduped);

            _detectedMutexGroups.Add(group);

            Console.Error.WriteLine(
                $"[MappingNavigator] MutexWarpGroup: '{group.NpcName}' " +
                $"Territory {group.SourceTerritory} -> {group.DestTerritory} | " +
                $"Stages: {string.Join(", ", deduped.Select(s => $"Warp={s.Warp.Id} Quest={s.StageQuest}"))}");

            for (int i = 0; i < deduped.Count; i++)
            {
                int capturedIndex = i;
                List<MutexWarpStage> allStagesForThisQuest = stages
                    .Where(s => s.StageQuest == deduped[capturedIndex].StageQuest)
                    .ToList();

                foreach (MutexWarpStage stageVariant in allStagesForThisQuest)
                {
                    Warp capturedWarp = stageVariant.Warp;
                    capturedWarp.AvailabilityCheck = () =>
                    {
                        var ctx = GlobalState.Current;
                        if (ctx == null) return true;
                        if (!ctx.CompletedQuestIds.Contains(deduped[capturedIndex].StageQuest))
                            return false;
                        for (int later = capturedIndex + 1; later < deduped.Count; later++)
                            if (ctx.CompletedQuestIds.Contains(deduped[later].StageQuest))
                                return false;
                        return true;
                    };
                }
            }
        }

        Console.Error.WriteLine($"[MappingNavigator] MutexWarpGroup scan complete — {_detectedMutexGroups.Count} groups detected.");
    }

    internal void BuildMendersCache()
    {
        Menders = ENpcs.Where(x =>
        {
            if (!_enpcBaseSheet.TryGetRow(x.Key, out ENpcBase row)) return false;
            return row.ENpcData.Any(data => data.RowId == 720915);
        }).ToDictionary(x => x.Key, x => x.Value);
    }

    private LgbFile? GetLgbFileFromBg(string bg, string fileName)
    {
        if (!TryGetLgbPath(bg, fileName, out var path)) return null;
        if (_lgbFiles.TryGetValue(path, out var cached)) return cached;
        try
        {
            return _lgbFiles[path] = _gameData.GetFile<LgbFile>(path);
        }
        catch
        {
            return _lgbFiles[path] = null;
        }
    }

    private static bool TryGetLgbPath(string bg, string fileName, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrEmpty(bg)) return false;
        var marker = bg.IndexOf("/level/", StringComparison.Ordinal);
        if (marker < 0) return false;
        path = "bg/" + bg[..(marker + 1)] + $"level/{fileName}.lgb";
        return true;
    }

    private static float GetInGameRotation(float rotationX, float rotationY, float rotationZ)
    {
        bool isFlipped = MathF.Abs(MathF.Abs(rotationX) - MathF.PI) < 0.001f
                      && MathF.Abs(MathF.Abs(rotationZ) - MathF.PI) < 0.001f;
        if (!isFlipped) return rotationY;
        return rotationY >= 0
            ? MathF.PI - rotationY
            : -MathF.PI - rotationY;
    }

    internal Dictionary<uint, Territory> GetTerritories() => Territories;
    internal Dictionary<uint, Aetheryte> GetAetherytes() => Aetherytes;
    internal Dictionary<uint, Aetheryte> GetMainAetherytes() => Aetherytes.Where(x => x.Value.IsAetheryte).ToDictionary();
    internal Dictionary<uint, Aetheryte> GetAethernet() => Aetherytes.Where(x => x.Value.AethernetGroup != 0).ToDictionary();
    internal Dictionary<uint, WksAetheryte> GetWksAetherytes() => WksAetherytes;

    internal string? AethernetDestination(uint territory, string metadata)
    {
        var fields = metadata.AsSpan();
        int first = fields.IndexOf(':'), last = fields.LastIndexOf(':');
        if (first < 0 || last <= first || !uint.TryParse(fields[(first + 1)..last], out var id)) return null;
        var name = fields[(last + 1)..] switch
        {
            "aetheryte" or "aethernet" => Aetherytes.GetValueOrDefault(id)?.Name,
            "housing" => Aetherytes.Values.FirstOrDefault(a => a.IsHousingAethernet &&
                a.Location.TerritoryId == territory && a.SubIndex == id)?.Name,
            "wks" => WksAetherytes.Values.FirstOrDefault(a => a.TerritoryId == territory && a.TeleportIndex == id)?.Name,
            "firmament" or "occult" or "bozja" or "eureka" => _gameData.GetExcelSheet<PlaceName>()?.GetRowOrDefault(id)?.Name.ExtractText(),
            _ => null
        };
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }
    internal Dictionary<uint, Warp> GetWarps() => Warps;
    internal Dictionary<uint, Territory.ExitRange> GetExitRanges() => ExitRanges;
    internal Dictionary<uint, PopRange> GetPopRanges() => PopRanges;
    internal Dictionary<uint, WarpNPC> GetWarpNpcs() => WarpNpcs;
    internal Dictionary<uint, WarpOBJ> GetWarpObjs() => WarpObjs;
    internal Dictionary<uint, ENPC> GetENpcs() => ENpcs;
    internal Dictionary<uint, EOBJ> GetEObjs() => EObjs;
    internal Dictionary<uint, ENPC> GetMenders() => Menders;
    internal Dictionary<uint, PortalOBJ> GetPortalObjs() => PortalObjs;
    internal Dictionary<uint, ChocoboPorter> GetChocoboPorters() => ChocoboPorters;
    internal List<MutexWarpGroup> GetDetectedMutexGroups() => _detectedMutexGroups;
    internal IEnumerable<uint> GetAetherCurrentFlagSetIds() => Territories.Values
        .Select(territory => territory.AetherCurrentCompFlgSetRowId)
        .Where(id => id != 0)
        .Distinct();

    internal IEnumerable<uint> GetReferencedQuestIds()
    {
        yield return 66060u;
        foreach (var questId in _storyQuests)
            yield return questId;

        foreach (var aetheryte in Aetherytes.Values)
            if (aetheryte.TargetOnly && aetheryte.RequiredQuest != 0)
                yield return aetheryte.RequiredQuest;

        foreach (var warp in Warps.Values)
        {
            if (IsScriptedQuestWarp(warp.Id))
                yield return ScriptedQuestId(warp.Id);

            foreach (var questId in warp.QuestSlots)
                if (questId != 0)
                    yield return questId;
        }

        foreach (var group in _detectedMutexGroups)
            foreach (var stage in group.Stages)
                if (stage.StageQuest != 0)
                    yield return stage.StageQuest;

        foreach (var portal in PortalObjs.Values)
            if (portal.QuestId != 0)
                yield return portal.QuestId;

        foreach (var route in MovementProviders.OfType<EventPathMoveProvider>().SelectMany(provider => provider.Routes))
            if (route.RequiredQuestId != 0)
                yield return route.RequiredQuestId;
    }

    internal static class TravelCostModel
    {
        public static readonly float WalkSpeed = 6.0f;
        public static readonly float SprintSpeed = 7.8f;
        public static readonly float MountGroundSpeed0 = 9.0f;
        public static readonly float MountGroundSpeed1 = 12.0f;
        public static readonly float MountGroundSpeed2 = 15.0f;
        public static readonly float FlySpeed = 20.0f;
        public static readonly float MountTransitionCost = 2.0f;
        public static readonly float TeleportFixedCost = 11.0f;
        public static readonly float ReturnFixedCost = 9.0f;
        public static readonly float AethernetFixedCost = 3.0f;
        public static readonly float WarpNpcFixedCost = 6.0f;
        public static readonly float LocalWarpFixedCost = 7.0f;
        public static readonly float ZoneTransitionFixedCost = 6.0f;
        public static readonly float SameTerritoryDetourPenalty = 180.0f;

        public static float FlightTravelCost(float distance, bool isInitialEdge) =>
            (isInitialEdge && GlobalState.Current?.IsFlying == true ? 0f : MountTransitionCost) + distance / FlySpeed;

        public static float WalkCost(float distance) => distance / WalkSpeed;

        internal static bool WalkingBeatsTeleport(float distance)
            => distance >= 0f && WalkCost(distance) < TeleportFixedCost;

        internal const float SprintCooldown = 60;
        internal const float SprintDuration = 20;

        public static (float Cost, GroundMovementMode Mode) FootTravelCost(float distance, float sprintAge = float.PositiveInfinity)
        {
            var runtime = GlobalState.Current;
            var seconds = MathF.Max(0, SprintDuration - sprintAge);
            if (sprintAge >= SprintCooldown && (runtime?.IsSprinting == true ||
                runtime?.CanSprint == true && distance >= MappingConfig.MinRunDistance))
                seconds = SprintDuration;
            if (seconds == 0) return (distance / WalkSpeed, GroundMovementMode.Foot);

            var fast = MathF.Min(distance, seconds * SprintSpeed);
            return (fast / SprintSpeed + (distance - fast) / WalkSpeed, GroundMovementMode.Sprint);
        }

        internal static float MountSpeed(uint territoryId) =>
            MountSpeedAt(GlobalState.Current?.MountSpeedLevels.GetValueOrDefault(territoryId) ?? 0);

        internal static float MountSpeedAt(int level) =>
            level switch
            {
                1 => MountGroundSpeed1,
                2 => MountGroundSpeed2,
                _ => MountGroundSpeed0,
            };

        internal static (float Cost, GroundMovementMode Mode, bool RideAround) TransferTravelCost(
            TransferPaths paths, uint territory, bool initial, float sprintAge = float.PositiveInfinity)
        {
            var mounted = initial && GlobalState.Current?.IsMounted == true;
            var speed = MountSpeed(territory);
            const float dismountSeconds = 1f;
            var mount = mounted ? 0 : MountTransitionCost;
            var foot = FootTravelCost(paths.Length, sprintAge);
            var cost = foot.Cost + (mounted ? dismountSeconds : 0);
            var mode = foot.Mode;
            if (paths.Detour is null && paths.Approach > 0 && (mounted || paths.Approach >= MappingConfig.MinMountDistance))
            {
                var mixed = mount + paths.Approach / speed + dismountSeconds +
                    (paths.Length - paths.Approach) / WalkSpeed;
                if (mixed < cost)
                    (cost, mode) = (mixed, GroundMovementMode.GroundMount);
            }
            if (paths.Detour is { } detour && (mounted || detour >= MappingConfig.MinMountDistance) &&
                (mounted || mount + detour / speed <= cost))
                return (mount + detour / speed, GroundMovementMode.GroundMount, true);
            return (cost, mode, false);
        }

        public static (float Cost, GroundMovementMode Mode) GroundTravelCost(
            float distance,
            uint territoryId,
            bool canMount,
            bool canFly,
            bool isInitialEdge, float sprintAge = float.PositiveInfinity)
        {
            var footTravel = FootTravelCost(distance, sprintAge);
            var bestCost = footTravel.Cost;
            var bestMode = footTravel.Mode;
            var runtime = GlobalState.Current;
            if (!canMount)
                return (bestCost, bestMode);

            if (distance < MappingConfig.MinMountDistance && runtime?.IsMounted != true)
                return (bestCost, bestMode);

            var alreadyMounted = isInitialEdge && runtime?.IsMounted == true;
            var alreadyFlying = isInitialEdge && runtime?.IsFlying == true;
            var mountCost = alreadyMounted ? 0f : MountTransitionCost;
            var mountSpeed = MountSpeed(territoryId);
            var groundMountCost = mountCost + distance / mountSpeed;
            if (groundMountCost < bestCost)
            {
                bestCost = groundMountCost;
                bestMode = GroundMovementMode.GroundMount;
            }

            if (canFly)
            {
                var flightTransitionCost = alreadyFlying ? 0f : MountTransitionCost;
                var flightCost = flightTransitionCost + distance / FlySpeed;
                if (flightCost < bestCost)
                {
                    bestCost = flightCost;
                    bestMode = GroundMovementMode.Flight;
                }
            }
            return (bestCost, bestMode);
        }

        public static float Heuristic(TerritoryNode a, TerritoryNode b, Dictionary<uint, int> hopsToGoal)
        {
            if (a.TerritoryId == b.TerritoryId)
                return Vector3.Distance(a.Position, b.Position) / FlySpeed;

            var hops = hopsToGoal[a.TerritoryId];
            return hops * TeleportFixedCost;
        }
    }
}
