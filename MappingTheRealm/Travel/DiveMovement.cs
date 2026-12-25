using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace MappingTheRealm;

internal sealed unsafe class DiveMovement
{
    private const int WaterMaterial = 0xBC00;
    private const int DiveSurfaceMaterial = 0x800000;
    private const int UnderwaterEntryMaterial = 0x1000000;
    private const uint DiveUnlockLink = 340;
    private const int PlayerControllerOffset = 0x70B0;
    private const string TryDiveSignature = "48 89 5C 24 ?? 57 48 81 EC ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 8B 1D ?? ?? ?? ?? 48 8D 54 24 ?? 0F 57 C0";
    private const string CanDiveSignature = "48 8B C4 48 89 58 08 48 89 70 18 55 57 41 56 48 8D A8 ?? ?? ?? ?? 48 81 EC ?? ?? ?? ?? 0F 29 70 D8";
    private delegate* unmanaged<byte*, bool> tryDive;
    private bool resolved;

    internal static bool IsUnlocked()
    {
        var ui = UIState.Instance();
        return ui != null && ui->IsUnlockLinkUnlockedOrQuestCompleted(DiveUnlockLink);
    }

    internal static Vector3? FindSurfaceAbove(Vector3 position) =>
        Raycast(position + Vector3.UnitY * 400f, -Vector3.UnitY, 400f, -1, WaterMaterial);

    internal static (Vector3 Surface, Vector3 Underwater)? FindEntry(Vector3 position)
    {
        if (Raycast(position + Vector3.UnitY, -Vector3.UnitY, 2f, 1, DiveSurfaceMaterial) is not { } surface ||
            Raycast(surface - Vector3.UnitY * 30.6f, Vector3.UnitY, 15f, 1, UnderwaterEntryMaterial) is not { } entry)
            return null;
        return (surface, entry - Vector3.UnitY * 2f);
    }

    private static Vector3? Raycast(Vector3 origin, Vector3 direction, float distance, int layer, int material)
    {
        var framework = Framework.Instance();
        if (framework == null || framework->BGCollisionModule == null)
            return null;

        var hit = new RaycastHit();
        var filter = new RaycastMaterialFilter { Mask = (uint)material, Value = (uint)material };
        return framework->BGCollisionModule->RaycastMaterialFilter(&hit, &origin, &direction, distance, layer, (int*)&filter) &&
               (hit.Material & (uint)material) == (uint)material ? hit.Point : null;
    }

    internal bool TryStart()
    {
        if (!resolved)
        {
            resolved = true;
            if (Svc.SigScanner.TryScanText(TryDiveSignature, out var address))
                tryDive = (delegate* unmanaged<byte*, bool>)address;
        }

        var control = Control.Instance();
        return tryDive != null && control != null && tryDive((byte*)control + PlayerControllerOffset);
    }

    internal string DescribeStartFailure()
    {
        if (tryDive == null)
            return "the native dive binding is unavailable";
        var control = Control.Instance();
        if (control == null || !Svc.SigScanner.TryScanText(CanDiveSignature, out var address))
            return "the client's dive eligibility result is unavailable";
        Vector3 entry = default;
        var status = ((delegate* unmanaged<byte*, Vector3*, int>)address)((byte*)control + PlayerControllerOffset, &entry);
        return status switch
        {
            0 => $"the client validated the entry at {entry} but did not start the dive",
            1 => "the client does not consider the character eligible to dive",
            2 => "the client found no diveable surface below the character",
            3 => "the client found no underwater entry surface",
            4 => "the client's resolved dive entry is invalid",
            5 => "the client's resolved dive entry is blocked",
            6 => "the client is blocking diving while carrying",
            7 => "the current transformation blocks diving",
            _ => $"client dive eligibility code {status}"
        };
    }
}
