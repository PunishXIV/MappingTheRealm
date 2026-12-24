using System.Numerics;

namespace MappingTheRealm.Scene;

public static class AnalyticMeshes
{
    private static readonly MeshData Box = Template(InstanceKind.Box);
    private static readonly MeshData Plane = Template(InstanceKind.PlaneOneSided);
    private static readonly MeshData Cylinder = Template(InstanceKind.Cylinder);

    public static MeshData Create(InstanceKind kind, Matrix4x4 transform)
    {
        if (kind == InstanceKind.Sphere)
            return Sphere(transform);

        var template = kind switch
        {
            InstanceKind.Box => Box,
            InstanceKind.Cylinder => Cylinder,
            InstanceKind.PlaneOneSided or InstanceKind.PlaneTwoSided => Plane,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not an analytic shape")
        };
        var vertices = new Vector3[template.Vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
            vertices[i] = Vector3.Transform(template.Vertices[i], transform);

        var triangles = (MeshTriangle[])template.Triangles.Clone();
        if (transform.GetDeterminant() < 0)
            for (int i = 0; i < triangles.Length; i++)
                triangles[i] = triangles[i] with { B = triangles[i].C, C = triangles[i].B };
        return new(vertices, triangles);
    }

    private static MeshData Sphere(Matrix4x4 transform)
    {
        var radius = Vector3.TransformNormal(Vector3.UnitX, transform).Length();
        var rowY = Vector3.TransformNormal(Vector3.UnitY, transform).Length();
        var rowZ = Vector3.TransformNormal(Vector3.UnitZ, transform).Length();
        if (Math.Abs(radius - rowY) > 0.1f || Math.Abs(radius - rowZ) > 0.1f)
            System.Diagnostics.Trace.TraceWarning("Analytic sphere transform has nonuniform scale.");

        int segments = Segments(radius);
        int latitude = Math.Max(2, (segments + 1) / 2);
        Span<(double X, double Z)> ring = stackalloc (double, double)[segments];
        for (int col = 0; col < segments; col++)
        {
            double theta = 2 * Math.PI * col / segments;
            ring[col] = (Math.Cos(theta), Math.Sin(theta));
        }

        var vertices = new Vector3[(latitude + 1) * segments];
        for (int row = 0; row <= latitude; row++)
        {
            double phi = Math.PI * row / latitude;
            double scale = Math.Sin(phi);
            float y = (float)Math.Cos(phi);
            for (int col = 0; col < segments; col++)
            {
                var point = new Vector3((float)(scale * ring[col].X), y, (float)(scale * ring[col].Z));
                vertices[row * segments + col] = Vector3.Transform(point, transform);
            }
        }

        var triangles = new MeshTriangle[2 * (latitude - 1) * segments];
        bool reverse = transform.GetDeterminant() < 0;
        int index = 0;
        for (int row = 0; row < latitude; row++)
        for (int col = 0; col < segments; col++)
        {
            int a = row * segments + col;
            int b = row * segments + (col + 1) % segments;
            int c = a + segments, d = b + segments;
            if (row != 0)
                triangles[index++] = reverse ? new(a, c, b, 0) : new(a, b, c, 0);
            if (row != latitude - 1)
                triangles[index++] = reverse ? new(b, c, d, 0) : new(b, d, c, 0);
        }
        return new(vertices, triangles);
    }

    private static MeshData Template(InstanceKind kind)
    {
        var vertices = new List<Vector3>();
        var triangles = new List<MeshTriangle>();
        void Triangle(int a, int b, int c) => triangles.Add(new(a, b, c, 0));
        void Quad(Vector3 center, Vector3 u, Vector3 v)
        {
            var start = vertices.Count;
            vertices.Add(center - u - v);
            vertices.Add(center + u - v);
            vertices.Add(center + u + v);
            vertices.Add(center - u + v);
            Triangle(start, start + 1, start + 2);
            Triangle(start, start + 2, start + 3);
        }

        switch (kind)
        {
            case InstanceKind.Box:
                Quad(Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
                Quad(-Vector3.UnitX, Vector3.UnitZ, Vector3.UnitY);
                Quad(Vector3.UnitY, Vector3.UnitZ, Vector3.UnitX);
                Quad(-Vector3.UnitY, Vector3.UnitX, Vector3.UnitZ);
                Quad(Vector3.UnitZ, Vector3.UnitX, Vector3.UnitY);
                Quad(-Vector3.UnitZ, Vector3.UnitY, Vector3.UnitX);
                break;
            case InstanceKind.PlaneOneSided:
            case InstanceKind.PlaneTwoSided:
                Quad(Vector3.Zero, Vector3.UnitX, Vector3.UnitY);
                break;
            case InstanceKind.Cylinder:
            {
                const int segments = CylinderSegments;
                for (var col = 0; col < segments; col++)
                {
                    var theta = 2 * Math.PI * col / segments;
                    var x = (float)Math.Cos(theta);
                    var z = (float)Math.Sin(theta);
                    vertices.Add(new(x, -1, z));
                    vertices.Add(new(x, 1, z));
                }
                var bottom = vertices.Count;
                vertices.Add(-Vector3.UnitY);
                var top = vertices.Count;
                vertices.Add(Vector3.UnitY);
                for (var col = 0; col < segments; col++)
                {
                    var next = (col + 1) % segments;
                    Triangle(2 * col, 2 * col + 1, 2 * next + 1);
                    Triangle(2 * col, 2 * next + 1, 2 * next);
                    Triangle(bottom, 2 * col, 2 * next);
                    Triangle(top, 2 * next + 1, 2 * col + 1);
                }
                break;
            }
            default: throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not an analytic shape");
        }

        return new(vertices.ToArray(), triangles.ToArray());
    }

    public const int CylinderSegments = 16;

    public static int Segments(float worldRadius)
    {
        if (!float.IsFinite(worldRadius) || worldRadius <= 0) return 3;
        if (worldRadius <= 0.01f) return 3;
        var angle = 2 * Math.Acos(1 - 0.01 / worldRadius);
        if (angle == 0) return 256;
        return Math.Clamp((int)Math.Ceiling(2 * Math.PI / angle), 3, 256);
    }
}
