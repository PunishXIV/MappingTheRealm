using MappingTheRealm.Scene;
using System;
using System.Collections.Generic;
using System.Numerics;
using static MappingTheRealm.Navigation.SceneExtractor;

namespace MappingTheRealm.Navigation;

internal static class CollisionShapes
{
    private sealed class Shape
    {
        public List<Vector3> Vertices { get; init; } = [];
        public List<CollisionFace> Primitives { get; } = [];
        public MeshPart Build() => new(Vertices.ToArray(), Primitives.ToArray());
    }

    private const int Sides = 16;

    private static Vector2 Direction(float radians) => new(MathF.Sin(radians), MathF.Cos(radians));

    private static void Triangle(Shape part, int a, int b, int c)
        => part.Primitives.Add(new(a, b, c));

    private static void Quad(Shape part, int a, int b, int c, int d)
    {
        Triangle(part, a, b, c);
        Triangle(part, c, b, d);
    }

    public static MeshPart Box()
    {
        var part = new Shape();
        for (int i = 0; i < 8; i++)
            part.Vertices.Add(new((i & 2) - 1, ((i >> 1) & 2) - 1, (i & 1) * 2 - 1));

        Quad(part, 0, 2, 1, 3);
        Quad(part, 5, 7, 4, 6);
        Quad(part, 0, 1, 4, 5);
        Quad(part, 2, 6, 3, 7);
        Quad(part, 0, 4, 2, 6);
        Quad(part, 1, 3, 5, 7);
        return part.Build();
    }

    public static MeshPart Plane()
    {
        var part = new Shape { Vertices = [new(-1, 1, 0), new(-1, -1, 0), new(1, -1, 0), new(1, 1, 0)] };
        Triangle(part, 0, 1, 2);
        Triangle(part, 0, 2, 3);
        return part.Build();
    }

    public static MeshPart Sphere()
    {
        var part = new Shape();
        var step = MathF.Tau / Sides;
        int pole = Sides / 4;
        for (int latitude = 1 - pole; latitude < pole; latitude++)
        {
            var ring = Direction(latitude * step);
            int first = part.Vertices.Count;
            for (int i = 0; i < Sides; i++)
            {
                var point = Direction(i * step) * ring.Y;
                part.Vertices.Add(new(point.X, ring.X, point.Y));
            }
            if (first > 0)
                Connect(part, first - Sides, first, 1);
        }
        Close(part, part.Vertices.Count - Sides, 1);
        return part.Build();
    }

    public static MeshPart Cylinder()
    {
        var part = new Shape();
        var step = MathF.Tau / Sides;
        for (int i = 0; i < Sides; i++)
        {
            var point = Direction((i + 5) * step);
            part.Vertices.Add(new(point.X, -1, point.Y));
            part.Vertices.Add(new(point.X, 1, point.Y));
        }
        Connect(part, 0, 1, 2);
        Close(part, 1, 2);
        return part.Build();
    }

    private static void Connect(Shape part, int bottom, int top, int stride)
    {
        for (int i = 0; i < Sides; i++)
        {
            int a = i * stride, b = (i + 1) % Sides * stride;
            Quad(part, bottom + a, bottom + b, top + a, top + b);
        }
    }

    private static void Close(Shape part, int top, int stride)
    {
        int center = part.Vertices.Count;
        part.Vertices.Add(new(0, -1, 0));
        part.Vertices.Add(Vector3.UnitY);
        for (int i = 0; i < Sides; i++)
            Triangle(part, (i + 1) % Sides * stride, i * stride, center);
        for (int i = 0; i < Sides; i++)
            Triangle(part, top + i * stride, top + (i + 1) % Sides * stride, center + 1);
    }
}
