using System.Numerics;

namespace MappingTheRealm.Geometry;

public readonly struct Aabb(Vector3 min, Vector3 max)
{
    public Vector3 Min { get; } = min;
    public Vector3 Max { get; } = max;
    public static Aabb Empty => new(new(float.PositiveInfinity), new(float.NegativeInfinity));
    public Vector3 Center => (Min + Max) * 0.5f;
    public Vector3 Extent => (Max - Min) * 0.5f;

    public Aabb Union(Aabb other) => new(Vector3.Min(Min, other.Min), Vector3.Max(Max, other.Max));
    public Aabb Encapsulate(Vector3 point) => new(Vector3.Min(Min, point), Vector3.Max(Max, point));
    public Aabb Expand(float amount) => new(Min - new Vector3(amount), Max + new Vector3(amount));
    public bool Contains(Vector3 point) => point.X >= Min.X && point.X <= Max.X
        && point.Y >= Min.Y && point.Y <= Max.Y && point.Z >= Min.Z && point.Z <= Max.Z;
    public bool Intersects(Aabb other) => Min.X <= other.Max.X && Max.X >= other.Min.X
        && Min.Y <= other.Max.Y && Max.Y >= other.Min.Y
        && Min.Z <= other.Max.Z && Max.Z >= other.Min.Z;
}
