using System.Collections.Immutable;
using System.Numerics;
using System.Text;
using MappingTheRealm.Geometry;

namespace MappingTheRealm.Scene;

public enum InstanceKind { Terrain, FileMesh, Box, Sphere, Cylinder, PlaneOneSided, PlaneTwoSided }
public enum InstanceSource { Terrain, BgPart, Collider, ExitRange, MapRange }

public sealed record SceneInstance(
    ulong Key, InstanceKind Kind, string Path, Matrix4x4 Transform, Aabb Bounds,
    ulong Material, ulong MaterialMask, InstanceSource Source)
{
    public Matrix4x4? LayoutTransform { get; init; }

    public bool Moving { get; init; }

    public static Matrix4x4 BgPartTransform(Vector3 bbMin, Vector3 bbMax, Matrix4x4 shape,
        Matrix4x4 instance, InstanceKind kind)
    {
        var half = (bbMax - bbMin) * 0.5f;
        if (kind == InstanceKind.Cylinder) half.Z = half.X;
        var box = Matrix4x4.CreateScale(half) * Matrix4x4.CreateTranslation((bbMin + bbMax) * 0.5f);
        return box * shape * instance;
    }
}

public sealed class SceneDescription
{
    public SceneDescription(uint territoryId, uint contentFinderConditionId,
        IEnumerable<uint> activeFestivalIds, IEnumerable<SceneInstance> instances)
    {
        TerritoryId = territoryId;
        ContentFinderConditionId = contentFinderConditionId;
        ActiveFestivalIds = [.. activeFestivalIds];
        Instances = [.. instances];
    }

    public uint TerritoryId { get; }
    public uint ContentFinderConditionId { get; }
    public ImmutableArray<uint> ActiveFestivalIds { get; }
    public ImmutableArray<SceneInstance> Instances { get; }

    public ulong ComputeHash()
    {
        ulong hash = 14695981039346656037;
        void Byte(byte value) { hash ^= value; hash *= 1099511628211; }
        void U32(uint value) { for (var i = 0; i < 4; i++) Byte((byte)(value >> (i * 8))); }
        void U64(ulong value) { for (var i = 0; i < 8; i++) Byte((byte)(value >> (i * 8))); }
        void Float(float value) => U32(BitConverter.SingleToUInt32Bits(value));
        U32(TerritoryId);
        U32(ContentFinderConditionId);
        U32((uint)ActiveFestivalIds.Length);
        foreach (var festival in ActiveFestivalIds) U32(festival);
        U32((uint)Instances.Length);
        foreach (var item in Instances)
        {
            U64(item.Key);
            U32((uint)item.Kind);
            var path = Encoding.UTF8.GetBytes(item.Path);
            U32((uint)path.Length);
            foreach (var value in path) Byte(value);
            Byte(item.Moving ? (byte)1 : (byte)0);
            var m = item.Moving ? Matrix4x4.Identity : item.LayoutTransform ?? item.Transform;
            Float(m.M11); Float(m.M12); Float(m.M13); Float(m.M14);
            Float(m.M21); Float(m.M22); Float(m.M23); Float(m.M24);
            Float(m.M31); Float(m.M32); Float(m.M33); Float(m.M34);
            Float(m.M41); Float(m.M42); Float(m.M43); Float(m.M44);
            U64(item.Material); U64(item.MaterialMask); U32((uint)item.Source);
        }
        return hash;
    }
}
