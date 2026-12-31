using Dalamud.Bindings.ImGui;
using MappingTheRealm.Ground;
using MappingTheRealm.Navigation.Terrain;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal sealed partial class DebugGroundMesh
{
    private bool boundaries, picking, mouseDown;
    private Vector3? selected;
    private string selectionKey = "";
    private readonly List<int> nearby = [];
    private Vector2 nearCenter;
    private float nearRadius = -1;

    private void CollectNearby(NavWorld world, Vector3 position)
    {
        var center = new Vector2(position.X, position.Z);
        if (nearRadius == radius && Vector2.DistanceSquared(center, nearCenter) < 16) return;
        nearCenter = center;
        nearRadius = radius;
        nearby.Clear();
        float limit = (radius + 4) * (radius + 4);
        for (int i = 0; i < world.Tiles.Count; i++)
        {
            var tile = world.Tiles[i];
            if (DistanceToBoundsSquared(center.X, center.Y, tile.BoundsMin.X, tile.BoundsMax.X,
                tile.BoundsMin.Z, tile.BoundsMax.Z) <= limit) nearby.Add(i);
        }
    }

    private void DrawBoundaries(NavWorld world, Vector3 position)
    {
        float size = GroundTiles.TileSize;
        float y = position.Y + Lift;
        foreach (int i in nearby)
        {
            int id = world.Tiles[i].Id;
            float x = ((id & 2047) - 1024) * size;
            float z = ((id >> 11) - 1024) * size;
            drawer.DrawWorldQuad(new(x, y, z), new(x + size, y, z), new(x + size, y, z + size),
                new(x, y, z + size), 0xffe6bc50);
        }
    }

    private void Inspect(MeshSnapshot snapshot)
    {
        if (selectionKey != manager.CurrentKey)
        {
            selected = null;
            picking = false;
            selectionKey = manager.CurrentKey;
        }
        if (ImGui.Button(picking ? L.T("Cancel picking") : L.T("Pick polygon"))) picking = !picking;
        ImGui.SameLine();
        if (ImGui.Button(L.T("Clear selection"))) { picking = false; selected = null; }
        if (picking && WorldPicker.TryPoint(ref mouseDown, out var hit, out var clicked))
        {
            drawer.DrawWorldPointFilled(hit, 5, 0xff00ffff);
            if (clicked) { selected = hit; picking = false; }
        }
        if (selected is not { } point) return;
        var id = snapshot.Locator.Locate(point, 2);
        if (id == PolyRef.None) { ImGui.TextDisabled(L.T("No polygon within 2 m of the selected surface.")); return; }
        int index = PolyRef.Tile(id), poly = PolyRef.Poly(id);
        var tile = snapshot.World.Tiles[index];
        var seams = snapshot.World.Seams[index];
        ImGui.TextUnformatted(L.F($"Tile {tile.Id}    Polygon {poly}    Height {snapshot.Locator.HeightAt(id, point.X, point.Z):F3} m"));
        if (ImGui.CollapsingHeader(L.T("Walk connections and edges")))
        {
            for (int e = tile.PolyStart[poly]; e < tile.PolyStart[poly + 1]; e++)
            {
                ImGui.TextUnformatted(tile.EdgeKinds[e] == EdgeKind.Internal ?
                    L.F($"Edge {e} to polygon {tile.EdgeData[e]}") : L.F($"Edge {e}   {tile.EdgeKinds[e]}"));
                for (int j = seams.Start[e]; j < seams.Start[e + 1]; j++)
                {
                    long next = seams.Neighbour[j];
                    if (next != PolyRef.None)
                        ImGui.TextDisabled(L.F($"    Tile {snapshot.World.Tiles[PolyRef.Tile(next)].Id}    Polygon {PolyRef.Poly(next)}"));
                }
            }
        }
        var links = tile.Transfers;
        int first = links.PolyStart[poly], end = links.PolyStart[poly + 1];
        if (!ImGui.CollapsingHeader(L.F($"Outgoing transfers ({end - first})") + "###outgoing")) return;
        for (int i = first; i < end; i++)
        {
            ImGui.TextUnformatted(L.F($"{links.Kind[i]}  {links.Takeoff[i]:F2} to {links.Landing[i]:F2}"));
            if (!ImGui.IsItemHovered()) continue;
            drawer.DrawWorldPointFilled(links.Takeoff[i], 6, 0xff00ffff);
            drawer.DrawWorldPointFilled(links.Landing[i], 6, 0xff00ff00);
            drawer.DrawWorldLine(links.Takeoff[i], links.Landing[i], 0xffffffff);
        }
    }

    private void Highlight(MeshSnapshot snapshot, Vector3 point)
    {
        var id = snapshot.Locator.Locate(point, 2);
        if (id == PolyRef.None) return;
        var tile = snapshot.World.Tiles[PolyRef.Tile(id)];
        int poly = PolyRef.Poly(id);
        int start = tile.PolyStart[poly], end = tile.PolyStart[poly + 1];
        for (int e = start; e < end; e++)
            drawer.DrawWorldLine(Vertex(tile, tile.PolyVerts[e]),
                Vertex(tile, tile.PolyVerts[e + 1 == end ? start : e + 1]), 0xff00ffff, 3);
    }
}
