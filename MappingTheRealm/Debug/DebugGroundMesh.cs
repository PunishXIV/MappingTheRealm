using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using MappingTheRealm.Ground;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Render;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal sealed partial class DebugGroundMesh(WorldOverlay drawer, TerritoryNavigation manager) : IDisposable
{
    private const int MaxEdges = 20_000;
    private const float Lift = 0.04f;
    private sealed record TileMesh(NavTile Tile, SeamPieces Seams, MeshBatch Data, int[] LineOffsets);
    private readonly Dictionary<int, TileMesh> tiles = [];
    private readonly List<int> staleTiles = [];
    private readonly Stopwatch watch = new();
    private ulong? meshSceneHash;
    private NavWorld? meshWorld;
    private IReadOnlyList<Waypoint>? previewRoute;
    private string previewKey = "";
    private float radius = 30;
    private bool outlines, fill, transfers, guards, furnitureBounds, followingRoute, preview, detail, keepDrawing;
    private int edgesDrawn;
    private bool capped;
    private double frameMs;

    internal bool KeepDrawingWhenClosed => keepDrawing;
    internal bool ShowFollowingRoute => followingRoute;
    internal IReadOnlyList<Waypoint>? PreviewRoute => preview && previewKey == manager.CurrentKey ? previewRoute : null;
    internal void SetPreviewRoute(IReadOnlyList<Waypoint> route)
    {
        previewRoute = route;
        previewKey = manager.CurrentKey;
    }

    public void Dispose()
    {
        foreach (var entry in tiles.Values)
            entry.Data.Dispose();
        tiles.Clear();
        meshWorld = null;
        nearRadius = -1;
    }

    public void Draw()
    {
        var ground = manager.Ground;
        var snapshot = ground?.Current;
        if (ground != null)
        {
            var progress = ground.Progress;
            ImGui.TextWrapped(L.Message(ground.Status));
            ImGui.TextDisabled(L.F($"{progress.Meshed:N0} / {progress.Total:N0} tiles    {progress.Polygons:N0} polygons"));
        }
        else ImGui.TextDisabled(L.T("No ground data available."));
        var world = snapshot?.World;
        if (snapshot != null)
            Inspect(snapshot);
        else
            selected = null;

        var player = Svc.Objects.LocalPlayer;
        if (snapshot is not null && player is not null)
        {
            var position = player.Position;
            var located = snapshot.Locator.Locate(position, 2);
            if (located != PolyRef.None)
            {
                var tile = world!.Tiles[PolyRef.Tile(located)];
                var poly = PolyRef.Poly(located);
                var height = snapshot.Locator.HeightAt(located, position.X, position.Z);
                var raster = tile.DetailRasters.Length > poly && tile.DetailRasters[poly].Offset >= 0;
                ImGui.TextWrapped(L.F($"Player    Tile {tile.Id}    Polygon {poly}    Height {height:F2} m    Offset {position.Y - height:+0.00;-0.00;0.00} m    Detail raster"));
                ImGui.SameLine();
                DestinationTable.StatusIcon(raster, inline: true);
            }
            else
            {
                ImGui.TextUnformatted(L.T("Locate (2 m): none"));
                if (snapshot.Locator.Nearest(position, new Vector2(5), 5, out var nearest, out var point) &&
                    Vector3.DistanceSquared(position, point) <= 25)
                    ImGui.TextUnformatted(L.F($"Locate here: none; nearest within 5 m: tile {world!.Tiles[PolyRef.Tile(nearest)].Id}, polygon {PolyRef.Poly(nearest)}, height {point.Y:F2}"));
                else
                    ImGui.TextUnformatted(L.T("Locate here: none; no polygon within 5 m"));
            }
        }
        else
            ImGui.TextUnformatted(L.T("Locate here: no player or ground snapshot"));

        ImGui.Separator();
        UiWidgets.SwitchLabel(L.T("Tile boundaries"), ref boundaries);
        UiWidgets.SwitchLabel(L.T("Polygon outlines"), ref outlines);
        UiWidgets.SwitchLabel(L.T("Polygon fill"), ref fill);
        UiWidgets.SwitchLabel(L.T("Transfers"), ref transfers);
        var preferences = NavigationPreferences.Current;
        if (UiWidgets.SwitchLabel(L.T("Fishing stands"), ref preferences.Display.ShowFishingInWorld))
            preferences.NotifyModified();
        if (preferences.Display.ShowFishingInWorld)
        {
            var stands = ground?.GetFishingPreview();
            if (stands is { IsCompletedSuccessfully: true })
                ImGui.TextDisabled(L.F($"{stands.Result.Length:N0} cast-checked positions. Pink: unconfirmed spot. Lines show facing."));
            else if (stands?.Exception is { } error)
                ImGui.TextWrapped(L.Message(error.GetBaseException().Message));
            else
                ImGui.TextDisabled(stands == null
                    ? ground?.HasArchive == true ? L.T("No fishing preview for this zone.") : L.T("Waiting for the ground cache...")
                    : L.T("Preparing fishing stands..."));
        }
        UiWidgets.SwitchLabel(L.T("Collider guard areas"), ref guards);
        UiWidgets.SwitchLabel(L.T("Show furniture AABBs"), ref furnitureBounds);
        if (furnitureBounds)
            ImGui.TextDisabled(ground?.Furniture is null ? L.T("No housing collision data loaded.") :
                L.T("Orange shows placed items. Cyan shows plot exteriors. Boxes show bounds only."));
        UiWidgets.SwitchLabel(L.T("Following route"), ref followingRoute);
        UiWidgets.SwitchLabel(L.T("Last ground jump preview route"), ref preview);
        UiWidgets.SwitchLabel(L.T("Located polygon detail heights"), ref detail);
        UiWidgets.SwitchLabel(L.T("Keep drawing when closed"), ref keepDrawing);
        ImGui.SliderFloat(L.T("Radius (m)"), ref radius, 5, 150, "%.0f");
        if (outlines) ImGui.TextWrapped(L.T("Edges    White internal, green seam, red wall, orange ledge, yellow step, blue water"));
        if (transfers) ImGui.TextWrapped(L.T("Transfers    Orange drop, magenta jump, cyan walking, yellow standing, red sprint"));
        ImGui.TextUnformatted(L.F($"Last world draw: {frameMs:F2} ms; {edgesDrawn} lines/edges") + (capped ? L.T(" (20,000 overlay cap hit)") : ""));
    }

    internal void ReleaseInactive()
    {
        picking = false;
        if (meshWorld != null && !ReferenceEquals(meshWorld, manager.Ground?.Current?.World))
            Dispose();
    }

    public void DrawWorld(IReadOnlyList<Waypoint>? route)
    {
        watch.Restart();
        edgesDrawn = 0;
        capped = false;
        var snapshot = manager.Ground?.Current;
        var player = Svc.Objects.LocalPlayer;
        if (snapshot is null || player is null)
        {
            if (snapshot is null && meshWorld is not null)
            {
                Dispose();
                meshSceneHash = null;
            }
            frameMs = watch.Elapsed.TotalMilliseconds;
            return;
        }
        var position = player.Position;
        var world = snapshot.World;
        if (meshSceneHash != snapshot.SceneHash)
        {
            Dispose();
            meshSceneHash = snapshot.SceneHash;
        }
        if (!ReferenceEquals(meshWorld, world))
        {
            staleTiles.Clear();
            foreach (var entry in tiles)
                if (entry.Key >= world.Tiles.Count || !ReferenceEquals(entry.Value.Tile, world.Tiles[entry.Key]) ||
                    !ReferenceEquals(entry.Value.Seams, world.Seams[entry.Key]))
                    staleTiles.Add(entry.Key);
            for (var i = 0; i < staleTiles.Count; i++)
            {
                tiles[staleTiles[i]].Data.Dispose();
                tiles.Remove(staleTiles[i]);
            }
            meshWorld = world;
            nearRadius = -1;
        }
        var radiusSquared = radius * radius;
        if (fill || outlines || transfers || boundaries)
            CollectNearby(world, position);
        if (selected is { } point && selectionKey == manager.CurrentKey)
            Highlight(snapshot, point);
        if (boundaries)
            DrawBoundaries(world, position);
        if (drawer.Pipeline is not null)
        {
            if (fill || outlines || transfers)
            {
                foreach (var ti in nearby)
                {
                    var tile = world.Tiles[ti];
                    if (DistanceToBoundsSquared(position.X, position.Z, tile.BoundsMin.X, tile.BoundsMax.X, tile.BoundsMin.Z, tile.BoundsMax.Z) > radiusSquared)
                        continue;
                    var mesh = TileFor(ti, tile, world.Seams[ti]);
                    if (fill)
                    {
                        drawer.Pipeline.Bind(drawer.RenderContext, false, false);
                        mesh.Data.Bind(drawer.RenderContext);
                        mesh.Data.DrawManual(drawer.RenderContext, mesh.Data.Meshes[0]);
                    }
                }
            }
            if (outlines || transfers)
            {
                drawer.Pipeline.BindLines(drawer.RenderContext);
                if (outlines || transfers)
                {
                    foreach (var ti in nearby)
                    {
                        var tile = world.Tiles[ti];
                        if (DistanceToBoundsSquared(position.X, position.Z, tile.BoundsMin.X, tile.BoundsMax.X, tile.BoundsMin.Z, tile.BoundsMax.Z) > radiusSquared)
                            continue;
                        var mesh = TileFor(ti, tile, world.Seams[ti]);
                        for (var group = 0; group < 12; group++)
                        {
                            if (group < 7 ? !outlines : !transfers)
                                continue;
                            var count = mesh.LineOffsets[group + 1] - mesh.LineOffsets[group];
                            mesh.Data.DrawLines(drawer.RenderContext, mesh.LineOffsets[group], count, group + 1);
                            edgesDrawn += count;
                        }
                    }
                }
            }
        }
        var overlayCount = DrawFishingStands();
        if (transfers && route != null)
        {
            var color = TransferColor(TransferKind.Drop);
            for (int i = 0; i < route.Count && overlayCount < MaxEdges; i++)
            {
                var takeoff = route[i];
                if (takeoff.Transfer is not { Plan.WalkOffDrop: > 0 } drop ||
                    Math.Min(Vector3.DistanceSquared(takeoff.Position, position), Vector3.DistanceSquared(drop.Landing, position)) > radiusSquared)
                    continue;
                drawer.DrawWorldLine(takeoff.Position, drop.Landing, color, 2);
                drawer.DrawWorldPointFilled(takeoff.Position, 4, color);
                drawer.DrawWorldPointFilled(drop.Landing, 4, color);
                overlayCount++;
            }
        }
        capped |= overlayCount >= MaxEdges;
        if (guards)
        {
            var areas = manager.GroundGuardAreas;
            for (var i = 0; i < areas.Count && !capped; i++)
            {
                var (min, max) = areas[i];
                if (DistanceToBoundsSquared(position.X, position.Z, min.X, max.X, min.Y, max.Y) > radiusSquared)
                    continue;
                var y = position.Y + 0.05f;
                var a = new Vector3(min.X, y, min.Y); var b = new Vector3(max.X, y, min.Y);
                var c = new Vector3(max.X, y, max.Y); var d = new Vector3(min.X, y, max.Y);
                if (overlayCount + 4 > MaxEdges) { capped = true; break; }
                drawer.DrawWorldQuad(a, b, c, d, 0xff0080ff);
                overlayCount += 4;
            }
        }
        if (furnitureBounds && manager.Ground?.Furniture is { } furniture)
        {
            for (var i = 0; i < furniture.Inputs.Count; i++)
            {
                var part = furniture.Inputs[i].Instance;
                var bounds = part.Bounds;
                if (DistanceToBoundsSquared(position.X, position.Z, bounds.Min.X, bounds.Max.X, bounds.Min.Z, bounds.Max.Z) > radiusSquared)
                    continue;
                if (overlayCount + 12 > MaxEdges) { capped = true; break; }
                var exterior = manager.Plots?.IsExterior(part.Key) == true;
                drawer.DrawBounds((bounds.Min, bounds.Max), exterior ? 0xffffdd36u : 0xff409fffu);
                overlayCount += 12;
            }
        }
        if (detail)
        {
            var located = snapshot.Locator.Locate(selected ?? position, 2);
            if (located != PolyRef.None)
            {
                var tile = world.Tiles[PolyRef.Tile(located)];
                var poly = PolyRef.Poly(located);
                if (tile.DetailRasters.Length > poly)
                {
                    var raster = tile.DetailRasters[poly];
                    if (raster.Offset >= 0)
                        for (var z = 0; z < raster.Nz && !capped; z++)
                            for (var x = 0; x < raster.Nx && !capped; x++)
                            {
                                var height = tile.DetailHeight(poly, raster.Offset + z * raster.Nx + x);
                                if (!float.IsNaN(height))
                                {
                                    if (overlayCount == MaxEdges) { capped = true; break; }
                                    drawer.DrawWorldPointFilled(new(raster.OriginX + x * raster.Spacing, height + Lift, raster.OriginZ + z * raster.Spacing), 2, 0xff00ffff);
                                    overlayCount++;
                                }
                            }
                }
            }
        }
        edgesDrawn += overlayCount;
        frameMs = watch.Elapsed.TotalMilliseconds;
    }

    internal int DrawFishingStands()
    {
        if (!NavigationPreferences.Current.Display.ShowFishingInWorld || Svc.Objects.LocalPlayer is not { } player ||
            manager.Ground?.GetFishingPreview(Svc.ClientState.TerritoryType) is not { IsCompletedSuccessfully: true } stands)
            return 0;

        var position = player.Position;
        var radiusSquared = radius * radius;
        var drawn = 0;
        foreach (var stand in stands.Result)
        {
            if (Vector3.DistanceSquared(position, stand.Position) > radiusSquared) continue;
            var feet = stand.Position + Vector3.UnitY * Lift;
            var (sin, cos) = MathF.SinCos(stand.Yaw);
            var facing = feet + new Vector3(sin, 0, cos) * 1.2f;
            const uint outline = 0xff141016;
            var color = stand.Spot == FishingAreas.Unconfirmed ? 0xffd635ffu : 0xffffe622u;
            drawer.DrawWorldLine(feet, facing, outline, 5);
            drawer.DrawWorldLine(feet, facing, color, 2);
            drawer.DrawWorldPointFilled(feet, 6, outline);
            drawer.DrawWorldPointFilled(feet, 4, color);
            drawn += 4;
            if (drawn >= MaxEdges) break;
        }
        return drawn;
    }

    private TileMesh TileFor(int index, NavTile tile, SeamPieces seams)
    {
        if (tiles.TryGetValue(index, out var cached) && ReferenceEquals(cached.Tile, tile) && ReferenceEquals(cached.Seams, seams))
            return cached;
        cached?.Data.Dispose();
        var links = tile.Transfers;
        var data = new MeshBatch(drawer.RenderContext, Math.Max(1, tile.VertexCount + seams.Neighbour.Length * 2 + links.Count * 9),
            Math.Max(1, tile.PolyVerts.Length - tile.PolyCount * 2), 13,
            Math.Max(1, tile.PolyVerts.Length + seams.Neighbour.Length + links.Count * 8));
        var offsets = new int[13];
        using (var builder = data.Map())
        {
            builder.AddInstance(new(Matrix4x3.Identity, IntColor(index, 0.75f)));
            for (var kind = 0; kind < 7; kind++)
                builder.AddInstance(new(Matrix4x3.Identity, Color(EdgeColor((EdgeKind)kind))));
            for (var kind = 0; kind < 5; kind++)
                builder.AddInstance(new(Matrix4x3.Identity, Color(TransferColor((TransferKind)kind))));
            for (var v = 0; v < tile.VertexCount; v++)
                builder.AddVertex(Vertex(tile, v));
            for (var p = 0; p < tile.PolyCount; p++)
            {
                var start = tile.PolyStart[p]; var end = tile.PolyStart[p + 1];
                for (var e = start + 1; e + 1 < end; e++)
                    builder.AddTriangle(tile.PolyVerts[start], tile.PolyVerts[e], tile.PolyVerts[e + 1]);
            }
            System.Diagnostics.Debug.Assert(builder.NumPrimitives == tile.PolyVerts.Length - tile.PolyCount * 2);
            builder.AddMesh(0, 0, builder.NumPrimitives, 0, 1);
            for (var group = 0; group < 7; group++)
            {
                offsets[group] = builder.NumLines;
                for (var p = 0; p < tile.PolyCount; p++)
                {
                    var start = tile.PolyStart[p]; var end = tile.PolyStart[p + 1];
                    for (var e = start; e < end; e++)
                    {
                        if (tile.EdgeKinds[e] != (EdgeKind)group || group == 0 && tile.EdgeData[e] < p)
                            continue;
                        var a = tile.PolyVerts[e]; var b = tile.PolyVerts[e + 1 < end ? e + 1 : start];
                        if (group != 1)
                        {
                            builder.AddLine(a, b);
                            continue;
                        }
                        if (seams.Start[e] == seams.Start[e + 1])
                        {
                            builder.AddLine(a, b);
                            continue;
                        }
                        for (var part = seams.Start[e]; part < seams.Start[e + 1]; part++)
                        {
                            System.Diagnostics.Debug.Assert(seams.T0[part] >= 0 && seams.T0[part] < seams.T1[part] && seams.T1[part] <= 1);
                            AddSegment(builder, Vector3.Lerp(Vertex(tile, a), Vertex(tile, b), seams.T0[part]),
                                Vector3.Lerp(Vertex(tile, a), Vertex(tile, b), seams.T1[part]));
                        }
                    }
                }
            }
            for (var kind = 0; kind < 5; kind++)
            {
                offsets[kind + 7] = builder.NumLines;
                for (var i = 0; i < links.Count; i++)
                    if ((int)links.Kind[i] == kind)
                        AddArc(builder, links.Takeoff[i], links.Landing[i]);
            }
            offsets[12] = builder.NumLines;
        }
        cached = new(tile, seams, data, offsets);
        tiles[index] = cached;
        return cached;
    }


    private static void AddSegment(MeshBatch.Writer builder, Vector3 a, Vector3 b)
    {
        var first = builder.NumVertices;
        builder.AddVertex(a);
        builder.AddVertex(b);
        builder.AddLine(first, first + 1);
    }

    private static void AddArc(MeshBatch.Writer builder, Vector3 takeoff, Vector3 landing)
    {
        var delta = landing - takeoff;
        var height = 0.18f * delta.Length();
        var first = builder.NumVertices;
        for (var i = 0; i <= 8; i++)
        {
            var u = 0.05f + i * (0.9f / 8);
            var point = takeoff + u * delta;
            var arc = u * 2 - 1;
            point.Y += height * (1 - arc * arc);
            builder.AddVertex(point);
            if (i > 0)
                builder.AddLine(first + i - 1, first + i);
        }
    }

    private static Vector4 Color(uint abgr) => new((abgr & 255) / 255f, ((abgr >> 8) & 255) / 255f,
        ((abgr >> 16) & 255) / 255f, (abgr >> 24) / 255f);

    private static Vector3 Vertex(NavTile tile, int v) => new(tile.X[v], tile.Y[v] + Lift, tile.Z[v]);

    private static float DistanceToBoundsSquared(float x, float z, float minX, float maxX, float minZ, float maxZ)
    {
        var dx = MathF.Max(MathF.Max(minX - x, x - maxX), 0);
        var dz = MathF.Max(MathF.Max(minZ - z, z - maxZ), 0);
        return dx * dx + dz * dz;
    }

    private static uint EdgeColor(EdgeKind kind) => kind switch
    {
        EdgeKind.Internal => 0x88ffffff,
        EdgeKind.Seam => 0xff00ff00,
        EdgeKind.Obstacle or EdgeKind.Wall => 0xff0000ff,
        EdgeKind.Ledge => 0xff0080ff,
        EdgeKind.StepUp => 0xff00ffff,
        _ => 0xffff8000,
    };

    private static uint TransferColor(TransferKind kind) => kind switch
    {
        TransferKind.Drop => 0xff0080ff,
        TransferKind.Jump => 0xffff00ff,
        TransferKind.WalkJump => 0xffffff00,
        TransferKind.SprintJump => 0xff2020ff,
        TransferKind.Link => 0xffffffff,
        _ => 0xff00ffff,
    };

    private static Vector4 IntColor(int v, float a)
    {
        static float Channel(ulong value, int low, int high)
            => .25f + ((value >> low) & 1) * .25f + ((value >> high) & 1) * .5f;

        var bits = (ulong)v;
        float r = Channel(bits, 1, 3);
        float g = Channel(bits, 2, 4);
        float b = Channel(bits, 0, 5);
        return new(r, g, b, a);
    }
}
