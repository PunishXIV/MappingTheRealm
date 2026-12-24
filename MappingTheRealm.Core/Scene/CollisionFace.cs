using MappingTheRealm.Geometry;

namespace MappingTheRealm.Scene;

public struct CollisionFace(int a, int b, int c, ulong material = 0)
{
    public ushort V1 { get; } = checked((ushort)a);
    public ushort V2 { get; } = checked((ushort)b);
    public ushort V3 { get; } = checked((ushort)c);
    private readonly TriangleFlags intrinsic = MaterialRules.Flags(material);
    public TriangleFlags Overrides { get; private set; }
    public ulong Material { get; } = material;

    public readonly TriangleFlags Flags => intrinsic | Overrides;

    internal void AddFlags(TriangleFlags flags) =>
        Overrides |= flags & ~intrinsic & MaterialRules.PlacementFlags;
}
