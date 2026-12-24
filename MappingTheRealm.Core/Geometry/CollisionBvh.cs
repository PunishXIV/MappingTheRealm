using System.Numerics;
using System.Runtime.Intrinsics;

namespace MappingTheRealm.Geometry;

public interface ITriangleVisitor
{
    bool Visit(int triangle);
}

internal readonly record struct LeafTriangle(Primitives.D Raw, double InverseLength,
    Vector3 A, Vector3 B, Vector3 C, TriangleFlags Flags, bool HasFace, bool Projectable)
{
    public Primitives.NormalData Normal => new(HasFace, Raw, InverseLength);
}

internal interface ILeafTriangleVisitor
{
    bool VisitLeaf(int triangle, in LeafTriangle leaf, in CollisionBvh.Box bounds, int slot);
}

public sealed class CollisionBvh
{
    private const int BinCount = 16;
    private readonly CollisionSoup soup;
    private Node[] nodes;
    private int nodeCount;
    private readonly int[] indices;
    private readonly Box[] leafBounds;
    private readonly LeafTriangle[] leafTriangles;

    private readonly record struct Node(Box Bounds, int Start, int Count);

    internal readonly struct Box(Aabb bounds)
    {
        private readonly Vector128<float> min = bounds.Min.AsVector128(), max = bounds.Max.AsVector128();

        public bool Overlaps(in Box other) =>
            (Vector128.LessThanOrEqual(min, other.max) & Vector128.GreaterThanOrEqual(max, other.min)).ExtractMostSignificantBits() == 0b1111;

        internal bool Overlaps(in Ray ray)
        {
            var lo = min - ray.Origin;
            var hi = max - ray.Origin;
            var outside = Vector128.GreaterThan(lo, Vector128<float>.Zero) | Vector128.LessThan(hi, Vector128<float>.Zero);
            if ((outside & ray.Parallel).ExtractMostSignificantBits() != 0) return false;
            lo *= ray.Inverse;
            hi *= ray.Inverse;
            var entry = Vector128.ConditionalSelect(ray.Parallel, Vector128.Create(float.NegativeInfinity), Vector128.Min(lo, hi));
            var exit = Vector128.ConditionalSelect(ray.Parallel, Vector128.Create(float.PositiveInfinity), Vector128.Max(lo, hi));
            var first = MathF.Max(0, MathF.Max(entry.GetElement(0), MathF.Max(entry.GetElement(1), entry.GetElement(2))));
            var last = MathF.Min(ray.Length, MathF.Min(exit.GetElement(0), MathF.Min(exit.GetElement(1), exit.GetElement(2))));
            return first <= last + 0.0001f;
        }

        public Aabb Bounds => new(new(min.GetElement(0), min.GetElement(1), min.GetElement(2)),
            new(max.GetElement(0), max.GetElement(1), max.GetElement(2)));
    }

    internal readonly struct Ray(Vector3 origin, Vector3 direction, float length)
    {
        internal readonly Vector128<float> Origin = origin.AsVector128();
        internal readonly Vector128<float> Parallel = Vector128.Equals(direction.AsVector128(), Vector128<float>.Zero);
        internal readonly Vector128<float> Inverse = Vector128.Create(1f) / direction.AsVector128();
        internal readonly float Length = length;
    }

    private struct Bin
    {
        public Aabb Bounds;
        public int Count;
    }

    public CollisionBvh(CollisionSoup soup)
    {
        this.soup = soup ?? throw new ArgumentNullException(nameof(soup));
        indices = new int[soup.Count];
        var centroids = new Vector3[soup.Count];
        for (var i = 0; i < indices.Length; i++)
        {
            indices[i] = i;
            centroids[i] = soup.TriangleBounds[i].Center;
        }
        nodes = new Node[Math.Max(1, soup.Count / 2)];
        if (soup.Count > 0) Build(0, soup.Count, 0, centroids);
        leafBounds = new Box[indices.Length];
        leafTriangles = new LeafTriangle[indices.Length];
        for (var i = 0; i < indices.Length; i++)
        {
            var triangle = indices[i];
            leafBounds[i] = new(soup.TriangleBounds[triangle]);
            var normal = Primitives.NormalData.From(soup.A[triangle], soup.B[triangle], soup.C[triangle]);
            leafTriangles[i] = new(normal.Raw, normal.InverseLength, soup.A[triangle], soup.B[triangle],
                soup.C[triangle], soup.Flags[triangle], normal.HasFace, CanProject(soup.TriangleBounds[triangle], normal));
        }
    }

    private static bool CanProject(Aabb box, Primitives.NormalData normal)
    {
        var size = box.Max - box.Min;
        var extent = MathF.Max(size.X, MathF.Max(size.Y, size.Z));
        var square = (double)extent * extent;
        return extent <= 256 && normal.Raw.LengthSquared > 1e-8 * square * square;
    }

    public ReadOnlySpan<int> TriangleIndices => indices;
    public int NodeCount => nodeCount;

    private void Build(int start, int count, int depth, Vector3[] centroids)
    {
        if (nodeCount == nodes.Length)
            Array.Resize(ref nodes, checked(nodes.Length * 2));
        var nodeIndex = nodeCount++;
        System.Diagnostics.Debug.Assert(nodeIndex < nodes.Length);
        var bounds = Aabb.Empty;
        var minCentroid = new Vector3(float.PositiveInfinity);
        var maxCentroid = new Vector3(float.NegativeInfinity);
        for (var i = start; i < start + count; i++)
        {
            var triangle = indices[i];
            bounds = bounds.Union(soup.TriangleBounds[triangle]);
            minCentroid = Vector3.Min(minCentroid, centroids[triangle]);
            maxCentroid = Vector3.Max(maxCentroid, centroids[triangle]);
        }
        if (count <= 8)
        {
            nodes[nodeIndex] = new(new(bounds), start, count);
            return;
        }

        var bestAxis = -1;
        var bestSplit = -1;
        var bestCost = double.PositiveInfinity;
        if (depth < 32)
        {
            var spread = maxCentroid - minCentroid;
            var axis = spread.X >= spread.Y && spread.X >= spread.Z ? 0 : spread.Y >= spread.Z ? 1 : 2;
            var lower = Component(minCentroid, axis);
            var extent = Component(maxCentroid, axis) - lower;
            if (extent > 0)
            {
                Span<Bin> bins = stackalloc Bin[BinCount];
                Span<Aabb> rightBounds = stackalloc Aabb[BinCount];
                Span<int> rightCounts = stackalloc int[BinCount];
                for (var bin = 0; bin < BinCount; bin++) bins[bin].Bounds = Aabb.Empty;
                for (var i = start; i < start + count; i++)
                {
                    var triangle = indices[i];
                    var bin = BinOf(Component(centroids[triangle], axis), lower, extent);
                    bins[bin].Count++;
                    bins[bin].Bounds = bins[bin].Bounds.Union(soup.TriangleBounds[triangle]);
                }
                var suffixBounds = Aabb.Empty;
                var suffixCount = 0;
                for (var bin = BinCount - 1; bin >= 0; bin--)
                {
                    suffixBounds = suffixBounds.Union(bins[bin].Bounds);
                    suffixCount += bins[bin].Count;
                    rightBounds[bin] = suffixBounds;
                    rightCounts[bin] = suffixCount;
                }
                var prefixBounds = Aabb.Empty;
                var prefixCount = 0;
                for (var bin = 0; bin < BinCount - 1; bin++)
                {
                    prefixBounds = prefixBounds.Union(bins[bin].Bounds);
                    prefixCount += bins[bin].Count;
                    var rightCount = rightCounts[bin + 1];
                    if (prefixCount == 0 || rightCount == 0) continue;
                    var cost = prefixCount * SurfaceArea(prefixBounds) + rightCount * SurfaceArea(rightBounds[bin + 1]);
                    if (cost >= bestCost) continue;
                    bestCost = cost;
                    bestAxis = axis;
                    bestSplit = bin;
                }
            }
        }

        var middle = start;
        if (bestAxis >= 0)
        {
            var lower = Component(minCentroid, bestAxis);
            var extent = Component(maxCentroid, bestAxis) - lower;
            var end = start + count - 1;
            while (middle <= end)
            {
                if (BinOf(Component(centroids[indices[middle]], bestAxis), lower, extent) <= bestSplit)
                    middle++;
                else
                {
                    (indices[middle], indices[end]) = (indices[end], indices[middle]);
                    end--;
                }
            }
        }
        if (middle == start || middle == start + count) middle = start + count / 2;
        Build(start, middle - start, depth + 1, centroids);
        Build(middle, start + count - middle, depth + 1, centroids);
        nodes[nodeIndex] = new(new(bounds), nodeCount, 0);
    }

    private static float Component(Vector3 vector, int axis) => axis == 0 ? vector.X : axis == 1 ? vector.Y : vector.Z;
    private static int BinOf(float value, float lower, float extent) =>
        Math.Clamp((int)((value - lower) * (BinCount / extent)), 0, BinCount - 1);

    private static double SurfaceArea(Aabb bounds)
    {
        var size = bounds.Max - bounds.Min;
        return 2.0 * ((double)size.X * size.Y + (double)size.Y * size.Z + (double)size.Z * size.X);
    }

    public void Overlap<TVisitor>(Aabb box, ref TVisitor visitor) where TVisitor : struct, ITriangleVisitor
    {
        var query = new Box(box);
        var current = 0;
        while (current < nodeCount)
        {
            ref readonly var node = ref nodes[current++];
            if (!node.Bounds.Overlaps(query))
            {
                if (node.Count == 0) current = node.Start;
                continue;
            }
            if (node.Count != 0)
            {
                for (var i = node.Start; i < node.Start + node.Count; i++)
                    if (leafBounds[i].Overlaps(query) && !visitor.Visit(indices[i])) return;
            }
        }
    }

    private readonly struct SweepBounds
    {
        private readonly Vector256<float> min, max;

        private static Vector256<float> Project(Vector3 a) =>
            Vector256.Create(a.X, a.Y, a.Z, a.X + a.Z, a.X - a.Z, a.X + a.Y, a.X - a.Y, a.Y + a.Z);

        internal SweepBounds(in LeafTriangle leaf, in Box bounds)
        {
            var box = bounds.Bounds;
            if (!leaf.Projectable)
            {
                min = Vector256.Create(box.Min.AsVector128().WithElement(3, float.NegativeInfinity), Vector128.Create(float.NegativeInfinity));
                max = Vector256.Create(box.Max.AsVector128().WithElement(3, float.PositiveInfinity), Vector128.Create(float.PositiveInfinity));
                return;
            }

            var a = Project(leaf.A);
            var b = Project(leaf.B);
            var c = Project(leaf.C);
            var margin = Vector256.Create(0, 0, 0, .01f, .01f, .01f, .01f, .01f);
            min = Vector256.Min(a, Vector256.Min(b, c)) - margin;
            max = Vector256.Max(a, Vector256.Max(b, c)) + margin;
        }

        internal SweepBounds(Aabb box, float radius)
        {
            var a = box.Min;
            var b = box.Max;
            var inset = Vector256.Create(0, 0, 0, .5f, .5f, .5f, .5f, .5f) * radius;
            min = Vector256.Create(a.X, a.Y, a.Z, a.X + a.Z, a.X - b.Z, a.X + a.Y, a.X - b.Y, a.Y + a.Z) + inset;
            max = Vector256.Create(b.X, b.Y, b.Z, b.X + b.Z, b.X - a.Z, b.X + b.Y, b.X - a.Y, b.Y + b.Z) - inset;
        }

        internal bool Overlaps(in SweepBounds other) =>
            (Vector256.GreaterThanOrEqual(other.max, min) & Vector256.LessThanOrEqual(other.min, max)).ExtractMostSignificantBits() == 255;
    }

    internal sealed class LeafWindow(CollisionBvh tree)
    {
        private readonly int[] slots = new int[64];
        private SweepBounds[]? projections;
        private bool useDiagonals;
        private Aabb region = Aabb.Empty;
        private int count;

        private struct Collect(int[] slots, SweepBounds[]? projected) : ILeafTriangleVisitor
        {
            public int Count;
            public bool VisitLeaf(int triangle, in LeafTriangle leaf, in Box bounds, int slot)
            {
                if (projected != null) projected[Count] = new(leaf, bounds);
                slots[Count++] = slot;
                return Count < slots.Length;
            }
        }

        public void Query<TVisitor>(Aabb box, ref TVisitor visitor, float radius = 0) where TVisitor : struct, ILeafTriangleVisitor
        {
            if (!region.Contains(box.Min) || !region.Contains(box.Max))
            {
                const float margin = 0.4f;
                region = new(box.Min - new Vector3(margin, 1.55f, margin), box.Max + new Vector3(margin, 1, margin));
                if (Vector256.IsHardwareAccelerated && radius > 0) projections ??= new SweepBounds[64];
                useDiagonals = projections != null && Vector3.GreaterThanOrEqualAll(region.Min, new(-4096))
                    && Vector3.LessThanOrEqualAll(region.Max, new(4096));
                var collect = new Collect(slots, useDiagonals ? projections : null);
                tree.OverlapLeaves(region, ref collect);
                count = collect.Count;
            }
            if (count == slots.Length)
            {
                tree.OverlapLeaves(box, ref visitor);
                return;
            }
            if (useDiagonals && radius is >= .25f and <= 2)
            {
                var sweep = new SweepBounds(box, radius);
                var boxes = projections.AsSpan(0, count);
                for (var j = 0; j < boxes.Length; j++)
                {
                    if (!boxes[j].Overlaps(sweep)) continue;
                    var i = slots[j];
                    if (!visitor.VisitLeaf(tree.indices[i], in tree.leafTriangles[i], in tree.leafBounds[i], i)) return;
                }
                return;
            }
            var query = new Box(box);
            for (var j = 0; j < count; j++)
            {
                var i = slots[j];
                if (tree.leafBounds[i].Overlaps(query) && !visitor.VisitLeaf(tree.indices[i], in tree.leafTriangles[i], in tree.leafBounds[i], i)) return;
            }
        }
    }

    internal void OverlapLeaves<TVisitor>(Aabb box, ref TVisitor visitor) where TVisitor : struct, ILeafTriangleVisitor
    {
        var query = new Box(box);
        var current = 0;
        while (current < nodeCount)
        {
            ref readonly var node = ref nodes[current++];
            if (!node.Bounds.Overlaps(query))
            {
                if (node.Count == 0) current = node.Start;
                continue;
            }
            if (node.Count != 0)
            {
                for (var i = node.Start; i < node.Start + node.Count; i++)
                    if (leafBounds[i].Overlaps(query) && !visitor.VisitLeaf(indices[i], in leafTriangles[i], in leafBounds[i], i)) return;
            }
        }
    }

    public void Column<TVisitor>(float x, float z, float yMin, float yMax, ref TVisitor visitor)
        where TVisitor : struct, ITriangleVisitor =>
        Overlap(new Aabb(new Vector3(x, yMin, z), new Vector3(x, yMax, z)), ref visitor);

    internal void OverlapRay<TVisitor>(Vector3 origin, Vector3 direction, float length, ref TVisitor visitor)
        where TVisitor : struct, ITriangleVisitor
    {
        var ray = new Ray(origin, direction, length);
        var current = 0;
        while (current < nodeCount)
        {
            ref readonly var node = ref nodes[current++];
            if (!node.Bounds.Overlaps(ray))
            {
                if (node.Count == 0) current = node.Start;
                continue;
            }
            for (var i = node.Start; i < node.Start + node.Count; i++)
                if (leafBounds[i].Overlaps(ray) && !visitor.Visit(indices[i])) return;
        }
    }

    public void Sphere<TVisitor>(Vector3 center, float radius, ref TVisitor visitor)
        where TVisitor : struct, ITriangleVisitor
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        Overlap(new Aabb(center - new Vector3(radius), center + new Vector3(radius)), ref visitor);
    }

    public void Capsule<TVisitor>(Vector3 a, Vector3 b, float radius, ref TVisitor visitor)
        where TVisitor : struct, ITriangleVisitor
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        Overlap(new Aabb(Vector3.Min(a, b), Vector3.Max(a, b)).Expand(radius), ref visitor);
    }
}
