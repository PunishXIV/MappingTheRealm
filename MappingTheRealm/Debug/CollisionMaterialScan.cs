using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Navigation.Debug;

internal sealed class CollisionMaterialScan
{
    private readonly Dictionary<nint, ulong> scanned = [];

    internal void BeginFrame() => scanned.Clear();

    internal ulong Unseen(nint root, ulong requested)
    {
        ref ulong previous = ref CollectionsMarshal.GetValueRefOrAddDefault(scanned, root, out _);
        ulong missing = requested & ~previous;
        previous |= requested;
        return missing;
    }
}

internal static class CollisionBitLabels
{
    private static readonly string[] layers = new string[64];
    private static readonly string[] materials = new string[64];

    static CollisionBitLabels()
    {
        for (int i = 0; i < 64; i++)
        {
            layers[i] = $"Layer {i}";
            materials[i] = $"Material {1UL << i:X16}";
        }
    }

    internal static string At(int index, bool layer) => (layer ? layers : materials)[index];
}
