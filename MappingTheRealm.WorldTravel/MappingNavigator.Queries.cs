using System.Numerics;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Extensions;
using MappingTheRealm.WorldTravel.GameInterop;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal (uint TerritoryId, Vector3 Position, uint[] Owners)[] GetInnkeepers() =>
        GetWarps().Values.Where(warp => warp.DestinationInn)
            .SelectMany(warp => warp.Instances.GroupBy(instance => instance.Location.TerritoryId))
            .Select(group => (group.Key, group.First().Location.Position3D, group.Select(i => i.OwnerId).Distinct().ToArray()))
            .ToArray();

    internal static (uint TerritoryId, uint OfficerId) GetPersonnelOfficer(uint company) => company switch
    {
        1 => (128, 1002388),
        2 => (132, 1002394),
        3 => (130, 1002391),
        _ => throw new InvalidOperationException("You must join a Grand Company first.")
    };

    internal IEnumerable<(Warp Warp, WarpInstance Instance, uint[] Quests)> GetPermanentPassages()
    {
        foreach (var warp in GetWarps().Values)
        {
            if (IsScriptedQuestWarp(warp.Id)) continue;
            var required = warp.RequiredQuests.Where(id => id != 0).Distinct().ToArray();
            if (required.Length == 0) continue;
            var permanent = required.Where(IsPermanentQuest).ToArray();
            if (permanent.Length == 0 || (warp.CompleteParam == 1 && permanent.Length != required.Length)) continue;
            foreach (var instance in warp.Instances)
                if (instance.FestivalId == 0 && instance.FestivalPhase == 0)
                    yield return (warp, instance, permanent);
        }

        bool IsPermanentQuest(uint id) => _questSheet != null && _questSheet.TryGetRow(id, out var quest) &&
            quest.Festival.RowId == 0 && quest.FestivalBegin == 0 && quest.FestivalEnd == 0;
    }

    internal (uint TerritoryId, Vector3 Position, uint BaseId)? GetAetheryteLocation(uint id) =>
        GetAetherytes().TryGetValue(id, out var aetheryte)
            ? (aetheryte.Location.TerritoryId, aetheryte.Location.Position3D, aetheryte.Id)
            : null;

    internal (uint TerritoryId, Vector3 Position)? GetAetheryteApproach(uint id) =>
        GetAetherytes().TryGetValue(id, out var aetheryte) &&
        aetheryte is { IsAetheryte: true, PopRange.Location: { } approach } &&
        approach.TerritoryId == aetheryte.Location.TerritoryId
            ? (approach.TerritoryId, approach.Position3D)
            : null;

    internal uint? FindClosestAetheryte(uint territoryId, Vector3 position) =>
        GetMainAetherytes().Values
            .Where(aetheryte => aetheryte.Location.TerritoryId == territoryId)
            .OrderBy(aetheryte => Vector3.Distance(aetheryte.Location.Position3D, position))
            .FirstOrDefault()?.Id;

    internal IReadOnlyList<Location> GetEnpcLocations(uint id) =>
        GetENpcs().TryGetValue(id, out var npc) ? npc.Location : [];

    internal IReadOnlyList<Location> GetEobjLocations(uint id) =>
        GetEObjs().TryGetValue(id, out var obj) ? obj.Location : [];

    internal (uint BaseId, string Name, uint TerritoryId, Vector3 Position, Vector3 ApproachPosition)[] GetMenderPlacements() =>
        GetMenders().Values.SelectMany(npc => npc.Location.Select(location =>
            (npc.Id, npc.Name, location.TerritoryId, location.Position3D,
                location.Position3D.GetPositionInFront(location.Rotation, 2.5f, variance: 0f)))).ToArray();

    internal IEnumerable<(int Category, uint Id, string Name, uint TerritoryId, Vector3 Position, int ShopMask)> GetTravelPlaces()
    {
        var shopMasks = BuildTravelShopMasks(GetENpcs().Keys);
        foreach (var npc in GetMenders().Values)
            foreach (var location in npc.Location)
                if (!IsRestrictedTerritory(location.TerritoryId))
                    yield return (0, npc.Id, npc.Name, location.TerritoryId, location.Position3D, 0);
        foreach (var npc in GetENpcs().Values)
            foreach (var location in npc.Location)
                yield return (1, npc.Id, npc.Name, location.TerritoryId, location.Position3D, shopMasks.GetValueOrDefault(npc.Id));
        foreach (var bell in GetEObjs().Values.Where(obj => IsSummoningBell(obj.Id)))
            foreach (var location in bell.Location)
                yield return (2, bell.Id, bell.Name ?? string.Empty, location.TerritoryId, location.Position3D, 0);
    }

    internal IEnumerable<(int NodeId, Vector3 Position, uint Flags)> GetReachabilityProbes(uint territoryId)
    {
        foreach (var (nodeId, node, type) in Graph.GetNodesInTerritory(territoryId))
        {
            uint flags = 0;
            if (type != NodeType.PopRange &&
                (type != NodeType.Warp || !GetWarps().TryGetValue(node.MetadataId, out var warp) || warp.WarpLogicRowId != 2))
                flags |= 1;
            if (PathfindGraph.CanWalkFrom(type))
                flags |= 2;
            if (flags == 0) continue;
            if (Graph.IsAethernetArrival(nodeId))
                flags |= 32;
            if (type is NodeType.OccultAethernet or NodeType.FirmamentAethernet or NodeType.BozjaAethernet or NodeType.EurekaAethernet)
                flags |= 4;
            if (type == NodeType.ExitRange && GetExitRanges().TryGetValue(node.MetadataId, out var exit) &&
                exit.ToTerritory != territoryId)
                flags |= 8;

            foreach (var position in WalkReachabilityData.GetSnapCandidates(node, this))
                yield return (nodeId, position, (flags & 8) != 0 && position == node.Position ? flags | 16u : flags);
        }
    }

    internal bool NeedsLiveReachability(uint territoryId, RuntimeQueryContext? snapshot = null)
    {
        if (!MappingConfig.UseConnectionCheck)
            return false;
        try
        {
            GlobalState.Begin(snapshot ?? CaptureRuntime(territoryId, default));
            return !MappingConfig.UseMount || !CanFly(territoryId, fromCurrentPosition: true);
        }
        catch
        {
            return true;
        }
        finally { GlobalState.End(); }
    }

    internal string GetRouteRuntimeDiagnostics(uint territoryId, ulong excluded)
    {
        try
        {
            var runtime = new RuntimeQueryContext { CurrentTerritory = territoryId, ExcludedWarp = excluded };
            ClientStructsRuntime.PopulateRuntimeState(this, runtime);
            GlobalState.Begin(runtime);
            return FormatRouteRuntime(runtime);
        }
        catch { return "Route state unavailable"; }
        finally { GlobalState.End(); }
    }

    internal string GetWksRuntimeDiagnostics(uint territoryId)
    {
        var entries = GetWksAetherytes().Values.Where(aetheryte => aetheryte.TerritoryId == territoryId)
            .SelectMany(aetheryte => aetheryte.Instances).ToArray();
        if (entries.Length == 0)
            return string.Empty;

        try
        {
            var runtime = CaptureRuntime(territoryId, default);
            GlobalState.Begin(runtime);
            var objects = string.Join(",", entries.Select(instance =>
                $"{instance.BaseId}[minGrade={instance.RequiredDevGrade},untilGrade={instance.ReplacementDevGrade},available={instance.IsAvailable(territoryId)}]"));
            return $"state={runtime.HasWksFunctionState},managerTerritory={runtime.WksFunctionTerritoryId},devGrade={runtime.WksDevGrade},attunements=0x{runtime.WksAethernetAttunements:X8},objects={objects}";
        }
        catch (Exception exception) { return $"error={exception.Message}"; }
        finally { GlobalState.End(); }
    }
}
