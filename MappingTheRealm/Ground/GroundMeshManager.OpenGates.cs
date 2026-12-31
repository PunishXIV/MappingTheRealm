using MappingTheRealm.Ground;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    private sealed class OpenGateState
    {
        internal readonly object Build = new();
        internal readonly GroundTiles.LiveCache Cache = new();
        internal MeshSnapshot? Base, Snapshot, Prepared;
        internal Task? Work;
    }

    internal MeshSnapshot? OpenGateSnapshot(string key)
    {
        if (session is not { } s || WalkSnapshot(key) is not { } walk) return null;
        lock (s.Gate) return ReferenceEquals(s.OpenGates.Base, walk) ? s.OpenGates.Snapshot : null;
    }

    internal void PrepareOpenGates(string key)
    {
        if (session is not { Housing: false, PublishedAll: true } s || WalkSnapshot(key) is not { } walk) return;
        lock (s.Gate)
        {
            var state = s.OpenGates;
            if (s.Ended || ReferenceEquals(state.Prepared, walk) || state.Work is { IsCompleted: false }) return;
            state.Prepared = walk;
            var cancel = s.Cts.Token;
            state.Work = Task.Run(() =>
            {
                try { BuildOpenGates(key, cancel); }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
                catch (Exception ex) { Svc.Log.Warning(ex, "Mesh without gates failed for territory {Territory}", s.Territory); }
            }, cancel);
        }
    }

    private MeshSnapshot? BuildOpenGates(string key, CancellationToken cancel)
    {
        if (session is not { } s) return null;
        var state = s.OpenGates;
        lock (state.Build)
        {
            MeshSnapshot basis;
            IReadOnlyList<SoupInput> inputs;
            IReadOnlyDictionary<ColliderKey, ColliderSnapshot>? colliders;
            Dictionary<(int X, int Z), NavTile?> meshes;
            WalkingChange? early;
            lock (s.Gate)
            {
                if (WalkSnapshot(key) is not { } walk || session != s) return null;
                if (ReferenceEquals(state.Base, walk)) return state.Snapshot;
                basis = walk;
                inputs = s.LiveInputs ?? s.State.Inputs;
                colliders = s.ColliderBaseline;
                meshes = new(s.Meshes);
                early = s.CacheFinished ? null : s.Early;
            }
            cancel.ThrowIfCancellationRequested();
            if (early != null)
                foreach (var (tile, mesh) in early.Changed(meshes)) meshes[tile] = mesh;
            var snapshot = basis;
            using var layer = s.Store?.OpenLayer();
            var changed = colliders == null ? [] : OpenGates.Patch(inputs, colliders, meshes, s.X0, s.Z0, s.X1, s.Z1, state.Cache, s.Workers, cancel,
                (open, tile) => s.Store?.Mesh(layer, tile, GroundTiles.Fingerprint(open, tile.X, tile.Z)));
            if (changed.Count != 0)
            {
                foreach (var (tile, mesh) in changed) meshes[tile] = mesh;
                cancel.ThrowIfCancellationRequested();
                var builder = new WorldBuilder(GroundTiles.Settings.SeamHeightTolerance);
                builder.Add(meshes.Where(p => p.Value != null).Select(p => (p.Key, p.Value!)).ToList());
                if (builder.World == null || builder.Locator == null) return null;
                var (world, areas) = new GroundLinker().Apply(builder.World, builder.Locator, s.State.Links);
                snapshot = basis with { World = world, Locator = builder.Locator, LinkAreas = areas };
            }
            lock (s.Gate)
            {
                if (session != s || s.Ended) return null;
                (state.Base, state.Snapshot) = (basis, snapshot);
            }
            return snapshot;
        }
    }
}
