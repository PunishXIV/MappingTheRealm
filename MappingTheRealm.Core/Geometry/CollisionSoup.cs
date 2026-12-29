using System.Numerics;
using MappingTheRealm.Scene;

namespace MappingTheRealm.Geometry;

#pragma warning disable CA1711
[Flags]
public enum TriangleFlags : byte
{
    None = 0,
    OneSided = 1,
    Analytic = 2,
    Walkable = 4,
    ForceUnwalkable = 8,
    FlyThrough = 16,
    Unlandable = 32,
    Water = 64,
}
#pragma warning restore CA1711

public readonly record struct CollisionTriangle(
    Vector3 A, Vector3 B, Vector3 C, ulong Material, int Instance, TriangleFlags Flags);

public sealed class CollisionSoup
{
    private readonly Vector3[] a, b, c;
    private readonly ulong[] material;
    private readonly int[] instance;
    private readonly TriangleFlags[] flags;
    private readonly Aabb[] triangleBounds;

    private CollisionSoup(Vector3[] a, Vector3[] b, Vector3[] c, ulong[] material,
        int[] instance, TriangleFlags[] flags, Aabb[] triangleBounds, Aabb bounds, ulong materialBits)
    {
        this.a = a;
        this.b = b;
        this.c = c;
        this.material = material;
        this.instance = instance;
        this.flags = flags;
        this.triangleBounds = triangleBounds;
        Bounds = bounds;
        MaterialBits = materialBits;
    }

    internal ulong MaterialBits { get; }
    public GroundLimits? Limits { get; private init; }
    public int Count => a.Length;
    public Aabb Bounds { get; }
    public ReadOnlySpan<Vector3> A => a;
    public ReadOnlySpan<Vector3> B => b;
    public ReadOnlySpan<Vector3> C => c;
    public ReadOnlySpan<ulong> Material => material;
    public ReadOnlySpan<int> Instance => instance;
    public ReadOnlySpan<TriangleFlags> Flags => flags;
    public ReadOnlySpan<Aabb> TriangleBounds => triangleBounds;

    internal CollisionSoup WithLimits(GroundLimits? limits) => limits is null ? this :
        new(a, b, c, material, instance, flags, triangleBounds, Bounds, MaterialBits) { Limits = limits };

    public sealed class Builder
    {
        private readonly List<CollisionTriangle> triangles = [];

        public void Add(Vector3 a, Vector3 b, Vector3 c, ulong material = 0,
            int instance = -1, TriangleFlags flags = TriangleFlags.None) =>
            triangles.Add(new(a, b, c, material, instance, flags));

        public void AddRange(IEnumerable<CollisionTriangle> items) => triangles.AddRange(items);

        public CollisionSoup Build(BodyParams body)
        {
            ArgumentNullException.ThrowIfNull(body);
            var count = 0;
            foreach (var triangle in triangles)
            {
                var (_, lengthSquared) = Normal(in triangle);
                if (!(lengthSquared < 4e-20)) count++;
            }
            var verticesA = new Vector3[count];
            var verticesB = new Vector3[count];
            var verticesC = new Vector3[count];
            var materials = new ulong[count];
            var instances = new int[count];
            var flags = new TriangleFlags[count];
            var bounds = new Aabb[count];
            ulong materialBits = 0;
            var allBounds = Aabb.Empty;
            var cosSlope = body.CosMaxSlope;
            var index = 0;
            foreach (var triangle in triangles)
            {
                var (ny, lengthSquared) = Normal(in triangle);
                if (lengthSquared < 4e-20) continue;
                var classification = triangle.Flags & ~TriangleFlags.Walkable;
                if ((classification & TriangleFlags.ForceUnwalkable) == 0)
                {
                    var upward = (classification & TriangleFlags.OneSided) != 0 ? ny : Math.Abs(ny);
                    if (upward >= cosSlope * Math.Sqrt(lengthSquared))
                        classification |= TriangleFlags.Walkable;
                }
                var box = new Aabb(triangle.A, triangle.A).Encapsulate(triangle.B).Encapsulate(triangle.C);
                verticesA[index] = triangle.A;
                verticesB[index] = triangle.B;
                verticesC[index] = triangle.C;
                materials[index] = triangle.Material;
                materialBits |= triangle.Material;
                instances[index] = triangle.Instance;
                flags[index] = classification;
                bounds[index] = box;
                index++;
                allBounds = allBounds.Union(box);
            }
            return new(verticesA, verticesB, verticesC, materials, instances, flags, bounds, allBounds, materialBits);
        }

        private static (double Y, double LengthSquared) Normal(in CollisionTriangle triangle)
        {
            var ux = (double)triangle.B.X - triangle.A.X;
            var uy = (double)triangle.B.Y - triangle.A.Y;
            var uz = (double)triangle.B.Z - triangle.A.Z;
            var vx = (double)triangle.C.X - triangle.A.X;
            var vy = (double)triangle.C.Y - triangle.A.Y;
            var vz = (double)triangle.C.Z - triangle.A.Z;
            var nx = uy * vz - uz * vy;
            var ny = uz * vx - ux * vz;
            var nz = ux * vy - uy * vx;
            var lengthSquared = nx * nx + ny * ny + nz * nz;
            return (ny, lengthSquared);
        }
    }
}
