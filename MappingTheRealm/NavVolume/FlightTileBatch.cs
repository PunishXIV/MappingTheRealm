using MappingTheRealm.Geometry;
using MappingTheRealm.Scene;
using System;
using System.Threading;

namespace MappingTheRealm.Navigation;

internal readonly record struct FlightSurface(CollisionModel Model, SceneExtractor.MeshInstance Placement);

internal sealed class FlightTileBatch
{
    private readonly int[] ends;
    private readonly FlightSurface[] surfaces;
    internal FlightTileAxis X { get; }
    internal FlightTileAxis Z { get; }

    internal FlightTileBatch(SceneExtractor scene, FlightTileAxis x, FlightTileAxis z, CancellationToken token)
    {
        X = x;
        Z = z;
        ends = new int[x.Count * z.Count + 1];
        Visit(scene, Pass.Count, token);
        int total = 0;
        for (int i = 1; i < ends.Length; i++)
        {
            int count = ends[i];
            ends[i] = total;
            total = checked(total + count);
        }
        surfaces = new FlightSurface[total];
        Visit(scene, Pass.Objects, token);
        Visit(scene, Pass.Terrain, token);
    }

    internal ReadOnlySpan<FlightSurface> this[int index] => surfaces.AsSpan(ends[index], ends[index + 1] - ends[index]);

    private enum Pass { Count, Objects, Terrain }

    private void Visit(SceneExtractor scene, Pass pass, CancellationToken token)
    {
        foreach (var model in scene.Meshes.Values)
        {
            token.ThrowIfCancellationRequested();
            var layer = model.Kind is InstanceKind.Terrain or InstanceKind.PlaneTwoSided ? Pass.Terrain : Pass.Objects;
            if (model.Kind == InstanceKind.PlaneOneSided || (pass != Pass.Count && pass != layer))
                continue;

            foreach (var placement in model.Instances)
            {
                if ((placement.SetFlags & TriangleFlags.FlyThrough) != 0)
                    continue;
                var bounds = placement.WorldBounds;
                var (x0, x1) = X.Overlap(bounds.Min.X, bounds.Max.X);
                if (x0 == x1)
                    continue;
                var (z0, z1) = Z.Overlap(bounds.Min.Z, bounds.Max.Z);
                for (int z = z0; z < z1; z++)
                for (int x = x0; x < x1; x++)
                {
                    int slot = z * X.Count + x + 1;
                    int at = ends[slot]++;
                    if (pass != Pass.Count)
                        surfaces[at] = new(model, placement);
                }
            }
        }
    }
}
