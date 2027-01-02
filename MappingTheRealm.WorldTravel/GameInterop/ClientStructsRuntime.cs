using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Client.Game.WKS;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Common.Configuration;
using InteropGenerator.Runtime;
using MappingTheRealm.WorldTravel.Runtime;

namespace MappingTheRealm.WorldTravel.GameInterop;

internal static unsafe class ClientStructsRuntime
{
    private const uint AetheryteTicketItemId = 7569;
    private const uint AlwaysUseTicket = 1;
    private const uint AlwaysUseTicketAboveAllowance = 4;
    private const uint TeleportUnlockLink = 4;
    private const uint TeleportGeneralAction = 7;
    private const uint TeleportPermission = 142;
    private const uint ActionUnavailable = 579;
    private const uint TeleportUnavailable = 1672;
    private const int WksAethernetAttunementsOffset = 0xE7C;
    private static bool resolved;

    internal static bool TryResolve()
    {
        if (resolved)
            return true;

        try
        {
            var resolver = Resolver.GetInstance;
            resolved = resolver.Addresses.Count > 0 && resolver.Addresses.Any(address => address.Value != 0);
            return resolved;
        }
        catch
        {
            return false;
        }
    }

    internal static void PopulateRuntimeState(MappingNavigator navigator, RuntimeQueryContext context)
    {
        if (!TryResolve())
            return;

        var conditions = Conditions.Instance();
        if (conditions is null || conditions->BetweenAreas || conditions->BetweenAreas51 ||
            Control.GetLocalPlayer() is null)
            return;

        int aetheryteTickets = 0;
        try
        {
            var inventory = InventoryManager.Instance();
            if (inventory is not null)
            {
                context.Gil = inventory->GetGil();
                aetheryteTickets = inventory->GetInventoryItemCount(AetheryteTicketItemId);
            }
        }
        catch { }

        try
        {
            var quests = QuestManager.Instance();
            foreach (var questId in navigator.GetReferencedQuestIds().Distinct())
            {
                if (QuestManager.IsQuestComplete(questId))
                    context.CompletedQuestIds.Add(questId);
                if (quests is not null && quests->IsQuestAccepted(questId))
                {
                    context.AcceptedQuestIds.Add(questId);
                    context.ActiveQuestSequences[questId] = QuestManager.GetQuestSequence(questId);
                }
            }
        }
        catch { }

        try
        {
            var objects = GameObjectManager.Instance();
            if (objects is not null)
                foreach (ref readonly var pointer in objects->Objects.IndexSorted)
                {
                    var candidate = pointer.Value;
                    if (candidate is not null &&
                        (navigator.GetWarpNpcs().ContainsKey(candidate->BaseId) || navigator.GetWarpObjs().ContainsKey(candidate->BaseId)) &&
                        candidate->GetIsTargetable())
                        context.VisibleWarpOwnerIds.Add(candidate->BaseId);
                }
        }
        catch { }

        try
        {
            var uiState = UIState.Instance();
            if (uiState is not null)
            {
                PopulateAetheryteAttunements(navigator, context, ref *uiState);
                foreach (var porter in navigator.GetChocoboPorters().Values)
                    if (uiState->IsChocoboTaxiStandUnlocked(porter.StandId))
                        context.ChocoboPorterUnlockedStandIds.Add(porter.StandId);
            }
        }
        catch { }

        try
        {
            context.TeleportUnlocked = IsTeleportUnlocked();
            var game = GameMain.Instance();
            context.TeleportBlocked = context.TeleportUnlocked && game is not null &&
                game->CurrentTerritoryTypeId == context.CurrentTerritory && IsTeleportBlockedHere();
        }
        catch { }

        uint? ticketMode = null;
        uint? ticketGilAllowance = null;
        if (aetheryteTickets > 0)
        {
            try
            {
                var framework = Framework.Instance();
                if (framework is not null)
                {
                    ticketMode = ReadUIntConfig(framework, ConfigOption.TelepoTicketUseType, "TelepoTicketUseType"u8);
                    if (ticketMode == AlwaysUseTicketAboveAllowance)
                        ticketGilAllowance = ReadUIntConfig(framework, ConfigOption.TelepoTicketGilSetting, "TelepoTicketGilSetting"u8);
                }
            }
            catch { }
        }

        context.TeleportTickets = (aetheryteTickets, ticketMode, ticketGilAllowance);
        try
        {
            var telepo = context.TeleportUnlocked ? Telepo.Instance() : null;
            if (telepo is not null)
            {
                foreach (ref readonly var destination in telepo->TeleportList)
                {
                    context.AttunedAetheryteIds.Add(destination.AetheryteId);
                    context.AetheryteCosts[destination.AetheryteId] =
                        GetPlannedTeleportFare(destination.GilCost, aetheryteTickets, ticketMode, ticketGilAllowance);
                }
            }
        }
        catch { }

        try
        {
            var playerState = PlayerState.Instance();
            if (playerState is not null)
            {
                foreach (var flagSetId in navigator.GetAetherCurrentFlagSetIds())
                    if (playerState->IsAetherCurrentZoneComplete(flagSetId))
                        context.CompletedAetherCurrentZoneIds.Add(flagSetId);
            }
        }
        catch { }

        try
        {
            context.MountUnlocked = MountAccess.IsRidingUnlocked();
            var game = GameMain.Instance();
            if (game is not null && game->CurrentTerritoryTypeId != 0)
            {
                var (mountsDisabled, flightDisabled) = MountAccess.ReadMapRestrictions();
                if (mountsDisabled) context.NoMountTerritoryId = game->CurrentTerritoryTypeId;
                if (flightDisabled) context.NoFlightTerritoryId = game->CurrentTerritoryTypeId;
            }
        }
        catch { }

        try
        {
            var game = GameMain.Instance();
            if (game is not null && game->CurrentTerritoryTypeId == context.CurrentTerritory && context.CurrentTerritory != 0)
            {
                var festivals = new HashSet<(ushort, ushort)>();
                foreach (ref readonly var festival in game->ActiveFestivals)
                    if (festival.Id != 0)
                        festivals.Add((festival.Id, festival.Phase));
                context.ActiveFestivals = festivals;
            }
        }
        catch { }

        try
        {
            var player = PlayerState.Instance();
            if (player is not null)
            {
                var events = new HashSet<ushort>();
                foreach (var id in player->ActiveFestivalIds)
                    if (id != 0)
                        events.Add(id);
                if (events.Count != 0)
                    context.RunningEventIds = events;
            }
        }
        catch { }

        try
        {
            var wks = WKSManager.Instance();
            if (wks is not null && wks->IsLoaded)
            {
                context.WksDevGrade = wks->State.DevGrade;
                context.WksFunctionTerritoryId = wks->TerritoryId;
                context.WksAethernetAttunements = *(uint*)((byte*)&wks->State + WksAethernetAttunementsOffset);
                context.HasWksFunctionState = true;
            }
        }
        catch { }

        if (TerritoryAccess.IsOccultCrescentTerritory(context.CurrentTerritory))
        {
            try { context.OccultAethernetAttunements = ReadOccultAttunements(PublicContentOccultCrescent.GetInstance()); }
            catch { }
        }

        if (TerritoryAccess.IsBozjaTerritory(context.CurrentTerritory))
        {
            try
            {
                var state = (LocalBozjaState*)PublicContentBozja.GetState();
                context.BozjaAethernetAttunements = state == null ? null : state->UnlockedAethernetMask;
            }
            catch { }
        }

        if (TerritoryAccess.IsEurekaTerritory(context.CurrentTerritory))
        {
            try
            {
                var manager = LocalEurekaStoryProgressManager.Instance();
                context.EurekaAethernetAttunements = manager == null || manager->Data == null ? null : manager->Data->Flags;
            }
            catch { }
        }

        try
        {
            var player = Control.GetLocalPlayer();
            if (player is not null)
            {
                context.PlayerLevel = player->Level;
                context.IsMounted = player->IsMounted();
                context.IsFlying = player->MoveController.IsFlying();
                context.IsSprinting = player->HasStatus(50);
            }
        }
        catch { }

        try
        {
            var actions = ActionManager.Instance();
            context.CanSprint = actions is not null &&
                                actions->GetActionStatus(ActionType.GeneralAction, 4) == 0;
            if (navigator.GetReturn(context.CurrentTerritory) is { } home && actions is not null &&
                actions->GetActionStatus(ActionType.Action, home.ActionId) == 0)
                context.ReturnActionId = home.ActionId;
        }
        catch { }

        try
        {
            foreach (var territory in navigator.GetTerritories().Values)
                if (MountAccess.SpeedLevel(territory.MountSpeedFirstUnlockId, territory.MountSpeedSecondUnlockId) is > 0 and var level)
                    context.MountSpeedLevels[territory.Id] = level;
        }
        catch { }
    }

    internal static uint? ReadOccultAttunements(PublicContentOccultCrescent* director)
    {
        if (director == null || !director->StateLoaded)
            return null;

        var mask = director->State.UnlockedTeleportBitmask;
        return (uint)(mask[0] | (mask[1] << 8) | (mask[2] << 16));
    }

    internal static void PopulateAetheryteAttunements(
        MappingNavigator navigator, RuntimeQueryContext context, ref UIState uiState)
    {
        foreach (var aetheryteId in navigator.GetAetherytes().Keys)
            if (aetheryteId < uiState.UnlockedAetherytesBitArray.BitCount &&
                uiState.IsAetheryteUnlocked(aetheryteId))
                context.AttunedAetheryteIds.Add(aetheryteId);
    }

    public static int IsQuestComplete(uint questId)
    {
        try { return QuestManager.IsQuestComplete(questId) ? 1 : 0; }
        catch { return -1; }
    }

    public static int Teleport(uint aetheryteId, byte subIndex)
    {
        try
        {
            if (!IsTeleportUnlocked())
                return 0;
            if (IsTeleportBlockedHere())
                return -(int)TeleportUnavailable;
            var telepo = Telepo.Instance();
            return telepo is null ? -1 : telepo->Teleport(aetheryteId, subIndex) ? 1 : 0;
        }
        catch
        {
            return -1;
        }
    }

    private static uint? ReadUIntConfig(Framework* framework, ConfigOption option, ReadOnlySpan<byte> name)
    {
        var entry = framework->SystemConfig.GetConfigOption(option);
        return entry is not null && entry->Type == (int)ConfigType.UInt &&
            entry->Name.HasValue && entry->Name.AsSpan().SequenceEqual(name) ? entry->Value.UInt : null;
    }

    internal static uint GetPlannedTeleportFare(uint fare, int tickets, uint? ticketMode, uint? gilAllowance) =>
        tickets > 0 && (ticketMode == AlwaysUseTicket ||
            ticketMode == AlwaysUseTicketAboveAllowance && fare > gilAllowance) ? 0u : fare;

    internal static bool IsTeleportUnlocked()
    {
        var state = UIState.Instance();
        return state is not null && state->IsUnlockLinkUnlocked(TeleportUnlockLink);
    }

    private static bool IsTeleportBlockedHere()
    {
        var conditions = Conditions.Instance();
        if (conditions is null || Control.GetLocalPlayer() is null ||
            conditions->BetweenAreas || conditions->BetweenAreas51 || conditions->InCombat ||
            conditions->Casting || conditions->Casting87 || conditions->MountOrOrnamentTransition ||
            conditions->OccupiedInEvent || conditions->OccupiedInQuestEvent ||
            conditions->OccupiedInCutSceneEvent || conditions->WatchingCutscene || conditions->WatchingCutscene78)
            return false;

        var actions = ActionManager.Instance();
        if (actions is null)
            return false;
        uint permission = 0;
        var status = actions->GetActionStatus(ActionType.GeneralAction, TeleportGeneralAction,
            checkRecastActive: false, checkCastingActive: false, outOptExtraInfo: &permission);
        return IsTeleportRestriction(status, permission);
    }

    internal static bool UseReturn(uint actionId)
    {
        var actions = ActionManager.Instance();
        var player = Control.GetLocalPlayer();
        return actions is not null && player is not null && actions->GetActionStatus(ActionType.Action, actionId) == 0 &&
            actions->UseAction(ActionType.Action, actionId, player->GetGameObjectId());
    }

    internal static bool IsTeleportRestriction(uint status, uint permission) =>
        status == TeleportUnavailable || status == ActionUnavailable && permission == TeleportPermission;

    public static int Mount(uint mountId, int useRoulette)
    {
        try
        {
            var actions = ActionManager.Instance();
            var player = PlayerState.Instance();
            if (actions is null || player is null)
                return -1;

            var roulette = useRoulette != 0 || !player->IsMountUnlocked(mountId);
            return actions->UseAction(
                roulette ? ActionType.GeneralAction : ActionType.Mount,
                roulette ? 9u : mountId) ? 1 : 0;
        }
        catch
        {
            return -1;
        }
    }

    public static int Dismount()
    {
        try
        {
            var actions = ActionManager.Instance();
            if (actions is null)
                return -1;
            if (actions->GetActionStatus(ActionType.GeneralAction, 23) != 0)
                return 0;
            return actions->UseAction(ActionType.GeneralAction, 23) ? 1 : 0;
        }
        catch
        {
            return -1;
        }
    }

    public static int IsLocalPlayerGrounded()
    {
        try
        {
            var player = Control.GetLocalPlayer();
            return player is null
                ? -1
                : !player->MoveController.IsFlying() && !player->IsJumping() ? 1 : 0;
        }
        catch
        {
            return -1;
        }
    }

    public static int TargetNearestByBaseId(uint baseId)
    {
        try
        {
            var manager = GameObjectManager.Instance();
            var targets = TargetSystem.Instance();
            var player = Control.GetLocalPlayer();
            if (manager is null || targets is null || player is null)
                return -1;

            GameObject* nearest = null;
            var nearestDistanceSquared = float.MaxValue;
            foreach (ref readonly var pointer in manager->Objects.IndexSorted)
            {
                var candidate = pointer.Value;
                if (candidate is null || candidate->BaseId != baseId || !candidate->GetIsTargetable())
                    continue;

                var delta = candidate->Position - ((GameObject*)player)->Position;
                var distanceSquared = (delta.X * delta.X) + (delta.Y * delta.Y) + (delta.Z * delta.Z);
                if (distanceSquared >= nearestDistanceSquared)
                    continue;
                nearest = candidate;
                nearestDistanceSquared = distanceSquared;
            }

            return nearest is null ? 0 : targets->SetHardTarget(nearest) ? 1 : 0;
        }
        catch
        {
            return -1;
        }
    }

    public static int IsNearestInInteractRange(uint baseId)
    {
        try
        {
            var manager = GameObjectManager.Instance();
            var events = EventFramework.Instance();
            var player = (GameObject*)Control.GetLocalPlayer();
            if (manager is null || events is null || player is null)
                return -1;

            GameObject* nearest = null;
            var nearestDistanceSquared = float.MaxValue;
            foreach (ref readonly var pointer in manager->Objects.IndexSorted)
            {
                var candidate = pointer.Value;
                if (candidate is null || candidate->BaseId != baseId || !candidate->GetIsTargetable())
                    continue;
                var delta = candidate->Position - player->Position;
                var distanceSquared = (delta.X * delta.X) + (delta.Y * delta.Y) + (delta.Z * delta.Z);
                if (distanceSquared >= nearestDistanceSquared)
                    continue;
                nearest = candidate;
                nearestDistanceSquared = distanceSquared;
            }

            return CheckInteractRange(events, player, nearest);
        }
        catch
        {
            return -1;
        }
    }

    public static int IsObjectInInteractRange(ulong objectId)
    {
        try
        {
            var manager = GameObjectManager.Instance();
            var events = EventFramework.Instance();
            var player = (GameObject*)Control.GetLocalPlayer();
            if (manager is null || events is null || player is null)
                return -1;

            return CheckInteractRange(events, player, manager->Objects.GetObjectByGameObjectId(objectId));
        }
        catch
        {
            return -1;
        }
    }

    private static int CheckInteractRange(EventFramework* events, GameObject* player, GameObject* target)
    {
        if (target is null || !target->GetIsTargetable() || !events->CheckInteractRange(player, target, 1, false))
            return 0;
        if (target->GetObjectKind() != ObjectKind.Aetheryte)
            return 1;

        var delta = target->Position - player->Position;
        return IsAetheryteInObjectTableRange(delta.X, delta.Z, player->GetRadius() + target->GetRadius()) ? 1 : 0;
    }

    internal static bool IsAetheryteInObjectTableRange(float deltaX, float deltaZ, float combinedRadius)
    {
        var reach = 8.5f + combinedRadius - 0.5f;
        return deltaX * deltaX + deltaZ * deltaZ <= reach * reach;
    }

    public static int InteractWithTarget(int checkLineOfSight)
    {
        try
        {
            var targets = TargetSystem.Instance();
            if (targets is null)
                return -1;
            var target = targets->GetTargetObject();
            if (target is null)
                return 0;
            targets->InteractWithObject(target, checkLineOfSight != 0);
            return 1;
        }
        catch
        {
            return -1;
        }
    }
}
