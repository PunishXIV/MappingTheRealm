using System.Numerics;

namespace MappingTheRealm.Geometry;

public sealed class BodyQueries
{
    private const double BarycentricSlack = 1e-4;
    private const float HeightMerge = 0.001f;

    private readonly CollisionSoup soup;
    private readonly CollisionBvh bvh;
    private readonly BodyParams body;
    private readonly bool useLeafData;

    public CollisionSoup Soup => soup;
    internal BodyParams Parameters => body;

    public BodyQueries(CollisionSoup soup, CollisionBvh bvh, BodyParams body) : this(soup, bvh, body, true) { }

    internal BodyQueries(CollisionSoup soup, CollisionBvh bvh, BodyParams body, bool useLeafData)
    {
        this.soup = soup ?? throw new ArgumentNullException(nameof(soup));
        this.bvh = bvh ?? throw new ArgumentNullException(nameof(bvh));
        this.body = body ?? throw new ArgumentNullException(nameof(body));
        this.useLeafData = useLeafData;
    }

    private CollisionBvh.LeafWindow? window;
    internal BodyQueries ForReplay() => useLeafData ? new(soup, bvh, body) { window = new(bvh) } : this;

    private void OverlapLeaves<TVisitor>(Aabb box, ref TVisitor visitor, float radius = 0) where TVisitor : struct, ILeafTriangleVisitor
    {
        if (window is null) bvh.OverlapLeaves(box, ref visitor);
        else window.Query(box, ref visitor, radius);
    }

    private Vector3 Center(Vector3 feet) => feet + new Vector3(0, body.CenterHeight, 0);

    private static double Side(Vector3 p, Vector3 a, in Primitives.NormalData normal)
    {
        var n = normal.Raw;
        return n.X * ((double)p.X - a.X)
            + n.Y * ((double)p.Y - a.Y)
            + n.Z * ((double)p.Z - a.Z);
    }

    private static double Along(Vector3 d, Vector3 a, in Primitives.NormalData normal) =>
        Side(a + d, a, normal);

    private static bool SweepIgnored(TriangleFlags flags, Vector3 a, in Primitives.NormalData normal, Vector3 c0, Vector3 c1)
    {
        if ((flags & TriangleFlags.OneSided) == 0) return false;
        var d = c1 - c0;
        return d != Vector3.Zero && Along(d, a, normal) >= 0;
    }

    private enum HeightPick { Nearest, Highest, Any }

    private struct HeightVisitor(CollisionSoup soup, float x, float z, float yMin, float yMax,
        List<float>? list, float target, HeightPick mode) : ITriangleVisitor, ILeafTriangleVisitor
    {
        public bool Found;
        public float Best;
        public int BestTriangle;

        public bool VisitLeaf(int i, in LeafTriangle leaf, in CollisionBvh.Box bounds, int slot) => Visit(i);

        public bool Visit(int i)
        {
            if ((soup.Flags[i] & TriangleFlags.Walkable) == 0) return true;
            if (!Height(soup.A[i], soup.B[i], soup.C[i], x, z, out var y) || y < yMin || y > yMax) return true;
            if (list != null) list.Add(y);
            else if (!Found || (mode == HeightPick.Nearest ? MathF.Abs(y - target) < MathF.Abs(Best - target) : y > Best))
            {
                Found = true;
                Best = y;
                BestTriangle = i;
                if (mode == HeightPick.Any) return false;
            }
            return true;
        }
    }

    private static bool Height(Vector3 a, Vector3 b, Vector3 c, float x, float z, out float y)
    {
        y = 0;
        double ax = a.X, az = a.Z, bx = b.X, bz = b.Z, cx = c.X, cz = c.Z;
        var whole = Area2(ax, az, bx, bz, cx, cz);
        var n = Vector3.Cross(b - a, c - a);
        if (Math.Abs(whole) < 1e-6 * n.Length()) return false;
        var wa = Area2(x, z, bx, bz, cx, cz) / whole;
        var wb = Area2(ax, az, x, z, cx, cz) / whole;
        var wc = 1 - wa - wb;
        if (wa < -BarycentricSlack || wb < -BarycentricSlack || wc < -BarycentricSlack) return false;
        y = (float)(wa * a.Y + wb * b.Y + wc * c.Y);
        return true;
    }

    private static double Area2(double px, double pz, double qx, double qz, double rx, double rz)
        => (qx - px) * (rz - pz) - (qz - pz) * (rx - px);

    public const float FringeSag = 0.15f;
    public const float BroadThreshold = 1.01f;

    public bool HeldPastEdge(Vector3 feet, List<float> scratch, out float height)
        => HeldPastEdgeCore(feet, scratch, out height, false);

    public bool HeldPastEdgeWithoutSteep(Vector3 feet, List<float> scratch, out float height)
        => HeldPastEdgeCore(feet, scratch, out height, true);

    private bool HeldPastEdgeCore(Vector3 feet, List<float> scratch, out float height, bool allowSteep)
    {
        if (!GroundSpherePlane(feet with { Y = feet.Y + 0.02f }, FringeSag + 0.02f, out height, out var triangle) ||
            MathF.Abs(height - feet.Y) > 0.1f ||
            (!allowSteep && SlidesPastEdge(feet, height, TriangleNormal(triangle))))
            return false;
        Supports(feet.X, feet.Z, height - BroadThreshold, height + body.StepHeight, scratch);
        return scratch.Count == 0;
    }

    public const float MinHoldNormalY = 0.819f;

    public static bool TooSteepToHold(Vector3 normal) => normal.Y < MinHoldNormalY;

    public bool SlidesPastEdge(Vector3 feet, float plane, Vector3 normal) =>
        TooSteepToHold(normal) && !AnyFace(feet.X, feet.Z, plane - BroadThreshold, MathF.Max(feet.Y, plane));

    private void VisitColumn(float x, float z, float yMin, float yMax, ref HeightVisitor visitor)
    {
        if (window is null) bvh.Column(x, z, yMin, yMax, ref visitor);
        else window.Query(new(new(x, yMin, z), new(x, yMax, z)), ref visitor);
    }

    internal bool HasSupport(float x, float z, float yMin, float yMax)
    {
        var visitor = new HeightVisitor(soup, x, z, yMin, yMax, null, 0, HeightPick.Any);
        VisitColumn(x, z, yMin, yMax, ref visitor);
        return visitor.Found;
    }

    public void Supports(float x, float z, float yMin, float yMax, List<float> heights)
    {
        ArgumentNullException.ThrowIfNull(heights);
        heights.Clear();
        var visitor = new HeightVisitor(soup, x, z, yMin, yMax, heights, 0, HeightPick.Nearest);
        VisitColumn(x, z, yMin, yMax, ref visitor);
        if (heights.Count < 2) return;
        heights.Sort();
        var n = 0;
        for (var i = 0; i < heights.Count; i++)
            if (n == 0 || heights[i] - heights[n - 1] > HeightMerge) heights[n++] = heights[i];
        heights.RemoveRange(n, heights.Count - n);
    }

    private struct WalkableVisitor(CollisionSoup soup) : ITriangleVisitor
    {
        public bool Found;

        public bool Visit(int i)
        {
            Found = (soup.Flags[i] & TriangleFlags.Walkable) != 0;
            return !Found;
        }
    }

    public bool AnyWalkable(Aabb box)
    {
        var visitor = new WalkableVisitor(soup);
        bvh.Overlap(box, ref visitor);
        return visitor.Found;
    }

    private struct ThinVisitor(CollisionSoup soup, float width, List<(Vector3 A, Vector3 B, Vector3 C)> found) : ITriangleVisitor
    {
        public bool Visit(int i)
        {
            if ((soup.Flags[i] & TriangleFlags.Walkable) == 0)
                return true;
            Vector2 a = new(soup.A[i].X, soup.A[i].Z), b = new(soup.B[i].X, soup.B[i].Z), c = new(soup.C[i].X, soup.C[i].Z);
            var twiceArea = MathF.Abs((b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X));
            var longest = MathF.Max(Vector2.Distance(a, b), MathF.Max(Vector2.Distance(b, c), Vector2.Distance(c, a)));
            if (longest > 0 && twiceArea / longest < width)
                found.Add((soup.A[i], soup.B[i], soup.C[i]));
            return true;
        }
    }

    public void ThinWalkable(Aabb box, float width, List<(Vector3 A, Vector3 B, Vector3 C)> found)
    {
        ArgumentNullException.ThrowIfNull(found);
        found.Clear();
        var visitor = new ThinVisitor(soup, width, found);
        bvh.Overlap(box, ref visitor);
    }

    private struct FaceVisitor(CollisionSoup soup, float x, float z, float yMin, float yMax) : ITriangleVisitor
    {
        public bool Found;

        public bool Visit(int i)
        {
            Found = Height(soup.A[i], soup.B[i], soup.C[i], x, z, out var y) && y >= yMin && y <= yMax;
            return !Found;
        }
    }

    public bool AnyFace(float x, float z, float yMin, float yMax)
    {
        var visitor = new FaceVisitor(soup, x, z, yMin, yMax);
        bvh.Column(x, z, yMin, yMax, ref visitor);
        return visitor.Found;
    }

    private struct BackFaceVisitor(CollisionSoup soup, Vector3 c0, Vector3 c1) : ITriangleVisitor, ILeafTriangleVisitor
    {
        public bool Found;

        public bool Visit(int i)
        {
            if ((soup.Flags[i] & TriangleFlags.OneSided) == 0) return true;
            Vector3 a = soup.A[i], b = soup.B[i], c = soup.C[i];
            var normal = Primitives.NormalData.From(a, b, c);
            return VisitCore(a, b, c, normal);
        }

        public bool VisitLeaf(int i, in LeafTriangle leaf, in CollisionBvh.Box bounds, int slot) =>
            (leaf.Flags & TriangleFlags.OneSided) == 0 || VisitCore(leaf.A, leaf.B, leaf.C, leaf.Normal);

        private bool VisitCore(Vector3 a, Vector3 b, Vector3 c, in Primitives.NormalData normal)
        {
            double s0 = Side(c0, a, normal), s1 = Side(c1, a, normal);
            if (s0 >= 0 || s1 <= 0) return true;
            var t = s0 / (s0 - s1);
            double qx = c0.X + (c1.X - c0.X) * t, qy = c0.Y + (c1.Y - c0.Y) * t, qz = c0.Z + (c1.Z - c0.Z) * t;
            double nx = normal.Raw.X, ny = normal.Raw.Y, nz = normal.Raw.Z;
            bool Inner(Vector3 p, Vector3 q)
            {
                double ex = (double)q.X - p.X, ey = (double)q.Y - p.Y, ez = (double)q.Z - p.Z;
                double wx = qx - p.X, wy = qy - p.Y, wz = qz - p.Z;
                return (ey * wz - ez * wy) * nx + (ez * wx - ex * wz) * ny + (ex * wy - ey * wx) * nz >= 0;
            }
            Found = Inner(a, b) && Inner(b, c) && Inner(c, a);
            return !Found;
        }
    }

    public bool CrossesBackFace(Vector3 fromFeet, Vector3 toFeet)
    {
        Vector3 c0 = Center(fromFeet), c1 = Center(toFeet);
        var visitor = new BackFaceVisitor(soup, c0, c1);
        if (useLeafData) OverlapLeaves(new Aabb(Vector3.Min(c0, c1), Vector3.Max(c0, c1)), ref visitor);
        else bvh.Capsule(c0, c1, 0, ref visitor);
        return visitor.Found;
    }

    public bool NearestSupport(Vector3 p, float tolerance, out float height) => Pick(p, tolerance, HeightPick.Nearest, out height);

    public bool HighestSupport(Vector3 p, float tolerance, out float height) => Pick(p, tolerance, HeightPick.Highest, out height);

    private bool Pick(Vector3 p, float tolerance, HeightPick mode, out float height)
    {
        var visitor = new HeightVisitor(soup, p.X, p.Z, p.Y - tolerance, p.Y + tolerance, null, p.Y, mode);
        VisitColumn(p.X, p.Z, p.Y - tolerance, p.Y + tolerance, ref visitor);
        height = visitor.Best;
        return visitor.Found;
    }

    private struct ClearVisitor(CollisionSoup soup, Vector3 center, float radius) : ITriangleVisitor, ILeafTriangleVisitor
    {
        public bool Blocked;

        public bool Visit(int i)
        {
            if (!Primitives.SphereTriangleOverlap(center, radius, soup.A[i], soup.B[i], soup.C[i])) return true;
            Blocked = true;
            return false;
        }

        public bool VisitLeaf(int i, in LeafTriangle leaf, in CollisionBvh.Box bounds, int slot)
        {
            if (!Primitives.SphereTriangleOverlap(center, radius, leaf.A, leaf.B, leaf.C, leaf.Normal)) return true;
            Blocked = true;
            return false;
        }
    }

    public bool Clear(Vector3 feet, float padding = 0)
    {
        if (soup.Limits is { } limits && !limits.Allows(feet)) return false;
        var center = Center(feet);
        var radius = body.Radius + padding;
        var visitor = new ClearVisitor(soup, center, radius);
        if (useLeafData)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(radius);
            OverlapLeaves(new Aabb(center - new Vector3(radius), center + new Vector3(radius)), ref visitor, radius);
        }
        else bvh.Sphere(center, radius, ref visitor);
        return !visitor.Blocked;
    }

    private struct SweepVisitor(BodyQueries q, Vector3 c0, Vector3 c1, float radius, bool first) : ITriangleVisitor, ILeafTriangleVisitor
    {
        private const double TieT = 1e-4;
        public bool SkipNormal;
        public bool WalkableOnly;
        public bool LowestPlane;
        public bool IgnoreHigherPlanes;
        public Vector3 Feet;
        public readonly Vector3 Start => c0;
        public readonly Vector3 End => c1;
        public bool Hit;
        public double T;
        public Vector3 Normal;
        public int Triangle;

        public bool Visit(int i)
        {
            var soup = q.soup;
            return VisitCore(i, soup.A[i], soup.B[i], soup.C[i],
                Primitives.NormalData.From(soup.A[i], soup.B[i], soup.C[i]), soup.Flags[i], default);
        }

        public bool VisitLeaf(int i, in LeafTriangle leaf, in CollisionBvh.Box bounds, int slot) =>
            VisitCore(i, leaf.A, leaf.B, leaf.C, leaf.Normal, leaf.Flags, first ? bounds.Bounds : default);

        private bool VisitCore(int i, Vector3 a, Vector3 b, Vector3 c, in Primitives.NormalData triangleNormal,
            TriangleFlags flags, Aabb bounds)
        {
            if (WalkableOnly && (flags & TriangleFlags.Walkable) == 0) return true;
            if (SweepIgnored(flags, a, triangleNormal, c0, c1)) return true;
            if (Hit && !LowestPlane && T - TieT < 0) return false;
            if (!first)
            {
                if (!Primitives.SegmentTriangleWithin(c0, c1, radius, a, b, c, triangleNormal)) return true;
                Hit = true;
                return false;
            }
            if (!Primitives.SweptSphereTriangle(c0, c1, radius, a, b, c, triangleNormal, out var t, out var normal,
                Hit ? (LowestPlane ? T + TieT : T - TieT) : double.PositiveInfinity, q.useLeafData, bounds, !SkipNormal)) return true;
            if (IgnoreHigherPlanes && q.PlaneHeight(i, Feet) > Feet.Y) return true;
            if (!Hit || t < T - TieT || (LowestPlane && t <= T + TieT && q.PlaneHeight(i, Feet) < q.PlaneHeight(Triangle, Feet)))
            {
                Hit = true;
                T = t;
                Normal = normal;
                Triangle = i;
            }
            return true;
        }
    }

    private struct TwoSphereVisitor(BodyQueries q, Vector3 c0, Vector3 c1, Vector3 drop, float radius) : ITriangleVisitor, ILeafTriangleVisitor
    {
        public bool Hit;

        public bool Visit(int i)
        {
            var soup = q.soup;
            return VisitCore(soup.A[i], soup.B[i], soup.C[i],
                Primitives.NormalData.From(soup.A[i], soup.B[i], soup.C[i]), soup.Flags[i]);
        }

        public bool VisitLeaf(int i, in LeafTriangle leaf, in CollisionBvh.Box bounds, int slot) =>
            VisitCore(leaf.A, leaf.B, leaf.C, leaf.Normal, leaf.Flags);

        private bool VisitCore(Vector3 a, Vector3 b, Vector3 c, in Primitives.NormalData normal, TriangleFlags flags)
        {
            if ((!SweepIgnored(flags, a, normal, c0, c1) && Primitives.SegmentTriangleWithin(c0, c1, radius, a, b, c, normal))
                || (!SweepIgnored(flags, a, normal, c0 - drop, c1 - drop) && Primitives.SegmentTriangleWithin(c0 - drop, c1 - drop, radius, a, b, c, normal)))
            {
                Hit = true;
                return false;
            }
            return true;
        }
    }

    public bool SweepClearWithGround(Vector3 fromFeet, Vector3 toFeet)
    {
        Vector3 c0 = Center(fromFeet), c1 = Center(toFeet);
        var drop = new Vector3(0, body.CenterHeight - body.Radius, 0);
        var visitor = new TwoSphereVisitor(this, c0, c1, drop, body.Radius);
        var box = new Aabb(Vector3.Min(c0, c1) - drop, Vector3.Max(c0, c1)).Expand(body.Radius);
        if (useLeafData) OverlapLeaves(box, ref visitor, drop.Y >= 0 ? body.Radius : 0);
        else bvh.Overlap(box, ref visitor);
        return !visitor.Hit;
    }

    public bool SweepClear(Vector3 fromFeet, Vector3 toFeet, float padding = 0)
    {
        Vector3 c0 = Center(fromFeet), c1 = Center(toFeet);
        var radius = body.Radius + padding;
        var visitor = new SweepVisitor(this, c0, c1, radius, false);
        if (useLeafData)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(radius);
            OverlapLeaves(new Aabb(Vector3.Min(c0, c1), Vector3.Max(c0, c1)).Expand(radius), ref visitor, radius);
        }
        else bvh.Capsule(c0, c1, radius, ref visitor);
        return !visitor.Hit;
    }

    public bool GroundSphereSupport(Vector3 feet, float reach, out float height) => GroundSpherePlane(feet, reach, out height, out _);

    public bool GroundSphereSupport(Vector3 feet, float reach, out float height, out Vector3 contact) =>
        GroundSphereSupport(feet, reach, out height, out contact, out _);

    public bool GroundSphereSupport(Vector3 feet, float reach, out float height, out Vector3 contact, out Vector3 normal)
    {
        GroundSphereHit(feet, reach, out var visitor);
        (height, contact, normal) = (0, default, default);
        if (!visitor.Hit) return false;
        var i = visitor.Triangle;
        contact = Primitives.ClosestPointOnTriangle(Vector3.Lerp(visitor.Start, visitor.End, (float)visitor.T), soup.A[i], soup.B[i], soup.C[i]);
        normal = TriangleNormal(i);
        height = PlaneHeight(i, feet);
        return !float.IsNaN(height);
    }

    internal bool GroundSpherePlane(Vector3 feet, float reach, out float height, out int triangle, bool ignoreHigherPlanes = false)
    {
        GroundSphereHit(feet, reach, out var visitor, ignoreHigherPlanes);
        triangle = visitor.Triangle;
        height = visitor.Hit ? PlaneHeight(triangle, feet) : 0;
        return visitor.Hit && !float.IsNaN(height);
    }

    private void GroundSphereHit(Vector3 feet, float reach, out SweepVisitor visitor, bool ignoreHigherPlanes = false)
    {
        var c0 = feet + new Vector3(0, body.Radius, 0);
        visitor = new SweepVisitor(this, c0, c0 - new Vector3(0, reach, 0), body.Radius, true)
            { SkipNormal = true, WalkableOnly = true, LowestPlane = true, Feet = feet, IgnoreHigherPlanes = ignoreHigherPlanes };
        if (useLeafData)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(body.Radius);
            OverlapLeaves(new Aabb(Vector3.Min(visitor.Start, visitor.End), Vector3.Max(visitor.Start, visitor.End)).Expand(body.Radius), ref visitor, body.Radius);
        }
        else bvh.Capsule(visitor.Start, visitor.End, body.Radius, ref visitor);
    }

    private Vector3 TriangleNormal(int triangle) =>
        Vector3.Normalize(Vector3.Cross(soup.B[triangle] - soup.A[triangle], soup.C[triangle] - soup.A[triangle]));

    public bool HasLandingRoom(Vector3 point)
    {
        bool Supported(Vector3 p) => StandingFace(p, 0.25f, out var flags) && (flags & TriangleFlags.Unlandable) == 0;
        return Supported(point) && Supported(point + Vector3.UnitX * body.Radius) && Supported(point - Vector3.UnitX * body.Radius) &&
            Supported(point + Vector3.UnitZ * body.Radius) && Supported(point - Vector3.UnitZ * body.Radius) && Clear(point);
    }

    public bool StandingFace(Vector3 feet, float tolerance, out TriangleFlags flags)
    {
        var found = StandingTriangle(feet, tolerance, out var triangle);
        flags = found ? soup.Flags[triangle] : TriangleFlags.None;
        return found;
    }

    public bool StandingTriangle(Vector3 feet, float tolerance, out int triangle)
    {
        triangle = -1;
        var support = new HeightVisitor(soup, feet.X, feet.Z, feet.Y - tolerance, feet.Y + tolerance, null, feet.Y, HeightPick.Highest);
        bvh.Column(feet.X, feet.Z, feet.Y - tolerance, feet.Y + tolerance, ref support);
        if (support.Found)
        {
            triangle = support.BestTriangle;
            return true;
        }
        var c0 = feet + new Vector3(0, body.Radius + 0.02f, 0);
        var sphere = new SweepVisitor(this, c0, c0 - new Vector3(0, FringeSag + 0.02f, 0), body.Radius, true)
            { SkipNormal = true, WalkableOnly = true, LowestPlane = true, Feet = feet };
        if (useLeafData)
            OverlapLeaves(new Aabb(Vector3.Min(sphere.Start, sphere.End), Vector3.Max(sphere.Start, sphere.End)).Expand(body.Radius), ref sphere, body.Radius);
        else bvh.Capsule(sphere.Start, sphere.End, body.Radius, ref sphere);
        if (!sphere.Hit || !(MathF.Abs(PlaneHeight(sphere.Triangle, feet) - feet.Y) <= tolerance))
            return false;
        triangle = sphere.Triangle;
        return true;
    }

    private float PlaneHeight(int i, Vector3 p)
    {
        var n = Vector3.Cross(soup.B[i] - soup.A[i], soup.C[i] - soup.A[i]);
        return MathF.Abs(n.Y) < 1e-6f ? float.NaN : soup.A[i].Y - (n.X * (p.X - soup.A[i].X) + n.Z * (p.Z - soup.A[i].Z)) / n.Y;
    }

    public bool SweepFirstHit(Vector3 fromFeet, Vector3 toFeet, float padding,
        out double t, out Vector3 normal, out int triangle) =>
        SweepFirstHit(fromFeet, toFeet, padding, out t, out normal, out triangle, skipNormal: false);

    internal bool SweepFirstHit(Vector3 fromFeet, Vector3 toFeet, float padding,
        out double t, out Vector3 normal, out int triangle, bool skipNormal)
    {
        Vector3 c0 = Center(fromFeet), c1 = Center(toFeet);
        var radius = body.Radius + padding;
        var visitor = new SweepVisitor(this, c0, c1, radius, true) { SkipNormal = skipNormal };
        if (useLeafData)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(radius);
            OverlapLeaves(new Aabb(Vector3.Min(c0, c1), Vector3.Max(c0, c1)).Expand(radius), ref visitor, radius);
        }
        else bvh.Capsule(c0, c1, radius, ref visitor);
        t = visitor.T;
        normal = visitor.Normal;
        triangle = visitor.Hit ? visitor.Triangle : -1;
        return visitor.Hit;
    }

    private struct RayVisitor(CollisionSoup soup, Vector3 origin, Vector3 dir, float maxDistance,
        bool frontFacesOnly = false, ulong requiredMaterial = 0) : ITriangleVisitor
    {
        public double T = double.MaxValue;
        public int Triangle = -1;
        public bool BackFace;

        public bool Visit(int i)
        {
            if (requiredMaterial != 0 && (soup.Material[i] & requiredMaterial) != requiredMaterial) return true;
            Vector3 a = soup.A[i], b = soup.B[i], c = soup.C[i];
            double e1x = (double)b.X - a.X, e1y = (double)b.Y - a.Y, e1z = (double)b.Z - a.Z;
            double e2x = (double)c.X - a.X, e2y = (double)c.Y - a.Y, e2z = (double)c.Z - a.Z;
            double px = dir.Y * e2z - dir.Z * e2y, py = dir.Z * e2x - dir.X * e2z, pz = dir.X * e2y - dir.Y * e2x;
            var det = e1x * px + e1y * py + e1z * pz;
            if (Math.Abs(det) < 1e-12) return true;
            if (frontFacesOnly && det < 0 && (soup.Flags[i] & TriangleFlags.OneSided) != 0) return true;
            double tx = (double)origin.X - a.X, ty = (double)origin.Y - a.Y, tz = (double)origin.Z - a.Z;
            var u = (tx * px + ty * py + tz * pz) / det;
            if (u < 0 || u > 1) return true;
            double qx = ty * e1z - tz * e1y, qy = tz * e1x - tx * e1z, qz = tx * e1y - ty * e1x;
            var v = (dir.X * qx + dir.Y * qy + dir.Z * qz) / det;
            if (v < 0 || u + v > 1) return true;
            var t = (e2x * qx + e2y * qy + e2z * qz) / det;
            if (t <= 1e-6 || t > maxDistance || t >= T) return true;
            T = t;
            Triangle = i;
            BackFace = det < 0;
            return true;
        }
    }

    public bool Raycast(Vector3 origin, Vector3 direction, float distance, out float hitDistance, out int triangle,
        ulong requiredMaterial = 0)
    {
        var visitor = new RayVisitor(soup, origin, direction, distance, true, requiredMaterial);
        bvh.OverlapRay(origin, direction, distance, ref visitor);
        hitDistance = (float)visitor.T;
        triangle = visitor.Triangle;
        return triangle >= 0;
    }

    public bool WallBetween(Vector3 fromFeet, Vector3 toFeet)
    {
        var offset = toFeet - fromFeet;
        var distance = offset.Length();
        return distance > 0 && Raycast(Center(fromFeet), offset / distance, distance, out _, out _);
    }

    private static readonly Vector3[] Axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];

    public bool InsideSolid(Vector3 point, float maxDistance = 64)
    {
        var votes = 0;
        foreach (var dir in Axes)
        {
            var visitor = new RayVisitor(soup, point, dir, maxDistance);
            var end = point + dir * maxDistance;
            bvh.Overlap(new Aabb(Vector3.Min(point, end), Vector3.Max(point, end)), ref visitor);
            if (visitor.T < double.MaxValue && visitor.BackFace)
                votes++;
        }
        return votes >= 4;
    }
}
