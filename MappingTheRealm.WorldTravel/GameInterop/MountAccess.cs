using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using Lumina.Data.Parsing.Layer;
using MappingTheRealm.WorldTravel.Models;
using System.Numerics;

namespace MappingTheRealm.WorldTravel.GameInterop;

internal static unsafe class MountAccess
{
    private const uint RidingUnlockLink = 17;

    internal static bool IsRidingUnlocked()
    {
        var ui = UIState.Instance();
        return ui is not null && ui->PlayerState.NumOwnedMounts > 0 && ui->IsUnlockLinkUnlocked(RidingUnlockLink);
    }

    internal static bool RidingBorrowedMount()
    {
        var player = Control.GetLocalPlayer();
        var state = PlayerState.Instance();
        return player is not null && state is not null && player->IsMounted() && !state->IsMountUnlocked(player->Mount.MountId);
    }

    internal static int SpeedLevel(uint firstUnlock, uint secondUnlock)
    {
        var ui = UIState.Instance();
        if (ui is null) return 0;
        var level = 0;
        if (firstUnlock != 0 && ui->IsUnlockLinkUnlockedOrQuestCompleted(firstUnlock, 0, true)) level++;
        if (secondUnlock != 0 && ui->IsUnlockLinkUnlockedOrQuestCompleted(secondUnlock, 0, true)) level++;
        return level;
    }

    internal static (bool MountsDisabled, bool FlightDisabled) ReadMapRestrictions()
    {
        var territory = TerritoryInfo.Instance();
        return territory is null ? default : (territory->MountsAndOrnamentsDisabled, territory->FlyingDisabled);
    }

    internal static MovementRestrictionVolume[] ReadActiveRestrictionVolumes(uint territoryId)
    {
        var world = LayoutWorld.Instance();
        if (world is null || world->ActiveLayout is null)
            return [];
        var layout = world->ActiveLayout;
        if (layout->InitState != 7 || layout->TerritoryTypeId != territoryId ||
            !layout->InstancesByType.TryGetValuePointer(InstanceType.MapRange, out var ranges) ||
            ranges is null || ranges->Value is null)
            return [];

        var result = new List<MovementRestrictionVolume>();
        foreach (var (_, instance) in *ranges->Value)
        {
            var range = (MapRangeLayoutInstance*)instance.Value;
            if (range is null)
                continue;
            var box = &range->TriggerBoxLayoutInstance;
            if (box->Collider is null || (box->Collider->VisibilityFlags & 1) == 0)
                continue;
            var restrictions = MovementRestriction.None;
            if ((range->MapRangeFlags2 & MapRangeFlag2.FlyingDisabled) != 0)
                restrictions |= MovementRestriction.Flight;
            if ((range->MapRangeFlags3 & MapRangeFlag3.MountsAndOrnamentsDisabled) != 0)
                restrictions |= MovementRestriction.Mount | MovementRestriction.Flight;
            if (restrictions == MovementRestriction.None)
                continue;
            var shape = box->Type switch
            {
                ColliderType.Box => TriggerBoxShape.TriggerBoxShapeBox,
                ColliderType.Sphere => TriggerBoxShape.TriggerBoxShapeSphere,
                ColliderType.Cylinder => TriggerBoxShape.TriggerBoxShapeCylinder,
                _ => default,
            };
            if (shape != default && Matrix4x4.Invert(box->Transform.Compose(), out var toLocal))
                result.Add(new(range->PlaceNameSpot, toLocal, shape, restrictions));
        }
        return result.ToArray();
    }
}
