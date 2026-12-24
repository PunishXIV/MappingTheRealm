using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using MappingTheRealm.Geometry;
using MappingTheRealm.IO;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed class FishingSurfaces
{
    private readonly Dictionary<(Vector3 A, Vector3 B, Vector3 C), FishingFile.Spot> namedFaces = [];
    private readonly FishingFile.Spot[] entries;

    internal FishingSurfaces(CollisionSoup? water, FishingFile.Spot[] entries, CancellationToken cancel = default)
    {
        this.entries = entries;
        if (entries.Length == 0 || water == null) return;

        var parents = new int[water.Count];
        var edges = new Dictionary<(Vector3, Vector3), int>();
        for (var face = 0; face < water.Count; face++)
        {
            cancel.ThrowIfCancellationRequested();
            parents[face] = face;
            if (IsCollisionUnderlay(water, face)) continue;
            AddEdge(water.A[face], water.B[face], face);
            AddEdge(water.B[face], water.C[face], face);
            AddEdge(water.C[face], water.A[face], face);
        }

        var owners = new FishingFile.Spot?[water.Count];
        var ambiguous = new bool[water.Count];
        foreach (var spot in entries)
        {
            cancel.ThrowIfCancellationRequested();
            if (spot.Circle is not { } center) continue;

            var surfaces = new HashSet<int>();
            var minHeight = float.PositiveInfinity;
            var maxHeight = float.NegativeInfinity;
            var underlayHeight = float.NegativeInfinity;
            var point = new Vector3(center.X, 0, center.Z);
            for (var face = 0; face < water.Count; face++)
            {
                var bounds = water.TriangleBounds[face];
                if (center.X < bounds.Min.X || center.X > bounds.Max.X || center.Z < bounds.Min.Z || center.Z > bounds.Max.Z)
                    continue;

                var a = water.A[face];
                var b = water.B[face];
                var c = water.C[face];
                var normal = Vector3.Cross(b - a, c - a);
                if (MathF.Abs(normal.Y) < 1e-8f ||
                    Primitives.PointTriangleDistanceSquared(point, a with { Y = 0 }, b with { Y = 0 }, c with { Y = 0 }) > 1e-8)
                    continue;

                var height = a.Y - (normal.X * (center.X - a.X) + normal.Z * (center.Z - a.Z)) / normal.Y;
                if (IsCollisionUnderlay(water, face))
                {
                    underlayHeight = MathF.Max(underlayHeight, height);
                    continue;
                }
                minHeight = MathF.Min(minHeight, height);
                maxHeight = MathF.Max(maxHeight, height);
                surfaces.Add(Root(face));
            }

            var unique = surfaces.Count == 1 && maxHeight - minHeight <= 0.05f && minHeight > underlayHeight;
            foreach (var surface in surfaces)
            {
                ambiguous[surface] |= !unique || owners[surface] != null;
                owners[surface] = spot;
            }
        }

        for (var face = 0; face < water.Count; face++)
        {
            var surface = Root(face);
            if (!ambiguous[surface] && owners[surface] is { } spot)
                namedFaces[(water.A[face], water.B[face], water.C[face])] = spot;
        }

        int Root(int face)
        {
            while (parents[face] != face)
            {
                parents[face] = parents[parents[face]];
                face = parents[face];
            }
            return face;
        }

        void AddEdge(Vector3 a, Vector3 b, int face)
        {
            a = Vector3.Round(a * 200);
            b = Vector3.Round(b * 200);
            if (a == b) return;
            var direction = a.X != b.X ? a.X - b.X : a.Y != b.Y ? a.Y - b.Y : a.Z - b.Z;
            var edge = direction < 0 ? (a, b) : (b, a);
            if (edges.TryGetValue(edge, out var neighbor))
                parents[Root(face)] = Root(neighbor);
            else
                edges.Add(edge, face);
        }
    }

    private static bool IsCollisionUnderlay(CollisionSoup water, int face) =>
        water.Material[face] == 0x20F00D && (water.Flags[face] & TriangleFlags.Analytic) != 0;

    internal FishingFile.Spot? Match(CollisionSoup collision, int face, Vector3 hit)
    {
        if (namedFaces.TryGetValue((collision.A[face], collision.B[face], collision.C[face]), out var named))
            return named;

        FishingFile.Spot? estimate = null;
        foreach (var spot in entries)
        {
            if (spot.Circle is not { } circle ||
                Vector2.DistanceSquared(new(hit.X, hit.Z), new(circle.X, circle.Z)) > circle.Radius * circle.Radius)
                continue;
            if (estimate != null) return null;
            estimate = spot;
        }
        return estimate;
    }
}
