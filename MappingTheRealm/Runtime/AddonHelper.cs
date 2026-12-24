using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using System.Text.RegularExpressions;

namespace MappingTheRealm;

internal static unsafe class TravelPlayer
{
    internal static bool Mounted => Svc.Condition[ConditionFlag.Mounted];
    internal static bool TerritoryAllowsMounts =>
        Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType)?.Mount == true;

    internal static bool CanFly
    {
        get
        {
            var player = PlayerState.Instance();
            var zone = TerritoryInfo.Instance();
            return player != null && zone != null && player->CanFly && !zone->FlyingDisabled;
        }
    }

    internal static float? RideSpeed
    {
        get
        {
            if (!Mounted || CanFly || Svc.Condition[ConditionFlag.InFlight]) return null;
            var speed = Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(Svc.ClientState.TerritoryType)?.MountSpeed.ValueNullable;
            return WorldTravel.MappingNavigator.TravelCostModel.MountSpeedAt(
                WorldTravel.GameInterop.MountAccess.SpeedLevel(speed?.Quest.RowId ?? 0, speed?.Unknown0 ?? 0));
        }
    }

    internal static bool IsMoving
    {
        get
        {
            if (Svc.Objects.LocalPlayer is not { Address: not 0 } player) return false;
            var map = AgentMap.Instance();
            return (map != null && map->IsPlayerMoving) || Svc.Condition[ConditionFlag.Jumping] ||
                Svc.Condition[ConditionFlag.Jumping61] || ((Character*)player.Address)->IsJumping();
        }
    }
}

internal static unsafe partial class AddonHelper
{
    internal static bool TryGetAddonByName<T>(string name, out T* addon) where T : unmanaged
    {
        addon = Svc.GameGui.GetAddonByName<T>(name);
        return addon != null;
    }

    internal static bool IsAddonReady(AtkUnitBase* addon) => addon != null && addon->IsVisible &&
        addon->UldManager.LoadedState == AtkLoadState.Loaded && addon->IsFullyLoaded();

    private static bool Visible(string name) => TryGetAddonByName(name, out AtkUnitBase* addon) && addon->IsVisible;
    internal static bool IsScreenReady() => !Visible("NowLoading") && !Visible("FadeMiddle") && !Visible("FadeBack");

    internal static bool IsScreenAndPlayerReady()
    {
        var actions = ActionManager.Instance();
        return actions != null && actions->AnimationLock <= 0 && Svc.Objects.LocalPlayer?.IsTargetable == true && IsScreenReady();
    }

    internal static bool ConfirmDuty() =>
        TryGetAddonByName("ContentsFinderConfirm", out AddonContentsFinderConfirm* prompt) &&
        IsAddonReady(&prompt->AtkUnitBase) && Click(&prompt->AtkUnitBase, prompt->CommenceButton);

    internal static bool Click(AtkUnitBase* addon, AtkComponentButton* button)
    {
        if (button == null || !button->IsEnabled) return false;
        var node = button->AtkComponentBase.OwnerNode;
        if (node == null || !node->AtkResNode.IsVisible()) return false;
        var click = node->AtkResNode.AtkEventManager.Event;
        if (click == null) return false;
        addon->ReceiveEvent(click->State.EventType, (int)click->Param, click);
        return true;
    }

    internal static void Select(AtkUnitBase* addon, int choice, int? index = null)
    {
        var values = stackalloc AtkValue[2];
        values[0] = new AtkValue { Type = AtkValueType.Int, Int = choice };
        if (index.HasValue) values[1] = new AtkValue { Type = AtkValueType.Int, Int = index.Value };
        addon->FireCallback(index.HasValue ? 2u : 1u, values, true);
    }

    [GeneratedRegex(@"[\t\r\n\u00a0\u00ad\u2002-\u200a\u202f]")]
    private static partial Regex DialogueSpacing();
    internal static string NormalizeWhitespaces(this string text) => DialogueSpacing().Replace(text, " ").Trim();
}
