using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MappingTheRealm.Geometry;

public static class Primitives
{
    const double DegenerateSin = 1e-9;
    const double Eps = 1e-9;
    const double PlaneMargin = 1 + 1e-9;

    internal readonly record struct D(double X, double Y, double Z)
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static D From(Vector3 v) => new(v.X, v.Y, v.Z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static D operator +(D a, D b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static D operator -(D a, D b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static D operator *(D a, double s) => new(a.X * s, a.Y * s, a.Z * s);
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static double Dot(D a, D b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static D Cross(D a, D b) => new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        public double LengthSquared => Dot(this, this);
    }

    static bool Normal(D a, D b, D c, out D n)
    {
        n = D.Cross(b - a, c - a);
        var l2 = Math.Max((b - a).LengthSquared, Math.Max((c - a).LengthSquared, (c - b).LengthSquared));
        return n.LengthSquared > DegenerateSin * DegenerateSin * l2 * l2;
    }

    internal readonly record struct NormalData(bool HasFace, D Raw, double InverseLength)
    {
        public static NormalData From(Vector3 a, Vector3 b, Vector3 c)
        {
            var hasFace = Normal(D.From(a), D.From(b), D.From(c), out var nRaw);
            return new(hasFace, nRaw, hasFace ? 1 / Math.Sqrt(nRaw.LengthSquared) : 0);
        }
    }

    static D ClosestOnSegment(D p, D a, D b)
    {
        var ab = b - a;
        var l2 = ab.LengthSquared;
        if (l2 <= 0) return a;
        return a + ab * Math.Clamp(D.Dot(p - a, ab) / l2, 0, 1);
    }

    static D Closest(D p, D a, D b, D c)
    {
        var hasFace = Normal(a, b, c, out var n);
        return Closest(p, a, b, c, hasFace, n);
    }

    static D Closest(D p, D a, D b, D c, bool hasFace, D n)
    {
        if (hasFace)
        {
            var proj = p - n * (D.Dot(p - a, n) / n.LengthSquared);
            if (D.Dot(D.Cross(b - a, proj - a), n) >= 0 && D.Dot(D.Cross(c - b, proj - b), n) >= 0
                && D.Dot(D.Cross(a - c, proj - c), n) >= 0)
                return proj;
        }
        var qa = ClosestOnSegment(p, a, b);
        var qb = ClosestOnSegment(p, b, c);
        var qc = ClosestOnSegment(p, c, a);
        var best = qa;
        var bd = (p - qa).LengthSquared;
        var d = (p - qb).LengthSquared;
        if (d < bd) { best = qb; bd = d; }
        d = (p - qc).LengthSquared;
        if (d < bd) best = qc;
        return best;
    }

    public static Vector3 ClosestPointOnTriangle(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        => Closest(D.From(p), D.From(a), D.From(b), D.From(c)).ToVector3();

    public static double PointTriangleDistanceSquared(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        => PointDist2(D.From(p), D.From(a), D.From(b), D.From(c));

    static double PointDist2(D p, D a, D b, D c) => (p - Closest(p, a, b, c)).LengthSquared;
    static double PointDist2(D p, D a, D b, D c, in NormalData normal) =>
        (p - Closest(p, a, b, c, normal.HasFace, normal.Raw)).LengthSquared;

    static double SegSeg2(D p1, D q1, D p2, D q2)
    {
        var d1 = q1 - p1;
        var d2 = q2 - p2;
        var r = p1 - p2;
        var a = d1.LengthSquared;
        var e = d2.LengthSquared;
        var f = D.Dot(d2, r);
        double s, t;
        if (a <= 0 && e <= 0) return r.LengthSquared;
        if (a <= 0)
        {
            s = 0;
            t = Math.Clamp(f / e, 0, 1);
        }
        else
        {
            var cc = D.Dot(d1, r);
            if (e <= 0)
            {
                t = 0;
                s = Math.Clamp(-cc / a, 0, 1);
            }
            else
            {
                var b = D.Dot(d1, d2);
                var denom = a * e - b * b;
                s = denom > 0 ? Math.Clamp((b * f - cc * e) / denom, 0, 1) : 0;
                t = (b * s + f) / e;
                if (t < 0) { t = 0; s = Math.Clamp(-cc / a, 0, 1); }
                else if (t > 1) { t = 1; s = Math.Clamp((b - cc) / a, 0, 1); }
            }
        }
        return ((p1 + d1 * s) - (p2 + d2 * t)).LengthSquared;
    }

    public static double SegmentTriangleDistanceSquared(Vector3 p0, Vector3 p1, Vector3 a, Vector3 b, Vector3 c)
        => SegmentDistance(p0, p1, a, b, c, NormalData.From(a, b, c), 0);

    private static double SegmentDistance(Vector3 p0, Vector3 p1, Vector3 a, Vector3 b, Vector3 c, in NormalData normal, double stopBelow)
    {
        D s0 = D.From(p0), s1 = D.From(p1), ta = D.From(a), tb = D.From(b), tc = D.From(c);

        var n = normal.Raw;
        if (normal.HasFace)
        {
            var h0 = D.Dot(s0 - ta, n);
            var h1 = D.Dot(s1 - ta, n);
            if (!(h0 > 0 && h1 > 0) && !(h0 < 0 && h1 < 0) && h0 != h1)
            {
                var q = s0 + (s1 - s0) * (h0 / (h0 - h1));
                if (D.Dot(D.Cross(tb - ta, q - ta), n) >= 0 && D.Dot(D.Cross(tc - tb, q - tb), n) >= 0
                    && D.Dot(D.Cross(ta - tc, q - tc), n) >= 0)
                    return 0;
            }
        }

        var best = PointDist2(s1, ta, tb, tc, normal);
        if (best < stopBelow) return best;
        best = Math.Min(PointDist2(s0, ta, tb, tc, normal), best);
        if (best < stopBelow) return best;
        best = Math.Min(best, SegSeg2(s0, s1, ta, tb));
        best = Math.Min(best, SegSeg2(s0, s1, tb, tc));
        return Math.Min(best, SegSeg2(s0, s1, tc, ta));
    }

    public static bool SegmentTriangleWithin(Vector3 p0, Vector3 p1, float radius, Vector3 a, Vector3 b, Vector3 c)
        => SegmentTriangleWithin(p0, p1, radius, a, b, c, NormalData.From(a, b, c));

    internal static bool SegmentTriangleWithin(Vector3 p0, Vector3 p1, float radius, Vector3 a, Vector3 b, Vector3 c, in NormalData normal)
    {
        D s0 = D.From(p0), s1 = D.From(p1), ta = D.From(a);
        var r2 = (double)radius * radius;
        var n = normal.Raw;
        if (normal.HasFace)
        {
            var (h0, h1) = (D.Dot(s0 - ta, n), D.Dot(s1 - ta, n));
            var limit2 = r2 * PlaneMargin * PlaneMargin * n.LengthSquared;
            if (((h0 > 0 && h1 > 0) || (h0 < 0 && h1 < 0)) && h0 * h0 > limit2 && h1 * h1 > limit2)
                return false;
        }
        return SegmentDistance(p0, p1, a, b, c, normal, r2) < r2;
    }

    public static bool SphereTriangleOverlap(Vector3 center, float radius, Vector3 a, Vector3 b, Vector3 c)
        => SphereTriangleOverlap(center, radius, a, b, c, NormalData.From(a, b, c));

    internal static bool SphereTriangleOverlap(Vector3 center, float radius, Vector3 a, Vector3 b, Vector3 c, in NormalData normal)
    {
        D p = D.From(center), ta = D.From(a), tb = D.From(b), tc = D.From(c);
        var r2 = (double)radius * radius;
        var n = normal.Raw;
        if (normal.HasFace && D.Dot(p - ta, n) is var s && s * s > r2 * PlaneMargin * PlaneMargin * n.LengthSquared)
            return false;
        return PointDist2(p, ta, tb, tc, normal) < r2;
    }

    static bool Enter(D w, D d, double r, out double t)
    {
        var a = d.LengthSquared;
        var b = D.Dot(w, d);
        var cc = w.LengthSquared - r * r;
        t = 0;
        if (cc <= 0 || b >= 0) return false;
        var disc = b * b - a * cc;
        if (disc < 0) return false;
        t = cc / (-b + Math.Sqrt(disc));
        return true;
    }

    public static bool SweptSphereTriangle(Vector3 c0, Vector3 c1, float radius, Vector3 a, Vector3 b, Vector3 c,
        out double t, out Vector3 normal, double maxT = double.PositiveInfinity)
        => SweptSphereTriangle(c0, c1, radius, a, b, c, NormalData.From(a, b, c), out t, out normal, maxT);

    internal static bool SweptSphereTriangle(Vector3 c0, Vector3 c1, float radius, Vector3 a, Vector3 b, Vector3 c,
        in NormalData triangleNormal, out double t, out Vector3 normal, double maxT = double.PositiveInfinity,
        bool useStartBounds = false, Aabb bounds = default, bool needNormal = true)
    {
        D p0 = D.From(c0), d = D.From(c1) - p0, ta = D.From(a), tb = D.From(b), tc = D.From(c);
        double r = radius;
        var hasFace = triangleNormal.HasFace;
        var nHat = hasFace ? triangleNormal.Raw * triangleNormal.InverseLength : new D(0, 1, 0);
        if (hasFace)
        {
            var start = D.Dot(p0 - ta, nHat);
            var end = start + D.Dot(d, nHat);
            var limit = r * PlaneMargin;
            if ((start > limit && end > limit) || (start < -limit && end < -limit))
            {
                t = 0;
                normal = default;
                return false;
            }
            if (maxT < double.PositiveInfinity)
            {
                var entry = start > r ? (end < start ? (start - r) / (start - end) : double.PositiveInfinity)
                    : start < -r ? (end > start ? (-r - start) / (end - start) : double.PositiveInfinity) : 0;
                if (entry > maxT + 1e-9)
                {
                    t = 0;
                    normal = default;
                    return false;
                }
            }
        }

        var boundsLimit = r * PlaneMargin;
        if (!useStartBounds ||
            p0.X >= bounds.Min.X - boundsLimit && p0.X <= bounds.Max.X + boundsLimit &&
            p0.Y >= bounds.Min.Y - boundsLimit && p0.Y <= bounds.Max.Y + boundsLimit &&
            p0.Z >= bounds.Min.Z - boundsLimit && p0.Z <= bounds.Max.Z + boundsLimit)
        {
            var off = p0 - Closest(p0, ta, tb, tc, hasFace, triangleNormal.Raw);
            var dist2 = off.LengthSquared;
            if (dist2 < r * r)
            {
                t = 0;
                normal = (dist2 > 1e-24 ? off * (1 / Math.Sqrt(dist2)) : nHat).ToVector3();
                return true;
            }
        }

        var best = double.PositiveInfinity;

        if (hasFace)
        {
            var s0 = D.Dot(p0 - ta, nHat);
            var sd = D.Dot(d, nHat);
            if (Math.Abs(s0) >= r && sd != 0 && sd * s0 < 0)
            {
                var target = s0 > 0 ? r : -r;
                var tf = (target - s0) / sd;
                var q = p0 + d * tf - nHat * target;
                var v0 = tb - ta; var v1 = tc - ta; var v2 = q - ta;
                var d00 = D.Dot(v0, v0); var d01 = D.Dot(v0, v1); var d11 = D.Dot(v1, v1);
                var d20 = D.Dot(v2, v0); var d21 = D.Dot(v2, v1);
                var den = d00 * d11 - d01 * d01;
                var v = (d11 * d20 - d01 * d21) / den;
                var w = (d00 * d21 - d01 * d20) / den;
                if (v >= -Eps && w >= -Eps && v + w <= 1 + Eps) best = Math.Max(tf, 0);
            }
        }

        best = Vector256.IsHardwareAccelerated
            ? EdgeHits(ta, tb, tc, p0, d, r, best)
            : ScalarEdgeHits(ta, tb, tc, p0, d, r, best);

        if (best > 1)
        {
            t = 0;
            normal = default;
            return false;
        }

        t = best;
        if (!needNormal) { normal = default; return true; }
        var pc = p0 + d * t;
        var offC = pc - Closest(pc, ta, tb, tc, hasFace, triangleNormal.Raw);
        var l2 = offC.LengthSquared;
        normal = (l2 > 1e-24 ? offC * (1 / Math.Sqrt(l2)) : nHat).ToVector3();
        return true;
    }

    internal static double ScalarEdgeHits(D ta, D tb, D tc, D p0, D d, double r, double best)
    {
        for (var i = 0; i < 3; i++)
        {
            var u = i == 0 ? ta : i == 1 ? tb : tc;
            var e = (i == 0 ? tb : i == 1 ? tc : ta) - u;
            var len2 = e.LengthSquared;
            if (len2 <= 0) continue;
            var w = p0 - u;
            var wPerp = w - e * (D.Dot(w, e) / len2);
            var dPerp = d - e * (D.Dot(d, e) / len2);
            if (!Enter(wPerp, dPerp, r, out var te)) continue;
            var s = D.Dot(w + d * te, e);
            if (s >= -Eps * len2 && s <= len2 * (1 + Eps)) best = Math.Min(best, te);
        }

        for (var i = 0; i < 3; i++)
            if (Enter(p0 - (i == 0 ? ta : i == 1 ? tb : tc), d, r, out var tv)) best = Math.Min(best, tv);

        return best;
    }

    internal static double EdgeHits(D a, D b, D c, D p, D d, double r, double best)
    {
        var x = Vector256.Create(a.X, b.X, c.X, 0d);
        var y = Vector256.Create(a.Y, b.Y, c.Y, 0d);
        var z = Vector256.Create(a.Z, b.Z, c.Z, 0d);
        var ex = Vector256.Create(b.X, c.X, a.X, 0d) - x;
        var ey = Vector256.Create(b.Y, c.Y, a.Y, 0d) - y;
        var ez = Vector256.Create(b.Z, c.Z, a.Z, 0d) - z;
        var wx = Vector256.Create(p.X) - x;
        var wy = Vector256.Create(p.Y) - y;
        var wz = Vector256.Create(p.Z) - z;
        var dx = Vector256.Create(d.X);
        var dy = Vector256.Create(d.Y);
        var dz = Vector256.Create(d.Z);

        var len2 = ex * ex + ey * ey + ez * ez;
        var u = (wx * ex + wy * ey + wz * ez) / len2;
        var v = (dx * ex + dy * ey + dz * ez) / len2;
        var te = EnterThree(wx - ex * u, wy - ey * u, wz - ez * u, dx - ex * v, dy - ey * v, dz - ez * v, r);
        var s = (wx + dx * te) * ex + (wy + dy * te) * ey + (wz + dz * te) * ez;
        var valid = Vector256.GreaterThan(len2, Vector256<double>.Zero)
            & Vector256.GreaterThanOrEqual(s, len2 * -Eps)
            & Vector256.LessThanOrEqual(s, len2 * (1 + Eps));
        var edge = Vector256.ConditionalSelect(valid, te, Vector256.Create(double.PositiveInfinity));
        var vertex = EnterThree(wx, wy, wz, dx, dy, dz, r);
        var hits = Vector256.Min(edge, vertex);
        return Math.Min(best, Math.Min(hits.GetElement(0), Math.Min(hits.GetElement(1), hits.GetElement(2))));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<double> EnterThree(Vector256<double> x, Vector256<double> y, Vector256<double> z,
        Vector256<double> dx, Vector256<double> dy, Vector256<double> dz, double r)
    {
        var a = dx * dx + dy * dy + dz * dz;
        var b = x * dx + y * dy + z * dz;
        var cc = x * x + y * y + z * z - Vector256.Create(r * r);
        var disc = b * b - a * cc;
        var zero = Vector256<double>.Zero;
        var valid = Vector256.GreaterThan(cc, zero) & Vector256.LessThan(b, zero) & Vector256.GreaterThanOrEqual(disc, zero);
        var miss = Vector256.Create(double.PositiveInfinity);
        if ((valid.ExtractMostSignificantBits() & 7) == 0) return miss;
        return Vector256.ConditionalSelect(valid, cc / (Vector256.Sqrt(disc) - b), miss);
    }
}
