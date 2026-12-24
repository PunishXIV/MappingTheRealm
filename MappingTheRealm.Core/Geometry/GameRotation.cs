using System.Numerics;

namespace MappingTheRealm.Geometry;

public static class GameRotation
{
    public static Quaternion OfProduct(Matrix4x4 product)
    {
        var r0 = Vector3.Normalize(new(product.M11, product.M12, product.M13));
        var r1 = Vector3.Normalize(new(product.M21, product.M22, product.M23));
        var r2 = Vector3.Normalize(new(product.M31, product.M32, product.M33));
        var trace = r0.X + r1.Y + r2.Z;
        var best = r0.X - r1.Y - r2.Z;
        var axis = 0;
        if (r1.Y - r2.Z - r0.X > best) { best = r1.Y - r2.Z - r0.X; axis = 1; }
        if (r2.Z - r0.X - r1.Y > best) { best = r2.Z - r0.X - r1.Y; axis = 2; }
        if (trace > best) { best = trace; axis = 3; }
        var big = MathF.Sqrt(best + 1) * 0.5f;
        var s = 0.25f / big;
        return axis switch
        {
            0 => new(big, (r1.X + r0.Y) * s, (r2.X + r0.Z) * s, (r1.Z - r2.Y) * s),
            1 => new((r1.X + r0.Y) * s, big, (r2.Y + r1.Z) * s, (r2.X - r0.Z) * s),
            2 => new((r2.X + r0.Z) * s, (r2.Y + r1.Z) * s, big, (r0.Y - r1.X) * s),
            _ => new((r1.Z - r2.Y) * s, (r2.X - r0.Z) * s, (r0.Y - r1.X) * s, big)
        };
    }
}
