using System;
using System.Collections.Generic;
using System.Threading;
using MappingTheRealm.Geometry;
using MappingTheRealm.Scene;

namespace MappingTheRealm.Navigation.Terrain;

public sealed record SoupInput(SceneInstance Instance, MeshData? Mesh, TriangleFlags InstanceSet, TriangleFlags InstanceClear, TriangleFlags[]? TriangleSet, Aabb? LayoutBounds = null);

public static class GroundSoupAdapter
{
    public static (CollisionSoup Body, CollisionSoup Water) Build(IReadOnlyList<SoupInput> inputs, Aabb region, BodyParams body) =>
        Build(inputs, region, body, allMaterials: false);

    internal static (CollisionSoup Body, CollisionSoup Water) Build(IReadOnlyList<SoupInput> inputs, Aabb region, BodyParams body,
        IReadOnlyList<SoupInput>? extra) =>
        Build(inputs, region, body, false, true, extra, default);

    internal static (CollisionSoup Body, CollisionSoup Water) Build(
        IReadOnlyList<SoupInput> inputs, Aabb region, BodyParams body, bool allMaterials) =>
        Build(inputs, region, body, allMaterials, collectBody: true, null, default);

    internal static CollisionSoup Water(IReadOnlyList<SoupInput> inputs, Aabb region, BodyParams body, CancellationToken cancel) =>
        Build(inputs, region, body, allMaterials: false, collectBody: false, null, cancel).Water;

    private static (CollisionSoup Body, CollisionSoup Water) Build(
        IReadOnlyList<SoupInput> inputs, Aabb region, BodyParams body, bool allMaterials, bool collectBody, IReadOnlyList<SoupInput>? extra, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(body);
        var collision = new SceneCollision(region, allMaterials: allMaterials, collectBody: collectBody);
        Add(inputs, 0);
        if (extra != null) Add(extra, inputs.Count);
        return collision.Build(body);

        void Add(IReadOnlyList<SoupInput> items, int offset)
        {
            for (int i = 0; i < items.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                var input = items[i];
                collision.Add(offset + i, input.Instance, input.Mesh, input.InstanceSet, input.InstanceClear, input.TriangleSet);
            }
        }
    }
}
