using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Common.Lua;
using FFXIVClientStructs.FFXIV.Component.GUI;
using InteropGenerator.Runtime;
using Lumina.Text.ReadOnly;

namespace MappingTheRealm.WorldTravel.GameInterop;

internal static unsafe class AddonRuntime
{
    private static readonly string GetActiveEventIdSignature =
        "48 83 B9 78 3F 00 00 00 48 8B C1 75 07 8B 81 88 3F 00 00 C3";
    private static readonly string ResumeActiveEventSignature =
        "48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 20 48 83 B9 78 3F 00 00 00 49 8B F8 48 8B F2";
    private static readonly object MoonTravelInteropGate = new();
    private static delegate* unmanaged<EventFramework*, uint> getActiveEventId;
    private static delegate* unmanaged<EventFramework*, int*, nuint, void> resumeActiveEvent;
    private static bool moonTravelInteropResolved;
    private static readonly byte[] WarpSelectString = Encoding.UTF8.GetBytes("SelectString\0");
    private static readonly byte[] WarpSelectIconString = Encoding.UTF8.GetBytes("SelectIconString\0");
    private static readonly byte[] WarpSelectYesNo = Encoding.UTF8.GetBytes("SelectYesno\0");

    public static int AdvanceWarpUi(MappingNavigator navigator, uint warpId)
    {
        try
        {
            if (warpId == MappingNavigator.FirmamentCrystalWarpId)
                return AdvanceFirmamentEntryUi(navigator);
            if (!navigator.GetWarps().TryGetValue(warpId, out var warp))
                return -3;

            var scripted = MappingNavigator.IsScriptedQuestWarp(warpId) && warp.QuestMenuTitle is null;
            if (!scripted && TryGetAddon(WarpSelectString, out AddonSelectString* selectString) && IsReady(&selectString->AtkUnitBase))
            {
                if (SelectEntry(selectString->PopupMenu.EntryNames, selectString->PopupMenu.EntryCount,
                        warp.QuestMenuTitle ?? navigator.GetWarpMenuText(warp), &selectString->AtkUnitBase))
                    return 1;

                if (MappingNavigator.IsOccultCrescentWarp(warpId) &&
                    SelectEntry(selectString->PopupMenu.EntryNames, selectString->PopupMenu.EntryCount,
                        navigator.OccultCrescentConfirmText, &selectString->AtkUnitBase))
                    return 2;

                return 0;
            }

            if (!scripted && TryGetAddon(WarpSelectIconString, out AddonSelectIconString* selectIcon) && IsReady(&selectIcon->AtkUnitBase))
                return SelectEntry(selectIcon->PopupMenu.EntryNames, selectIcon->PopupMenu.EntryCount,
                    warp.QuestMenuTitle ?? navigator.GetWarpMenuText(warp), &selectIcon->AtkUnitBase) ? 1 : 0;

            if (!warp.DestinationInn && TryGetAddon(WarpSelectYesNo, out AddonSelectYesno* yesNo) &&
                IsReady(&yesNo->AtkUnitBase))
                return Confirm(yesNo, navigator.GetWarpConfirmationText(warp), 2);

            return 0;
        }
        catch
        {
            return -100;
        }
    }

    private static int Confirm(AddonSelectYesno* dialog, string? expected, int success)
    {
        if (dialog->PromptText is null || dialog->YesButton is null || !dialog->YesButton->IsEnabled)
            return 0;
        var prompt = dialog->PromptText->OriginalTextPointer.Value;
        if (string.IsNullOrWhiteSpace(expected) || prompt is null ||
            !new ReadOnlySeStringSpan(prompt).ExtractText().Trim().Equals(expected, StringComparison.Ordinal))
            return -4;
        dialog->AtkUnitBase.FireCallbackInt(0);
        return success;
    }

    private static int AdvanceFirmamentEntryUi(MappingNavigator navigator)
    {
        var placeName = navigator.GetTerritoryPlaceName(navigator.FirmamentTerritory);
        if (string.IsNullOrWhiteSpace(placeName))
            return -3;

        if (TryGetAddon(WarpSelectString, out AddonSelectString* menu) && IsReady(&menu->AtkUnitBase))
        {
            if (SelectEntry(menu->PopupMenu.EntryNames, menu->PopupMenu.EntryCount, placeName, &menu->AtkUnitBase))
                return 1;
            menu->AtkUnitBase.FireCallbackInt(-1);
            return -5;
        }

        if (TryGetAddon(WarpSelectYesNo, out AddonSelectYesno* confirmation) && IsReady(&confirmation->AtkUnitBase) &&
            confirmation->PromptText is not null && confirmation->YesButton is not null && confirmation->YesButton->IsEnabled)
        {
            var prompt = confirmation->PromptText->OriginalTextPointer.Value;
            if (prompt is null || !new ReadOnlySeStringSpan(prompt).ExtractText().Contains(placeName, StringComparison.OrdinalIgnoreCase))
                return -4;
            confirmation->AtkUnitBase.FireCallbackInt(0);
            return 2;
        }

        return 0;
    }

    public static int AdvanceWksAethernetUi(uint destinationIndex)
    {
        if (destinationIndex > byte.MaxValue)
            return -1;
        try
        {
            var module = AgentModule.Instance();
            if (module is null)
                return 0;
            var agent = (AgentTelepotTown*)module->GetAgentByInternalId(AgentId.TelepotTown);
            if (agent is null || !agent->AgentInterface.IsAgentActive() || agent->Data is null)
                return 0;

            var data = agent->Data;
            var entries = data->Entries;
            if (destinationIndex >= data->AetheryteCount || destinationIndex >= entries.Length ||
                destinationIndex == data->CurrentAetheryte || entries[(int)destinationIndex].IsLocked)
                return -2;

            agent->TeleportToAetheryte((byte)destinationIndex);
            return 1;
        }
        catch
        {
            return -100;
        }
    }

    public static int AdvanceOccultAethernetUi(MappingNavigator navigator, uint sourceBaseId, uint destinationPlaceNameId)
    {
        try
        {
            var game = GameMain.Instance();
            var territory = game is null ? 0 : game->CurrentTerritoryTypeId;
            var firmament = territory != 0 && territory == navigator.FirmamentTerritory;
            if (!firmament && !TerritoryAccess.IsOccultCrescentTerritory(territory))
                return -1;

            var sourcePlaceNameId = firmament
                ? navigator.FirmamentShards.Find(shard => shard.Source.MetadataId == sourceBaseId)?.PlaceNameId
                : navigator.OccultAethernetShards.Find(shard =>
                    shard.Node.TerritoryId == territory && shard.Node.MetadataId == sourceBaseId)?.PlaceNameId;
            if (!sourcePlaceNameId.HasValue)
                return -2;

            var module = AgentModule.Instance();
            if (module is null)
                return 0;
            var agent = (AgentTelepotTown*)module->GetAgentByInternalId(AgentId.TelepotTown);
            if (agent is null || !agent->AgentInterface.IsAgentActive() || !agent->AgentInterface.IsAddonReady() ||
                agent->Data is null)
                return 0;

            var data = agent->Data;
            var entries = data->Entries;
            var count = Math.Min(data->AetheryteCount, entries.Length);
            var current = data->CurrentAetheryte;
            if (current >= count || entries[current].AetheryteId != sourcePlaceNameId.Value || entries[current].IsLocked)
                return -2;

            for (var index = 0; index < count; index++)
            {
                if (entries[index].AetheryteId != destinationPlaceNameId)
                    continue;
                if (index == current || entries[index].IsLocked)
                    return -2;
                agent->TeleportToAetheryte((byte)index);
                return 1;
            }
            return -2;
        }
        catch
        {
            return -100;
        }
    }

    public static int AdvanceHousingAethernetUi(uint destinationIndex)
    {
        if (destinationIndex > byte.MaxValue)
            return -1;
        try
        {
            var module = AgentModule.Instance();
            if (module is null)
                return 0;
            var agent = (AgentTelepotTown*)module->GetAgentByInternalId(AgentId.TelepotTown);
            if (agent is null || !agent->AgentInterface.IsAgentActive() || agent->Data is null)
                return 0;

            agent->TeleportToAetheryte((byte)destinationIndex);
            return 1;
        }
        catch
        {
            return -100;
        }
    }

    public static int AdvanceHousingWardUi(MappingNavigator navigator, uint territoryId, uint wardIndex, int action)
    {
        if (wardIndex >= 30 || action is < 0 or > 4)
            return -1;
        try
        {

            if (action == 4)
            {
                var text = RaptureTextModule.Instance();
                if (text is null || !TryGetAddon("SelectString"u8, out AddonSelectString* menu) || !IsReady(&menu->AtkUnitBase))
                    return 0;
                var leave = ReadEntryText(text->GetAddonText(6403));
                return SelectEntry(menu->PopupMenu.EntryNames, menu->PopupMenu.EntryCount, leave, &menu->AtkUnitBase) ? 1 : 0;
            }

            if (action == 0)
            {
                if (TryGetAddon("HousingSelectBlock"u8, out AtkUnitBase* housing) && IsReady(housing))
                    return 10;

                if (TryGetAddon("Talk"u8, out AddonTalk* talk) && IsReady(&talk->AtkUnitBase))
                    return ClickTalk(talk);

                var districtName = navigator.GetDistrictMenuName(territoryId);

                if (TryGetAddon("SelectIconString"u8, out AddonSelectIconString* selectIcon) &&
                    IsReady(&selectIcon->AtkUnitBase) &&
                    SelectHousingEntry(selectIcon->PopupMenu.EntryNames, selectIcon->PopupMenu.EntryCount,
                        navigator.HousingAethernetMenuText, districtName, &selectIcon->AtkUnitBase))
                    return 1;

                if (TryGetAddon("SelectString"u8, out AddonSelectString* selectString) &&
                    IsReady(&selectString->AtkUnitBase) &&
                    SelectHousingEntry(selectString->PopupMenu.EntryNames, selectString->PopupMenu.EntryCount,
                        navigator.HousingAethernetMenuText, districtName, &selectString->AtkUnitBase))
                    return 1;

                return 0;
            }

            if (action == 3)
            {
                if (!TryGetAddon("SelectYesno"u8, out AddonSelectYesno* yesNo) || !IsReady(&yesNo->AtkUnitBase))
                    return 0;
                var place = navigator.DistrictPlaceId(territoryId);
                var text = RaptureTextModule.Instance();
                if (place == 0 || text is null) return 0;
                var prompt = ReadEntryText(text->FormatAddonText2IntInt(6355, (int)place, (int)wardIndex + 1));
                return Confirm(yesNo, prompt.Trim(), 4);
            }

            if (!TryGetAddon("HousingSelectBlock"u8, out AtkUnitBase* addon) || !IsReady(addon))
                return 0;

            if (action == 1)
            {
                var values = stackalloc AtkValue[2];
                values[0].Type = AtkValueType.Int;
                values[0].Int = 1;
                values[1].Type = AtkValueType.Int;
                values[1].Int = (int)wardIndex;
                addon->FireCallback(2, values, false);
                return 2;
            }

            var confirm = stackalloc AtkValue[2];
            confirm[0].Type = AtkValueType.Int;
            confirm[0].Int = 0;
            confirm[1].Type = AtkValueType.Int;
            confirm[1].Int = (int)wardIndex;
            addon->FireCallback(2, confirm, false);
            return 3;
        }
        catch
        {
            return -100;
        }
    }

    public static int GetCurrentHousingWard()
    {
        try
        {
            var housing = HousingManager.Instance();
            return housing is null ? -1 : housing->GetCurrentWard();
        }
        catch
        {
            return -1;
        }
    }

    public static int AdvanceMoonTravelUi(MappingNavigator navigator, uint planetId)
    {
        if (planetId > 3)
            return -1;
        try
        {
            if (TryGetAddon("SelectString"u8, out AddonSelectString* selectString) &&
                IsReady(&selectString->AtkUnitBase))
            {
                var events = EventFramework.Instance();
                if (events is null || !TryResolveMoonTravelInterop() || getActiveEventId(events) != navigator.MoonTravelEventId)
                    return 0;
                foreach (uint row in (ReadOnlySpan<uint>)[6, 18, 2])
                {
                    if (row == 2 && planetId != 0) continue;
                    if (SelectEntry(selectString->PopupMenu.EntryNames, selectString->PopupMenu.EntryCount,
                        navigator.MoonTravelMenuText(row), &selectString->AtkUnitBase))
                        return 1;
                }
                return 0;
            }

            if (!CanSubmitMoonTravel(navigator.MoonTravelEventId))
                return 0;

            var framework = EventFramework.Instance();
            if (framework is null || !TryResolveMoonTravelInterop())
                return 0;

            var values = stackalloc int[3] { (int)planetId, 0, 0 };
            resumeActiveEvent(framework, values, 3);
            return 2;
        }
        catch
        {
            return -100;
        }
    }

    public static int AdvanceEventPathMoveUi(MappingNavigator navigator, uint rideId)
    {
        try
        {
            var selector = EventHandlerSelector.Instance();
            var events = EventFramework.Instance();
            if (selector is not null && selector->Target is not null && events is not null)
            {
                for (var i = 0; i < Math.Min(selector->OptionsCount, selector->Options.Length); i++)
                {
                    var handler = selector->Options[i].Handler;
                    if (handler is not null && handler->Info.EventId.Id == rideId)
                    {
                        events->InteractWithHandlerFromSelector(i);
                        return 1;
                    }
                }
            }

            var title = navigator.GetEventPathMoveTitle(rideId);
            if (string.IsNullOrEmpty(title)) return -2;
            if (TryGetAddon("SelectString"u8, out AddonSelectString* select) && IsReady(&select->AtkUnitBase))
                return SelectEntry(select->PopupMenu.EntryNames, select->PopupMenu.EntryCount,
                    title, &select->AtkUnitBase) ? 1 : 0;
            if (TryGetAddon("SelectYesno"u8, out AddonSelectYesno* yesNo) && IsReady(&yesNo->AtkUnitBase))
            {
                return Confirm(yesNo, navigator.GetRideConfirmation(rideId), 1);
            }
            return 0;
        }
        catch { return -100; }
    }

    private static bool CanSubmitMoonTravel(uint eventId)
    {
        var module = AgentModule.Instance();
        if (module is null)
            return false;
        var agent = (LocalAgentWksPlanetSelect*)module->GetAgentByInternalId(AgentId.WKSPlanetSelect);
        if (agent is null || !agent->AgentInterface.IsAgentActive() ||
            !agent->AgentInterface.IsAddonReady())
            return false;
        if (agent->Data is null || !agent->Data->PlanetsReady)
            return false;

        var framework = EventFramework.Instance();
        if (framework is null || !TryResolveMoonTravelInterop() ||
            getActiveEventId(framework) != eventId)
            return false;
        var handler = framework->GetEventHandlerById(eventId);
        return handler is not null && handler->LuaStatus == LuaStatus.Ok && handler->Scene != -1;
    }

    private static bool TryResolveMoonTravelInterop()
    {
        if (moonTravelInteropResolved)
            return getActiveEventId != null && resumeActiveEvent != null;

        lock (MoonTravelInteropGate)
        {
            if (moonTravelInteropResolved)
                return getActiveEventId != null && resumeActiveEvent != null;

            getActiveEventId = (delegate* unmanaged<EventFramework*, uint>)
                FindSignature(GetActiveEventIdSignature);
            resumeActiveEvent = (delegate* unmanaged<EventFramework*, int*, nuint, void>)
                FindSignature(ResumeActiveEventSignature);
            moonTravelInteropResolved = true;
            return getActiveEventId != null && resumeActiveEvent != null;
        }
    }

    private static nint FindSignature(string signature)
    {
        var tokens = signature.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var pattern = new byte[tokens.Length];
        var exact = new bool[tokens.Length];
        for (var index = 0; index < tokens.Length; index++)
        {
            exact[index] = tokens[index] is not "?" and not "??";
            if (exact[index])
                pattern[index] = Convert.ToByte(tokens[index], 16);
        }

        using var process = Process.GetCurrentProcess();
        var module = process.MainModule ?? throw new InvalidOperationException("Could not inspect the game module.");
        var image = new ReadOnlySpan<byte>((void*)module.BaseAddress, module.ModuleMemorySize);
        for (var offset = 0; offset <= image.Length - pattern.Length; offset++)
        {
            var matches = true;
            for (var index = 0; index < pattern.Length; index++)
            {
                if (!exact[index] || image[offset + index] == pattern[index])
                    continue;
                matches = false;
                break;
            }
            if (matches)
                return module.BaseAddress + offset;
        }
        return 0;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x30)]
    private struct LocalAgentWksPlanetSelect
    {
        [FieldOffset(0x00)] internal AgentInterface AgentInterface;
        [FieldOffset(0x28)] internal LocalPlanetSelectData* Data;
    }

    [StructLayout(LayoutKind.Explicit, Size = 0x3D0)]
    private struct LocalPlanetSelectData
    {
        [FieldOffset(0x360)] private byte stateFlags;

        internal readonly bool PlanetsReady => (stateFlags & 1) != 0;
    }

    public static int AdvanceTalk()
    {
        try
        {
            if (!TryGetAddon("Talk"u8, out AddonTalk* talk) || !IsReady(&talk->AtkUnitBase))
                return 0;
            return ClickTalk(talk);
        }
        catch
        {
            return -100;
        }
    }

    private static int ClickTalk(AddonTalk* talk)
    {
        var addon = &talk->AtkUnitBase;
        var evt = stackalloc AtkEvent[1];
        *evt = new AtkEvent
        {
            Listener = (AtkEventListener*)addon,
            Target = &AtkStage.Instance()->AtkEventTarget,
            State = new AtkEventState { StateFlags = (AtkEventStateFlags)132 },
        };
        var data = stackalloc AtkEventData[1];
        *data = default;
        addon->ReceiveEvent(AtkEventType.MouseDown, 0, evt, data);
        addon->ReceiveEvent(AtkEventType.MouseClick, 0, evt, data);
        addon->ReceiveEvent(AtkEventType.MouseUp, 0, evt, data);
        return 1;
    }

    private static bool SelectEntry(
        CStringPointer* entries,
        int count,
        string expected,
        AtkUnitBase* addon)
    {
        if (entries is null || string.IsNullOrWhiteSpace(expected))
            return false;

        for (var index = 0; index < count; index++)
        {
            var text = ReadEntryText(entries[index]);
            if (!text.Contains(expected, StringComparison.OrdinalIgnoreCase))
                continue;
            addon->FireCallbackInt(index);
            return true;
        }
        return false;
    }

    private static bool SelectHousingEntry(
        CStringPointer* entries,
        int count,
        string housingAethernetText,
        string districtName,
        AtkUnitBase* addon)
    {
        if (entries is null)
            return false;

        var textModule = RaptureTextModule.Instance();
        var selectWard = textModule is null ? string.Empty : ReadEntryText(textModule->GetAddonText(6349));
        for (var index = 0; index < count; index++)
        {
            var text = ReadEntryText(entries[index]);
            if (string.IsNullOrEmpty(text)) continue;
            if ((!string.IsNullOrEmpty(selectWard) && text.Contains(selectWard, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(housingAethernetText) && text.Contains(housingAethernetText, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(districtName) && text.Contains(districtName, StringComparison.OrdinalIgnoreCase)))
            {
                addon->FireCallbackInt(index);
                return true;
            }
        }
        return false;
    }

    private static string ReadEntryText(CStringPointer entry) =>
        entry.Value is null ? string.Empty : new ReadOnlySeStringSpan(entry.Value).ExtractText();

    private static bool IsReady(AtkUnitBase* addon) =>
        addon is not null && addon->IsVisible && addon->IsReady;

    private static bool TryGetAddon<T>(ReadOnlySpan<byte> name, out T* addon) where T : unmanaged
    {
        addon = null;
        var stage = AtkStage.Instance();
        if (stage is null || stage->RaptureAtkUnitManager is null)
            return false;
        fixed (byte* namePointer = name)
            addon = (T*)stage->RaptureAtkUnitManager->GetAddonByName(namePointer);
        return addon is not null;
    }
}
