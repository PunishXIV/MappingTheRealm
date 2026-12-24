using MappingTheRealm.Geometry;

namespace MappingTheRealm.Scene;

public static class MaterialRules
{
    private const ulong WaterBit = 0x8000;
    private const ulong FlightMask = 0x1900000;
    private const ulong UnwalkableBit = 0x2000000;

    public static ulong Effective(ulong primitive, ulong instance, ulong mask) =>
        (primitive & ~mask) | (instance & mask);

    public static bool InBodySoup(ulong material) => (material & 0x2800) == 0x2000;

    public static bool Conditional(ulong material) => (material & 0x410) == 0x400;

    internal static ulong? ResolveCollider(ulong material, bool? active, bool closedDoor, bool autoDoor = false)
    {
        if (!Conditional(material)) return active == false ? null : material;
        if (autoDoor) return null;
        return InBodySoup(material) && (active ?? closedDoor) ? material & ~0x400UL : null;
    }

    public static bool InWaterSoup(ulong material) => (material & WaterBit) != 0;
    public static bool IsMissionFishingWater(ulong material) => material == (WaterBit | 0x400);

    private static bool WaterSurface(ulong material) => (material & 0xB400) == 0xB400 || (material & 0x3C00) == 0x3C00;

    public static bool Swims(ulong material) => (material & 0xC00000) != 0;

    public static bool DiveRoof(ulong material) => (material & 0x800000) != 0;
    public static bool InFlightSoup(ulong material, InstanceSource source) =>
        source == InstanceSource.ExitRange || (InBodySoup(material) && !Flags(material).HasFlag(TriangleFlags.FlyThrough));

    internal const TriangleFlags PlacementFlags =
        TriangleFlags.ForceUnwalkable | TriangleFlags.Unlandable | TriangleFlags.FlyThrough;

    public static TriangleFlags Flags(ulong material)
    {
        var flags = (material & 0x200000) != 0 ? TriangleFlags.Unlandable : TriangleFlags.None;
        if ((material & (FlightMask | UnwalkableBit | WaterBit | 0x810)) == 0)
            return flags;

        if ((material & FlightMask) != 0 || WaterSurface(material))
            flags |= TriangleFlags.FlyThrough;
        if ((material & UnwalkableBit) != 0) flags |= TriangleFlags.ForceUnwalkable;
        if ((material & 0x1F) == 0x11) flags |= TriangleFlags.Unlandable | TriangleFlags.ForceUnwalkable;
        if (InWaterSoup(material)) flags |= TriangleFlags.Water;
        return flags;
    }
}
