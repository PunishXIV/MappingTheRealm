using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Render;

internal static class OverlayShapes
{
    internal static void Cube(MeshBatch.Writer writer)
    {
        for (int corner = 0; corner < 8; corner++)
            writer.AddVertex(new((corner & 2) - 1, (corner >> 1 & 2) - 1, (corner & 1) * 2 - 1));

        ReadOnlySpan<byte> faces = [0, 1, 2, 3, 5, 4, 7, 6, 0, 4, 1, 5, 2, 3, 6, 7, 0, 2, 4, 6, 1, 5, 3, 7];
        for (int i = 0; i < faces.Length; i += 4)
            Face(writer, faces[i], faces[i + 1], faces[i + 2], faces[i + 3]);
    }

    internal static void Quad(MeshBatch.Writer writer)
    {
        for (int corner = 0; corner < 4; corner++)
            writer.AddVertex(new(1 - (corner & 2), 1 - (corner & 1) * 2, 0));
        Face(writer, 0, 1, 2, 3);
    }

    private static void Face(MeshBatch.Writer writer, int a, int b, int c, int d)
    {
        writer.AddTriangle(a, b, c);
        writer.AddTriangle(c, b, d);
    }

    internal static MeshTransform Box(Vector3 min, Vector3 max, Vector4 color)
    {
        var half = (max - min) * 0.5f;
        var center = (max + min) * 0.5f;
        return new(new(half.X, 0, 0, center.X), new(0, half.Y, 0, center.Y), new(0, 0, half.Z, center.Z), color);
    }

    internal static MeshTransform Plane(Vector3 center, Vector3 x, Vector3 y, Vector4 color)
        => new(new(x.X, y.X, 0, center.X), new(x.Y, y.Y, 0, center.Y), new(x.Z, y.Z, 0, center.Z), color);
}
