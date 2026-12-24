namespace MappingTheRealm.Navigation;

internal static class Signatures
{
    internal const string GetEnabledRequirementIndex = "E8 ?? ?? ?? ?? 0F B6 53 6C";

    internal const string ReadWalkInput = "E8 ?? ?? ?? ?? 80 7B 3E 00 48 8D 3D";

    internal const string ReadFlyInput = "E8 ?? ?? ?? ?? 0F B6 0D ?? ?? ?? ?? B8";

    internal const string CanMove = "E8 ?? ?? ?? ?? 84 C0 75 10 38 43 3C";

    internal const string CanTurn = "E8 ?? ?? ?? ?? 84 C0 75 03 88 47 3F";

    internal const string ReadCameraInput = "48 8B C4 53 48 81 EC ?? ?? ?? ?? 44 0F 29 50 ??";

    internal const string Land = "40 53 48 83 EC 20 48 8B D9 48 8B 49 30 0F B6 81 10 04 00 00";

    internal const string TryDive = "48 89 5C 24 08 57 48 81 EC B0 0F 00 00 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 A0 0F 00 00 48 8B 1D ?? ?? ?? ?? 48 8D 54 24 40 0F 57 C0 0F 29 44 24 40 E8";

    internal const string GetEventState1EventId = "48 83 B9 78 3F 00 00 00 48 8B C1 75 07 8B 81 88 3F 00 00 C3";

    internal const string ResumeActiveEventChain = "48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 20 48 83 B9 78 3F 00 00 00 49 8B F8 48 8B F2";
}
