using System.Globalization;
using MappingTheRealm.WorldTravel.Providers;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator
{
    internal string FormatRouteRuntime(RuntimeQueryContext state)
    {
        var territoryId = state.CurrentTerritory;
        bool IsLocal(uint id) => TerritoryAccess.AreEquivalent(territoryId, id);
        var territory = Territories.GetValueOrDefault(territoryId);
        var flags = territory?.AetherCurrentCompFlgSetRowId ?? 0;
        var quests = new HashSet<uint>();
        if (flags != 0 && territory?.ExVersionRowId == 0)
            quests.Add(66060);
        var flightUnlocked = flags != 0 && (territory?.ExVersionRowId == 0
            ? state.CompletedQuestIds.Contains(66060)
            : state.CompletedAetherCurrentZoneIds.Contains(flags));
        var teleport = !MappingConfig.UseAetherytes ? "disabled in route settings"
            : !state.TeleportUnlocked ? "locked" : state.TeleportBlocked ? "blocked by the game" : "available";

        var crystals = Aetherytes.Values.Where(a => IsLocal(a.Location.TerritoryId)).OrderBy(a => a.Id).Select(a =>
        {
            quests.Add(a.RequiredQuest);
            var attunement = a.IsHousingAethernet ? "housing" : a.IsAttuned ? "attuned" : "unattuned";
            if (!a.IsAetheryte)
                return $"{a.Id}:shard/{attunement}";
            var destination = MappingConfig.ExcludedAetheryteIds.Contains(a.Id) ? "excluded"
                : !a.TryGetGilCost(out var fare) ? "absent from cached Teleport list"
                : fare > (ulong)System.Math.Max(0L, state.Gil - System.Math.Max(0, MappingConfig.MinimumGilReserve))
                    ? "fare exceeds budget" : $"fare={fare}";
            return $"{a.Id}:crystal/{attunement}/{destination}";
        });
        var wks = WksAetherytes.Values.Where(a => IsLocal(a.TerritoryId)).OrderBy(a => a.Id).Select(a =>
            $"{a.Id}:attuned={a.IsAttuned()}/objects=" +
            string.Join("/", a.Instances.OrderBy(i => i.BaseId).Select(i =>
                $"{i.BaseId}={i.IsAvailable(a.TerritoryId)}")));
        var occult = OccultAethernetShards.Where(a => IsLocal(a.Node.TerritoryId)).OrderBy(a => a.UnlockIndex)
            .ThenBy(a => a.Node.MetadataId).Select(a => $"{a.Node.MetadataId}:attuned={a.IsAttuned(state)}");
        var bozja = BozjaAethernetShards.Where(a => IsLocal(a.Node.TerritoryId)).OrderBy(a => a.UnlockIndex)
            .ThenBy(a => a.Node.MetadataId).Select(a => $"{a.Node.MetadataId}:attuned={a.IsAttuned(state)}");
        var eureka = EurekaAethernetShards.Where(a => IsLocal(a.Node.TerritoryId)).OrderBy(a => a.UnlockIndex)
            .ThenBy(a => a.Node.MetadataId).Select(a => $"{a.Node.MetadataId}:attuned={a.IsAttuned(state)}");
        var porters = ChocoboPorters.Values.Where(p => p.Location.Any(l => IsLocal(l.TerritoryId)))
            .OrderBy(p => p.StandId).Select(p => $"{p.StandId}:unlocked={p.IsUnlocked}");

        var warps = Warps.Values.OrderBy(w => w.Id)
            .SelectMany(w => w.Instances.Where(i => IsLocal(i.Location.TerritoryId)).OrderBy(i => i.OwnerId), (w, i) => (w, i))
            .Select(entry =>
            {
                var (warp, instance) = entry;
                quests.UnionWith(warp.QuestSlots);
                if (IsScriptedQuestWarp(warp.Id))
                    quests.Add(ScriptedQuestId(warp.Id));
                var reason = !MappingConfig.UseWarps ? "disabled in route settings"
                    : warp.WarpLogicRowId == 2 ? "excluded by warp data"
                    : warp.PopRange?.Location is null ? "no mapped arrival"
                    : state.ExcludedWarp == ((ulong)warp.Id << 32 | instance.OwnerId) ? "excluded for replan"
                    : !instance.IsShown ? "hidden at this point of the story"
                    : !instance.IsAvailable(warp.Id) ? "inactive festival phase"
                    : state.PlayerLevel < warp.MinLevelRequirement ? "level requirement"
                    : warp.IsBlocked ? $"closed during quest {warp.BlockingQuest}"
                    : !warp.IsUnlocked ? "unlock condition" : "conditions met";
                var visible = $"/targetableInObjectTable={state.VisibleWarpOwnerIds.Contains(instance.OwnerId)}";
                return $"{warp.Id}/{instance.OwnerId}->T{warp.PopRange?.Location?.TerritoryId ?? 0}:{reason}{visible}";
            });
        var portals = PortalObjs.Values.Where(p => p.Location.Any(l => IsLocal(l.TerritoryId))).OrderBy(p => p.Id)
            .Select(p =>
            {
                quests.Add(p.QuestId);
                var required = GetPortalQuestSequences(p.QuestId, p.Id).Order().ToArray();
                var active = state.ActiveQuestSequences.TryGetValue(p.QuestId, out var seq) && required.Contains(seq);
                var destinations = p.DestLocations.Select(l => l.TerritoryId).Distinct().Order()
                    .Select(id => $"{id}={CanUseInferredPortal(id, p.QuestId)}");
                return $"{p.Id}:quest={p.QuestId}/requiredSeq={string.Join("/", required)}/active={active}/destinations={string.Join("/", destinations)}";
            });
        var exits = territory?.ExitRanges.Values.OrderBy(e => e.Id).Select(e =>
        {
            var arrival = e.PopRange;
            var reason = arrival?.Location is null ? "no mapped arrival"
                : state.ExcludedWarp == ((ulong)arrival.Id << 32) ? "excluded for replan"
                : !e.AvailabilityCheck() ? "unlock condition" : "conditions met";
            return $"{e.Id}->T{e.ToTerritory}:{reason}";
        }) ?? [];

        return $"mountUnlocked={state.MountUnlocked},zoneMountable={territory?.Mountable}," +
            $"mapBlocksMount={state.NoMountTerritoryId == territoryId},mountEligible={CanMount(territoryId, true)}," +
            $"flightUnlocked={flightUnlocked},currentFlagSet={flags},mapBlocksFlight={state.NoFlightTerritoryId == territoryId}," +
            $"flightEligible={MappingConfig.UseMount && CanFly(territoryId, true)},mounted={state.IsMounted}," +
            $"flying={state.IsFlying},canSprint={state.CanSprint},sprinting={state.IsSprinting}; " +
            $"teleport={teleport},teleportUnlocked={state.TeleportUnlocked},teleportBlocked={state.TeleportBlocked}; " +
            $"crystals=[{string.Join(",", crystals)}]; " +
            $"cosmicGrade={state.WksDevGrade},cosmicStateTerritory={state.WksFunctionTerritoryId}," +
            $"cosmicShards=[{string.Join(",", wks)}],occultStateLoaded={state.OccultAethernetAttunements.HasValue}," +
            $"occultShards=[{string.Join(",", occult)}]; porters=[{string.Join(",", porters)}]; " +
            $"bozjaStateLoaded=[{state.BozjaAethernetAttunements.HasValue}],bozjaShards=[{string.Join(",", bozja)}]; " +
            $"eurekaStateLoaded=[{state.EurekaAethernetAttunements.HasValue}],eurekaShards=[{string.Join(",", eureka)}]; " +
            $"excludedTransition={state.ExcludedWarp:X}; warps=[{string.Join(",", warps)}]; " +
            $"portals=[{string.Join(",", portals)}]; exits=[{string.Join(",", exits)}]; " +
            $"quests=[{string.Join(",", quests.Where(id => id != 0).Order().Select(id =>
                $"{id}:{(state.CompletedQuestIds.Contains(id) ? "complete" : state.ActiveQuestSequences.TryGetValue(id, out var seq) ? $"seq={seq}" : "inactive")}"))}]";
    }

    internal TravelDataTable GetTravelData(int kind)
    {
        static TravelDataTable Table<T>(string[] columns, IEnumerable<T> rows, Func<T, object?[]> cells) =>
            new(columns, rows.Select(cells).ToArray());

        return kind switch
        {
            0 => Table(["ID", "Name", "Internal name", "Mountable"], GetTerritories().Values,
                t => [t.Id, t.PlaceName, t.Name, t.Mountable]),
            1 => Table(["ID", "Name", "Territory", "Group", "X", "Y", "Z"], GetAetherytes().Values,
                a => [a.Id, a.Name, a.Location.TerritoryId, a.AethernetGroup, a.Location.X, a.Location.Y, a.Location.Z]),
            2 => Table(["ID", "Name", "Territory", "Index", "Objects"], GetWksAetherytes().Values,
                a => [a.Id, a.Name, a.TerritoryId, a.TeleportIndex, a.Instances.Count]),
            3 => Table(["ID", "Name", "Entrances", "Gil"], GetWarps().Values,
                w => [w.Id, w.Name, w.Instances.Count, w.GilCost]),
            4 => Table(["ID", "Destination", "X", "Y", "Z", "Scale X", "Scale Y", "Scale Z"], GetExitRanges().Values,
                e => [e.Id, e.ToTerritory, e.Position.X, e.Position.Y, e.Position.Z, e.Scale.X, e.Scale.Y, e.Scale.Z]),
            5 => Table(["ID", "Territory", "X", "Y", "Z"], GetPopRanges().Values,
                p => [p.Id, p.Location?.TerritoryId, p.Location?.X, p.Location?.Y, p.Location?.Z]),
            6 => Table(["ID", "Name", "Locations", "Warps"], GetWarpNpcs().Values,
                n => [n.Id, n.Name, n.Location.Count, n.Warps.Count]),
            7 => Table(["ID", "Name", "Warps", "Territory", "X", "Y", "Z"], GetWarpObjs().Values,
                o => [o.Id, o.Name, o.Warps.Count, o.Location?.TerritoryId, o.Location?.X, o.Location?.Y, o.Location?.Z]),
            8 => Table(["ID", "Name", "NPC type", "Locations"], GetENpcs().Values,
                n => [n.Id, n.Name, n.NpcType.ToString(), n.Location.Count]),
            9 => Table(["ID", "Name", "Locations"], GetMenders().Values,
                n => [n.Id, n.Name, n.Location.Count]),
            10 => Table(["ID", "Name", "Entrances", "Destinations"], GetPortalObjs().Values,
                p => [p.Id, p.Name, p.Location.Count, p.DestLocations.Count]),
            11 => Table(["ID", "Name", "Stand ID", "Routes"], GetChocoboPorters().Values,
                p => [p.Id, p.Name, p.StandId, p.Routes.Count]),
            12 => Table(["Source", "NPC name", "Destination", "Stages"], GetDetectedMutexGroups(),
                g => [g.SourceTerritory, g.NpcName, g.DestTerritory, g.Stages.Count]),
            13 => Table(["Territory", "Type", "X", "Y", "Z"],
                MovementProviders.OfType<WalkProvider>().First().WorldAnchors.SelectMany(pair => pair.Value, (pair, node) => (pair.Key, node)),
                a => [a.Key, a.node.Type.ToString(), a.node.Position.X, a.node.Position.Y, a.node.Position.Z]),
            14 => Table(["ID", "Name", "Owner type", "Owner ID", "Territory", "X", "Y", "Z"],
                GetWarps().Values.SelectMany(w => w.Instances, (warp, instance) => (warp, instance)),
                w => [w.warp.Id, w.warp.Name, w.instance.OwnerType, w.instance.OwnerId, w.instance.Location.TerritoryId,
                    w.instance.Location.X, w.instance.Location.Y, w.instance.Location.Z]),
            15 => Table(["ID", "NPC name", "Quest ID", "Territory", "Distance (m)", "Speed (m/s)", "Estimated",
                    "Start X", "Start Y", "Start Z", "End X", "End Y", "End Z"],
                MovementProviders.OfType<EventPathMoveProvider>().SelectMany(p => p.Routes),
                r => [r.Id, GetENpcs()[r.NpcId].Name, r.RequiredQuestId, r.Source.TerritoryId, r.RideDistance, r.Speed,
                    r.EstimatedDistance, r.Source.Position.X, r.Source.Position.Y, r.Source.Position.Z,
                    r.Destination.Position.X, r.Destination.Position.Y, r.Destination.Position.Z]),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }
}

internal sealed record TravelDataTable(string[] Columns, object?[][] Rows)
{
    internal string Text(int column, object? value) => value switch
    {
        null => string.Empty,
        bool flag => flag ? "Yes" : "No",
        float number => number.ToString("0.###", CultureInfo.InvariantCulture),
        _ when Columns[column] is "Territory" or "Source" or "Destination" => $"T{value}",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty,
    };

    internal object?[][] SelectRows(string search, string[] filters, int sort, bool descending)
    {
        bool Matches(object?[] row)
        {
            bool found = search.Length == 0;
            for (int i = 0; i < row.Length; i++)
            {
                if (found && filters[i].Length == 0) continue;
                var text = Text(i, row[i]);
                if (!text.Contains(filters[i], StringComparison.OrdinalIgnoreCase)) return false;
                found |= text.Contains(search, StringComparison.OrdinalIgnoreCase);
            }
            return found;
        }

        var rows = Rows.Where(Matches);
        return (descending ? rows.OrderByDescending(row => row[sort]) : rows.OrderBy(row => row[sort])).ToArray();
    }
}
