namespace MappingTheRealm.Ground.Build;

public readonly record struct Point2(double X, double Z);

public sealed class Triangulation
{
    private readonly HashSet<long> _constraints;

    internal Triangulation(IReadOnlyList<Point2> points, IReadOnlyList<(int A, int B, int C)> triangles, HashSet<long> constraints)
    {
        Points = points;
        Triangles = triangles;
        _constraints = constraints;
    }

    public IReadOnlyList<Point2> Points { get; }

    public IReadOnlyList<(int A, int B, int C)> Triangles { get; }

    public bool IsConstrained(int a, int b) => _constraints.Contains(MeshEdgeKey.Undirected(a, b));
}

public static class Cdt
{
    public static Triangulation Triangulate(IReadOnlyList<Point2> points, IReadOnlyList<IReadOnlyList<int>> loops)
    {
        ArgumentNullException.ThrowIfNull(points);
        ArgumentNullException.ThrowIfNull(loops);
        if (loops.Count == 0) throw new ArgumentException("At least one loop is required.", nameof(loops));
        var used = new List<int>();
        var seen = new HashSet<Point2>();
        var isUsed = new bool[points.Count];
        var constraints = new HashSet<long>();
        for (int li = 0; li < loops.Count; li++)
        {
            var loop = loops[li];
            if (loop.Count < 3) throw new ArgumentException($"Loop {li} has fewer than 3 vertices.", nameof(loops));
            foreach (int v in loop)
            {
                if ((uint)v >= (uint)points.Count) throw new ArgumentException($"Loop {li} has index {v} out of range.", nameof(loops));
                if (isUsed[v]) continue;
                isUsed[v] = true; used.Add(v);
                var p = points[v];
                if (!double.IsFinite(p.X) || !double.IsFinite(p.Z)) throw new ArgumentException($"Point {v} is not finite.", nameof(points));
                if (!seen.Add(p)) throw new ArgumentException($"Duplicate point at index {v} ({p.X}, {p.Z}).", nameof(points));
            }
            for (int i = 0; i < loop.Count; i++)
            {
                int v = loop[i], w = loop[(i + 1) % loop.Count];
                if (v == w) throw new ArgumentException($"Loop {li} has a zero-length edge at index {v}.", nameof(loops));
                constraints.Add(MeshEdgeKey.Undirected(v, w));
            }
        }

        var mesh = new Mesh(points, used);
        foreach (var loop in loops)
            for (int i = 0; i < loop.Count; i++) mesh.InsertConstraint(loop[i], loop[(i + 1) % loop.Count]);
        return new Triangulation(points, mesh.ExtractRegion(), constraints);
    }

    private sealed class Mesh
    {
        private readonly int _n;
        private readonly double[] _x, _z;
        private int[] _v, _nb;
        private byte[] _cw;
        private int[] _mark;
        private int _count, _stamp, _hint, _rng = 12345;
        private readonly int[] _vt;
        private readonly int[] _start;
        private readonly List<int> _stack = new(), _cavity = new(), _crossed = new(), _left = new(), _right = new();
        private readonly List<(int A, int B, int N, int Nj)> _boundary = new();
        private readonly List<(int A, int B, int C)> _fresh = new();
        private readonly Dictionary<long, int> _newEdges = new();
        private readonly Dictionary<long, (int N, int Nj, byte W)> _outer = new();

        public Mesh(IReadOnlyList<Point2> pts, List<int> used)
        {
            _n = pts.Count;
            _x = new double[_n + 3]; _z = new double[_n + 3];
            double minX = double.MaxValue, maxX = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue;
            foreach (int i in used)
            {
                _x[i] = pts[i].X; _z[i] = pts[i].Z;
                minX = Math.Min(minX, _x[i]); maxX = Math.Max(maxX, _x[i]); minZ = Math.Min(minZ, _z[i]); maxZ = Math.Max(maxZ, _z[i]);
            }
            double r = Math.Max(Math.Max(maxX - minX, maxZ - minZ), 1.0), m = r * 1e4, cx = (minX + maxX) / 2, cz = (minZ + maxZ) / 2;
            _x[_n] = cx - m; _z[_n] = cz - m; _x[_n + 1] = cx + m; _z[_n + 1] = cz - m; _x[_n + 2] = cx; _z[_n + 2] = cz + m;
            _vt = new int[_n + 3]; _start = new int[_n + 3];
            int cap = 2 * used.Count + 16;
            _v = new int[3 * cap]; _nb = new int[3 * cap]; _cw = new byte[3 * cap]; _mark = new int[cap];
            NewTri(_n, _n + 1, _n + 2);
            _nb[0] = _nb[1] = _nb[2] = -1;

            var keys = new long[used.Count];
            var order = used.ToArray();
            double ex = Math.Max(maxX - minX, 1e-300), ez = Math.Max(maxZ - minZ, 1e-300);
            for (int i = 0; i < order.Length; i++)
                keys[i] = Hilbert((uint)((_x[order[i]] - minX) / ex * 65535), (uint)((_z[order[i]] - minZ) / ez * 65535));
            Array.Sort(keys, order);
            foreach (int p in order) Insert(p);
        }

        private static long Hilbert(uint x, uint y)
        {
            const uint n = 1u << 16;
            long d = 0;
            for (uint s = n / 2; s > 0; s /= 2)
            {
                uint rx = (x & s) != 0 ? 1u : 0u, ry = (y & s) != 0 ? 1u : 0u;
                d += (long)s * s * ((3 * rx) ^ ry);
                if (ry == 0)
                {
                    if (rx == 1) { x = n - 1 - x; y = n - 1 - y; }
                    (x, y) = (y, x);
                }
            }
            return d;
        }

        private double Orient(int a, int b, int c) => Predicates.Orient2D(_x[a], _z[a], _x[b], _z[b], _x[c], _z[c]);
        private double InCircle(int a, int b, int c, int d) => Predicates.InCircle(_x[a], _z[a], _x[b], _z[b], _x[c], _z[c], _x[d], _z[d]);

        private int NewTri(int a, int b, int c)
        {
            if (_count * 3 + 3 > _v.Length)
            {
                int cap = _v.Length / 3 * 2;
                Array.Resize(ref _v, cap * 3); Array.Resize(ref _nb, cap * 3); Array.Resize(ref _cw, cap * 3); Array.Resize(ref _mark, cap);
            }
            int t = _count++;
            Set(t, a, b, c);
            return t;
        }

        private void Set(int t, int a, int b, int c)
        {
            _v[3 * t] = a; _v[3 * t + 1] = b; _v[3 * t + 2] = c;
            _nb[3 * t] = _nb[3 * t + 1] = _nb[3 * t + 2] = -2;
            _cw[3 * t] = _cw[3 * t + 1] = _cw[3 * t + 2] = 0;
            _vt[a] = _vt[b] = _vt[c] = t;
        }

        private int IndexOf(int t, int v) => _v[3 * t] == v ? 0 : _v[3 * t + 1] == v ? 1 : 2;

        private int Back(int n, int t) => Array.IndexOf(_nb, t, 3 * n, 3) - 3 * n;

        private int Locate(int p)
        {
            int t = _hint;
            for (long steps = 0; steps < 4L * _count + 64; steps++)
            {
                _rng = _rng * 1103515245 + 12345;
                int off = (_rng >>> 16) % 3; bool moved = false;
                for (int k = 0; k < 3; k++)
                {
                    int i = (k + off) % 3;
                    if (Orient(_v[3 * t + i], _v[3 * t + (i + 1) % 3], p) < 0) { t = _nb[3 * t + i]; moved = true; break; }
                }
                if (!moved) return t;
            }
            for (t = 0; t < _count; t++)
                if (Orient(_v[3 * t], _v[3 * t + 1], p) >= 0 && Orient(_v[3 * t + 1], _v[3 * t + 2], p) >= 0 && Orient(_v[3 * t + 2], _v[3 * t], p) >= 0) return t;
            throw new InvalidOperationException("Point location failed.");
        }

        private void Insert(int p)
        {
            int t0 = Locate(p);
            _stamp++;
            _cavity.Clear(); _stack.Clear(); _boundary.Clear();
            _mark[t0] = _stamp; _cavity.Add(t0); _stack.Add(t0);
            while (_stack.Count > 0)
            {
                int t = _stack[^1]; _stack.RemoveAt(_stack.Count - 1);
                for (int i = 0; i < 3; i++)
                {
                    int n = _nb[3 * t + i];
                    if (n < 0 || _mark[n] == _stamp) continue;
                    if (InCircle(_v[3 * n], _v[3 * n + 1], _v[3 * n + 2], p) > 0) { _mark[n] = _stamp; _cavity.Add(n); _stack.Add(n); }
                }
            }
            foreach (int t in _cavity)
                for (int i = 0; i < 3; i++)
                {
                    int n = _nb[3 * t + i];
                    if (n >= 0 && _mark[n] == _stamp) continue;
                    _boundary.Add((_v[3 * t + i], _v[3 * t + (i + 1) % 3], n, n < 0 ? -1 : Back(n, t)));
                }
            _crossed.Clear();
            for (int k = 0; k < _boundary.Count; k++)
            {
                var (a, b, n, nj) = _boundary[k];
                int nt;
                if (k < _cavity.Count) { nt = _cavity[k]; Set(nt, a, b, p); }
                else nt = NewTri(a, b, p);
                _crossed.Add(nt);
                _nb[3 * nt] = n;
                if (n >= 0) _nb[3 * n + nj] = nt;
                _start[a] = nt;
                _hint = nt;
            }
            for (int k = 0; k < _boundary.Count; k++)
            {
                int nt = _crossed[k], next = _start[_boundary[k].B];
                _nb[3 * nt + 1] = next; _nb[3 * next + 2] = nt;
            }
        }

        public void InsertConstraint(int u, int v)
        {
            int t = _vt[u], first = t, crossT = -1;
            do
            {
                int i = IndexOf(t, u), a = _v[3 * t + (i + 1) % 3], b = _v[3 * t + (i + 2) % 3];
                if (a == v) { Bump(t, i); return; }
                if (b == v) { Bump(t, (i + 2) % 3); return; }
                double oa = Orient(u, a, v), ob = Orient(u, b, v);
                if (oa > 0 && ob < 0) crossT = t;
                else if (oa == 0 && SameDirection(u, a, v)) throw Touch(u, v, a);
                t = _nb[3 * t + (i + 2) % 3];
            } while (t != first && t >= 0);
            if (crossT < 0) throw new InvalidOperationException("Constraint recovery found no crossing triangle.");

            t = crossT;
            int e = (IndexOf(t, u) + 1) % 3;
            _crossed.Clear(); _left.Clear(); _right.Clear();
            _crossed.Add(t); _right.Add(_v[3 * t + e]); _left.Add(_v[3 * t + (e + 1) % 3]);
            while (true)
            {
                if (_cw[3 * t + e] != 0)
                    throw new ArgumentException($"Loop edge {u}-{v} crosses constraint edge {_v[3 * t + e]}-{_v[3 * t + (e + 1) % 3]}.");
                int n = _nb[3 * t + e], j = Back(n, t), w = _v[3 * n + (j + 2) % 3];
                _crossed.Add(n);
                if (w == v) break;
                double o = Orient(u, v, w);
                if (o == 0) throw Touch(u, v, w);
                if (o > 0) { _left.Add(w); e = (j + 1) % 3; } else { _right.Add(w); e = (j + 2) % 3; }
                t = n;
            }

            _outer.Clear(); _newEdges.Clear(); _fresh.Clear();
            _stamp++;
            foreach (int c in _crossed) _mark[c] = _stamp;
            foreach (int c in _crossed)
                for (int i = 0; i < 3; i++)
                {
                    int n = _nb[3 * c + i];
                    if (n >= 0 && _mark[n] == _stamp) continue;
                    _outer[Key(_v[3 * c + i], _v[3 * c + (i + 1) % 3])] = (n, n < 0 ? -1 : Back(n, c), _cw[3 * c + i]);
                }
            Fill(u, v, _left, 0, _left.Count);
            _right.Reverse();
            Fill(v, u, _right, 0, _right.Count);
            if (_fresh.Count != _crossed.Count) throw new InvalidOperationException("Cavity retriangulation produced the wrong triangle count.");
            for (int k = 0; k < _fresh.Count; k++)
            {
                var (a, b, c) = _fresh[k];
                int s = _crossed[k];
                Set(s, a, b, c);
                _newEdges[Key(a, b)] = 3 * s; _newEdges[Key(b, c)] = 3 * s + 1; _newEdges[Key(c, a)] = 3 * s + 2;
            }
            for (int k = 0; k < _fresh.Count; k++)
            {
                int s = _crossed[k];
                for (int i = 0; i < 3; i++)
                {
                    int h = 3 * s + i, from = _v[h], to = _v[3 * s + (i + 1) % 3];
                    if (_newEdges.TryGetValue(Key(to, from), out int twin)) _nb[h] = twin / 3;
                    else
                    {
                        var (n, nj, w) = _outer[Key(from, to)];
                        _nb[h] = n; _cw[h] = w;
                        if (n >= 0) _nb[3 * n + nj] = s;
                    }
                }
            }
            _cw[_newEdges[Key(u, v)]] = 1; _cw[_newEdges[Key(v, u)]] = 1;
            _hint = _crossed[0];
        }

        private static long Key(int from, int to) => MeshEdgeKey.Directed(from, to);

        private static ArgumentException Touch(int u, int v, int w) =>
            new($"Loop edge {u}-{v} passes through vertex {w}: loops touch or overlap.");

        private bool SameDirection(int u, int a, int v) =>
            Math.Sign(_x[a] - _x[u]) == Math.Sign(_x[v] - _x[u]) && Math.Sign(_z[a] - _z[u]) == Math.Sign(_z[v] - _z[u]);

        private void Bump(int t, int i)
        {
            _cw[3 * t + i]++;
            int n = _nb[3 * t + i];
            if (n >= 0) _cw[3 * n + Back(n, t)]++;
        }

        private void Fill(int a, int b, List<int> cand, int lo, int hi)
        {
            if (lo >= hi) return;
            int best = lo;
            for (int k = lo + 1; k < hi; k++)
                if (InCircle(a, b, cand[best], cand[k]) > 0) best = k;
            int c = cand[best];
            _fresh.Add((a, b, c));
            Fill(a, c, cand, lo, best);
            Fill(c, b, cand, best + 1, hi);
        }

        public List<(int A, int B, int C)> ExtractRegion()
        {
            var side = new sbyte[_count];
            Array.Fill(side, (sbyte)-1);
            _stack.Clear();
            for (int t = 0; t < _count; t++)
                if (_v[3 * t] >= _n || _v[3 * t + 1] >= _n || _v[3 * t + 2] >= _n) { side[t] = 0; _stack.Add(t); }
            while (_stack.Count > 0)
            {
                int t = _stack[^1]; _stack.RemoveAt(_stack.Count - 1);
                for (int i = 0; i < 3; i++)
                {
                    int n = _nb[3 * t + i];
                    if (n < 0 || side[n] >= 0) continue;
                    side[n] = (sbyte)(side[t] ^ (_cw[3 * t + i] & 1));
                    _stack.Add(n);
                }
            }
            var result = new List<(int A, int B, int C)>();
            for (int t = 0; t < _count; t++)
                if (side[t] == 1) result.Add((_v[3 * t], _v[3 * t + 1], _v[3 * t + 2]));
            return result;
        }
    }
}
