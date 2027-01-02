using System.Runtime.InteropServices;

namespace MappingTheRealm.WorldTravel.GameInterop;

// Overlay for PublicContentBozja.State; ClientStructs doesn't map this field yet
[StructLayout(LayoutKind.Explicit, Size = 0xF0)]
internal struct LocalBozjaState
{
    [FieldOffset(0xD4)] internal byte UnlockedAethernetMask;
}

// Client::Game::EurekaStoryProgressManager (only the first field is known)
[StructLayout(LayoutKind.Explicit, Size = 0x8)]
internal unsafe struct LocalEurekaStoryProgressManager
{
    // the call to GetInstance
    private const string GetInstanceSignature = "E8 ?? ?? ?? ?? B2 1C 48 8B C8";
    private static readonly delegate* unmanaged<LocalEurekaStoryProgressManager*> getInstance = Resolve();

    [FieldOffset(0x0)] internal LocalEurekaStoryProgress* Data; // null outside Eureka

    internal static LocalEurekaStoryProgressManager* Instance() => getInstance == null ? null : getInstance();

    private static delegate* unmanaged<LocalEurekaStoryProgressManager*> Resolve()
    {
        var call = AddonRuntime.FindSignature(GetInstanceSignature);
        return call == 0 ? null
            : (delegate* unmanaged<LocalEurekaStoryProgressManager*>)(call + 5 + *(int*)(call + 1));
    }
}

[StructLayout(LayoutKind.Explicit, Size = 0xB0)]
internal struct LocalEurekaStoryProgress
{
    [FieldOffset(0x1)] internal byte Stage; // name is a guess
    [FieldOffset(0x8)] internal uint Flags; // includes the aethernet unlocks
}
