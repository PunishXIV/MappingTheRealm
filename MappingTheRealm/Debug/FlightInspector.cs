using MappingTheRealm.Navigation.NavVolume;
using MappingTheRealm.Navigation.Render;
using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal sealed class FlightInspector(VoxelMap _vm, VoxelPathfind? _query, InspectorTree _tree, WorldOverlay _dd) : IDisposable
{
    private FlightPreview? preview;
    private MeshBatch? geometry;
    private MeshBatch? _flightSlice;
    private (int x, int y, int z) _flightSliceCell;
    private float _flightSliceHeight = 0.5f;
    private int _flightSliceRadius = 12;
    private int _flightSliceCount;
    private bool _showFlightSlice;
    private readonly List<(Vector3 min, Vector3 max, float distance)> nearby = [];
    private MeshBatch? _flyableVolume;
    private (int x, int y, int z) _flyableVolumeCell;
    private int _flyableVolumeRadius = 4;
    private int _flyableVolumeCount;
    private int _flyableVolumeTotal;
    private bool _showFlyableVolume;

    public void Dispose()
    {
        geometry?.Dispose();
        _flightSlice?.Dispose();
        _flyableVolume?.Dispose();
    }

    public void Draw()
    {
        using var nr = _tree.Node("Voxel map");
        if (!nr.Opened)
            return;

        preview ??= new(_vm);
        var player = _vm.FindLeafVoxel(Svc.Objects.LocalPlayer?.Position ?? default);
        foreach (var label in preview.Describe(player))
            _tree.Item(label);

        if (ImGui.SliderFloat(L.T("Flight slice height above player"), ref _flightSliceHeight, -10, 30))
        {
            _flightSlice?.Dispose();
            _flightSlice = null;
        }
        if (ImGui.SliderInt(L.T("Flight slice radius"), ref _flightSliceRadius, 2, 20))
        {
            _flightSlice?.Dispose();
            _flightSlice = null;
        }
        UiWidgets.SwitchLabel(L.T("Flight occupancy slice (orange free, red blocked)"), ref _showFlightSlice);
        ImGui.TextDisabled(L.T("Flight slice shows one horizontal layer of the flying collision map."));
        if (ImGui.SliderInt(L.T("Flyable volume radius"), ref _flyableVolumeRadius, 2, 8))
        {
            _flyableVolume?.Dispose();
            _flyableVolume = null;
        }
        if (UiWidgets.SwitchLabel(L.T("Flyable voxels around player (3D)"), ref _showFlyableVolume) && !_showFlyableVolume)
        {
            nearby.Clear();
            nearby.TrimExcess();
        }
        if (_showFlyableVolume)
            ImGui.TextDisabled(L.F($"Showing {_flyableVolumeCount} of {_flyableVolumeTotal} nearby free voxels"));

        DrawTile(_vm.RootTile, "Root tile");

        DrawQuery();
    }

    public void VisualizeVoxel(ulong voxel) => VisualizeCell(_vm.VoxelBounds(voxel, 0));

    public void DrawActiveOverlays()
    {
        if (_showFlightSlice)
            VisualizeFlightSlice();
        if (_showFlyableVolume)
            VisualizeFlyableVolume();
    }

    private void DrawTile(VoxelMap.Tile tile, string name)
    {
        using var row = _tree.Node($"{name}: {tile.BoundsMin:f3} - {tile.BoundsMax:f3} ({tile.Children.Length} subtiles)");
        if (row.Highlighted)
            VisualizeTile(tile);
        if (!row.Opened)
            return;

        for (int slot = 0; slot < tile.LevelDesc.NumCellsTotal; ++slot)
        {
            ushort code = tile.CellCode(slot);
            if (code < VoxelMap.VoxelOccupiedBit)
                continue;

            var cell = tile.LevelDesc.IndexToVoxel((ushort)slot);
            string label = L.F($"{cell.x}x{cell.y}x{cell.z}");
            if (code == ushort.MaxValue)
            {
                if (_tree.Item(label).Highlighted)
                    VisualizeCell(tile.CalculateSubdivisionBounds(cell));
                continue;
            }

            int child = code & VoxelMap.VoxelIdMask;
            if (!tile.HasBricks)
            {
                DrawTile(tile.Subdivision[child], $"{label} -> #{child}");
                continue;
            }

            ulong bits = tile.Brick(child);
            if (_tree.Item($"{label} -> brick #{child}: {bits:X16}").Highlighted)
                while (bits != 0)
                {
                    VisualizeCell(tile.CalculateBrickVoxelBounds(cell, (ushort)BitOperations.TrailingZeroCount(bits)));
                    bits &= bits - 1;
                }
        }
    }

    private static bool Intersects(Vector3 min, Vector3 max, Vector3 clipMin, Vector3 clipMax) =>
        min.X < clipMax.X && max.X > clipMin.X &&
        min.Y < clipMax.Y && max.Y > clipMin.Y &&
        min.Z < clipMax.Z && max.Z > clipMin.Z;

    private MeshBatch Upload(FlightPreview index)
    {
        var batch = new MeshBatch(_dd.RenderContext, 8, 12, Math.Max(1, index.BoxCount));
        try
        {
            using var writer = batch.Map();
            OverlayShapes.Cube(writer);
            index.Emit((min, max, color) => writer.AddInstance(OverlayShapes.Box(min, max, color)));
            return batch;
        }
        catch
        {
            batch.Dispose();
            throw;
        }
    }

    private void VisualizeTile(VoxelMap.Tile tile)
    {
        if (_dd.Pipeline == null || preview == null || preview.BoxCount == 0)
            return;

        geometry ??= Upload(preview);
        if (!preview.Ranges.TryGetValue(tile, out var range))
            return;

        _dd.Pipeline.Bind(_dd.RenderContext, false, false);
        geometry.Bind(_dd.RenderContext);
        if (tile != _vm.RootTile)
        {
            geometry.DrawManual(_dd.RenderContext, new MeshRange(0, 0, 12, range.first, range.count));
            return;
        }
        foreach (var chunk in preview.Chunks)
            if (InView(chunk.min, chunk.max))
                geometry.DrawManual(_dd.RenderContext, new MeshRange(0, 0, 12, chunk.first, chunk.count));
    }

    private bool InView(Vector3 min, Vector3 max)
    {
        var outside = 63;
        for (var z = 0; z < 2; ++z)
        for (var y = 0; y < 2; ++y)
        for (var x = 0; x < 2; ++x)
        {
            var p = Vector4.Transform(new Vector3(x == 0 ? min.X : max.X,
                y == 0 ? min.Y : max.Y, z == 0 ? min.Z : max.Z), _dd.ViewProj);
            var mask = 0;
            if (p.X < -p.W) mask |= 1;
            if (p.X > p.W) mask |= 2;
            if (p.Y < -p.W) mask |= 4;
            if (p.Y > p.W) mask |= 8;
            if (p.Z < 0) mask |= 16;
            if (p.Z > p.W) mask |= 32;
            outside &= mask;
            if (outside == 0)
                return true;
        }
        return false;
    }

    private void VisualizeFlightSlice()
    {
        if (_dd.Pipeline == null)
            return;
        var player = Svc.Objects.LocalPlayer?.Position ?? _dd.Origin;
        var min = _vm.RootTile.BoundsMin;
        var step = _vm.Levels[^1].CellSize;
        var cell = (
            x: (int)MathF.Floor((player.X - min.X) / step.X / 8) * 8,
            y: (int)MathF.Floor((player.Y + _flightSliceHeight - min.Y) / step.Y),
            z: (int)MathF.Floor((player.Z - min.Z) / step.Z / 8) * 8);
        if (_flightSlice == null || cell != _flightSliceCell)
        {
            _flightSlice?.Dispose();
            _flightSliceCell = cell;
            var halfX = (int)MathF.Ceiling(_flightSliceRadius / step.X);
            var halfZ = (int)MathF.Ceiling(_flightSliceRadius / step.Z);
            _flightSlice = new(_dd.RenderContext, 4, 2, (2 * halfX + 1) * (2 * halfZ + 1));
            using var builder = _flightSlice.Map();
            OverlayShapes.Quad(builder);
            var y = min.Y + (cell.y + 0.5f) * step.Y;
            var accent = WorldTravelTheme.Accent;
            for (var z = cell.z - halfZ; z <= cell.z + halfZ; ++z)
            for (var x = cell.x - halfX; x <= cell.x + halfX; ++x)
            {
                var center = new Vector3(min.X + (x + 0.5f) * step.X, y, min.Z + (z + 0.5f) * step.Z);
                var voxel = _vm.FindLeafVoxel(center);
                if (voxel.voxel == VoxelMap.InvalidVoxel)
                    continue;
                var color = voxel.empty ? new Vector4(accent.X, accent.Y, accent.Z, 0.7f)
                    : new Vector4(0.75f, 0.3f, 0.22f, 0.8f);
                builder.AddInstance(OverlayShapes.Plane(center, new(step.X * 0.48f, 0, 0),
                    new(0, 0, -step.Z * 0.48f), color));
            }
            _flightSliceCount = builder.NumInstances;
        }
        if (_flightSliceCount == 0)
            return;
        _dd.Pipeline.Bind(_dd.RenderContext, true, false);
        _flightSlice.Bind(_dd.RenderContext);
        _flightSlice.DrawManual(_dd.RenderContext, new MeshRange(0, 0, 2, 0, _flightSliceCount));
    }

    private void VisualizeFlyableVolume()
    {
        if (_dd.Pipeline == null)
            return;
        var player = Svc.Objects.LocalPlayer?.Position ?? _dd.Origin;
        var cell = ((int)MathF.Floor(player.X / 2), (int)MathF.Floor(player.Y / 2),
            (int)MathF.Floor(player.Z / 2));
        if (_flyableVolume == null || cell != _flyableVolumeCell)
        {
            _flyableVolume?.Dispose();
            _flyableVolumeCell = cell;
            var center = new Vector3((cell.Item1 + 0.5f) * 2, (cell.Item2 + 0.5f) * 2,
                (cell.Item3 + 0.5f) * 2);
            var radius = new Vector3(_flyableVolumeRadius);
            var clipMin = center - radius;
            var clipMax = center + radius;
            var boxes = nearby;
            boxes.Clear();
            foreach (var (voxel, empty) in _vm.RootTile.EnumerateLeafVoxels(clipMin, clipMax))
            {
                if (!empty)
                    continue;
                var bounds = _vm.VoxelBounds(voxel, 0);
                if (!Intersects(bounds.min, bounds.max, clipMin, clipMax))
                    continue;
                var min = Vector3.Max(bounds.min, clipMin);
                var max = Vector3.Min(bounds.max, clipMax);
                boxes.Add((min, max, Vector3.DistanceSquared((min + max) * 0.5f, player)));
            }
            boxes.Sort(static (a, b) => a.distance.CompareTo(b.distance));
            _flyableVolumeTotal = boxes.Count;
            _flyableVolumeCount = Math.Min(boxes.Count, 5000);
            _flyableVolume = new(_dd.RenderContext, 8, 12, Math.Max(_flyableVolumeCount, 1), 12);
            using var builder = _flyableVolume.Map();
            OverlayShapes.Cube(builder);
            builder.AddLine(0, 1);
            builder.AddLine(0, 2);
            builder.AddLine(0, 4);
            builder.AddLine(1, 3);
            builder.AddLine(1, 5);
            builder.AddLine(2, 3);
            builder.AddLine(2, 6);
            builder.AddLine(3, 7);
            builder.AddLine(4, 5);
            builder.AddLine(4, 6);
            builder.AddLine(5, 7);
            builder.AddLine(6, 7);
            for (var i = 0; i < _flyableVolumeCount; ++i)
                builder.AddInstance(OverlayShapes.Box(boxes[i].min, boxes[i].max,
                    WorldTravelTheme.Accent));
        }
        if (_flyableVolumeCount == 0)
            return;
        _dd.Pipeline.BindLines(_dd.RenderContext);
        _flyableVolume.DrawLines(_dd.RenderContext, 0, 12, 0, _flyableVolumeCount);
    }

    private int selectedQueryRow = -1;

    private void DrawQuery()
    {
        ReadOnlySpan<VoxelPathfind.Node> nodes = _query == null ? default : _query.NodeSpan;
        int? count = _query == null ? null : nodes.Length;
        using var section = _tree.Node($"Query nodes ({count})###query", nodes.IsEmpty);
        if (section.Highlighted && !nodes.IsEmpty)
            DrawNearbyNodes(nodes);
        if (!section.Opened || nodes.IsEmpty)
            return;

        var rows = ImGui.ImGuiListClipper();
        try
        {
            rows.Begin(nodes.Length);
            if ((uint)selectedQueryRow < (uint)nodes.Length)
                rows.ForceDisplayRangeByIndices(selectedQueryRow, selectedQueryRow + 1);
            while (rows.Step())
                for (int index = rows.DisplayStart; index < rows.DisplayEnd; index++)
                    DrawQueryRow(nodes, index);
        }
        finally
        {
            rows.Destroy();
        }
    }

    private void DrawQueryRow(ReadOnlySpan<VoxelPathfind.Node> nodes, int index)
    {
        var node = nodes[index];
        var bounds = _vm.VoxelBounds(node.Voxel, 0);
        var row = _tree.Item($"[{index}] {node.Voxel:X} ({bounds.min:f3}-{bounds.max:f3}), parent={node.ParentIndex}, g={node.GScore:f4}, h={node.HScore:f4}");
        if (row.Selected)
            selectedQueryRow = index;
        if (!row.Highlighted || (uint)node.ParentIndex >= (uint)nodes.Length)
            return;

        VisualizeCell(bounds);
        var parent = nodes[node.ParentIndex].Position;
        _dd.DrawWorldLine(parent, node.Position, 0xff00ffff);
        _dd.DrawWorldPointFilled(parent, 2, 0xff00ffff);
        _dd.DrawWorldPointFilled(node.Position, 2, 0xff0000ff);
    }

    private void DrawNearbyNodes(ReadOnlySpan<VoxelPathfind.Node> nodes)
    {
        var center = Svc.Objects.LocalPlayer?.Position ?? _dd.Origin;
        var radius = new Vector3(24);
        var min = center - radius;
        var max = center + radius;
        int remaining = 512;
        foreach (ref readonly var node in nodes)
        {
            var bounds = _vm.VoxelBounds(node.Voxel, 0);
            if (!Intersects(bounds.min, bounds.max, min, max))
                continue;
            VisualizeCell(bounds);
            if (--remaining == 0)
                break;
        }
    }

    private void VisualizeCell((Vector3 min, Vector3 max) bounds) => _dd.DrawBounds(bounds, 0xff0080ff);
}
