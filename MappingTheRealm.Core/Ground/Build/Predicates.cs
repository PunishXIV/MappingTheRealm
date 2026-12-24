using System.Runtime.CompilerServices;

namespace MappingTheRealm.Ground.Build;

public static class Predicates
{
    private const double Eps = 1.1102230246251565E-16;
    private const double CcwBound = (3.0 + 16.0 * Eps) * Eps;
    private const double IccBound = (10.0 + 96.0 * Eps) * Eps;

    public static double Orient2D(Point2 a, Point2 b, Point2 c) => Orient2D(a.X, a.Z, b.X, b.Z, c.X, c.Z);

    public static double Orient2D(double ax, double az, double bx, double bz, double cx, double cz)
    {
        double l = (ax - cx) * (bz - cz), r = (az - cz) * (bx - cx);
        double det = l - r;
        if (Math.Abs(det) >= CcwBound * (Math.Abs(l) + Math.Abs(r))) return det;
        var e = new Expansion();
        e.AddProduct(ax, bz, false); e.AddProduct(ax, cz, true); e.AddProduct(cx, bz, true);
        e.AddProduct(az, bx, true); e.AddProduct(az, cx, false); e.AddProduct(cz, bx, false);
        return e.Sign;
    }

    public static double InCircle(Point2 a, Point2 b, Point2 c, Point2 d) => InCircle(a.X, a.Z, b.X, b.Z, c.X, c.Z, d.X, d.Z);

    public static double InCircle(double ax, double az, double bx, double bz, double cx, double cz, double dx, double dz)
    {
        double adx = ax - dx, bdx = bx - dx, cdx = cx - dx, adz = az - dz, bdz = bz - dz, cdz = cz - dz;
        double bdxcdz = bdx * cdz, cdxbdz = cdx * bdz, alift = adx * adx + adz * adz;
        double cdxadz = cdx * adz, adxcdz = adx * cdz, blift = bdx * bdx + bdz * bdz;
        double adxbdz = adx * bdz, bdxadz = bdx * adz, clift = cdx * cdx + cdz * cdz;
        double det = alift * (bdxcdz - cdxbdz) + blift * (cdxadz - adxcdz) + clift * (adxbdz - bdxadz);
        double permanent = (Math.Abs(bdxcdz) + Math.Abs(cdxbdz)) * alift + (Math.Abs(cdxadz) + Math.Abs(adxcdz)) * blift
            + (Math.Abs(adxbdz) + Math.Abs(bdxadz)) * clift;
        double bound = IccBound * permanent;
        if (det > bound || -det > bound) return det;

        var ex = Expansion.Diff(ax, dx); var ez = Expansion.Diff(az, dz);
        var fx = Expansion.Diff(bx, dx); var fz = Expansion.Diff(bz, dz);
        var gx = Expansion.Diff(cx, dx); var gz = Expansion.Diff(cz, dz);
        var la = Expansion.Mul(ex, ex).Plus(Expansion.Mul(ez, ez));
        var lb = Expansion.Mul(fx, fx).Plus(Expansion.Mul(fz, fz));
        var lc = Expansion.Mul(gx, gx).Plus(Expansion.Mul(gz, gz));
        var ta = Expansion.Mul(fx, gz).Plus(Expansion.Mul(gx, fz).Negated());
        var tb = Expansion.Mul(gx, ez).Plus(Expansion.Mul(ex, gz).Negated());
        var tc = Expansion.Mul(ex, fz).Plus(Expansion.Mul(fx, ez).Negated());
        return Expansion.Mul(la, ta).Plus(Expansion.Mul(lb, tb)).Plus(Expansion.Mul(lc, tc)).Sign;
    }

    private sealed class Expansion
    {
        private double[] _c = new double[8];
        private int _n;

        public double Sign => _n == 0 ? 0 : _c[_n - 1];

        public static Expansion Diff(double a, double b)
        {
            double x = a - b, bv = a - x, av = x + bv, y = (a - av) + (bv - b);
            var e = new Expansion(); e.Add(y); e.Add(x); return e;
        }

        public static Expansion Mul(Expansion a, Expansion b)
        {
            var e = new Expansion();
            for (int i = 0; i < a._n; i++)
                for (int j = 0; j < b._n; j++) e.AddProduct(a._c[i], b._c[j], false);
            return e;
        }

        public Expansion Plus(Expansion o)
        {
            for (int i = 0; i < o._n; i++) Add(o._c[i]);
            return this;
        }

        public Expansion Negated()
        {
            for (int i = 0; i < _n; i++) _c[i] = -_c[i];
            return this;
        }

        public void AddProduct(double a, double b, bool negate)
        {
            double x = a * b, y = Math.FusedMultiplyAdd(a, b, -x);
            if (negate) { x = -x; y = -y; }
            Add(y); Add(x);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void Add(double b)
        {
            if (b == 0) return;
            if (_n + 1 > _c.Length) Array.Resize(ref _c, _c.Length * 2);
            double q = b; int h = 0;
            for (int i = 0; i < _n; i++)
            {
                double e = _c[i], sum = q + e, bv = sum - q, err = (q - (sum - bv)) + (e - bv);
                q = sum;
                if (err != 0) _c[h++] = err;
            }
            if (q != 0) _c[h++] = q;
            _n = h;
        }
    }
}
