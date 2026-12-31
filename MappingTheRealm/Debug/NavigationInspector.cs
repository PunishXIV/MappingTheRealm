using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using MappingTheRealm.Navigation.NavVolume;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal sealed class NavigationInspector : IDisposable
{
    private readonly TerritoryNavigation territory;
    private readonly WorldOverlay overlay;
    private readonly InspectorTree tree = new();
    private FlightInspector? volume;
    private LinkInspector? links;
    private Vector3? surface, probe, origin, landing;
    private float altitude = 3;
    private bool picking, wasDown;
    private ulong voxel = VoxelMap.InvalidVoxel;
    private string? result;

    internal NavigationInspector(WorldOverlay overlay, TerritoryNavigation territory)
    {
        this.overlay = overlay;
        this.territory = territory;
        territory.OnMapChanged += Reset;
        territory.OnTilesRebuilt += ResetLinks;
    }

    public void Dispose()
    {
        territory.OnMapChanged -= Reset;
        territory.OnTilesRebuilt -= ResetLinks;
        Reset(null, null);
    }

    private void Reset(TerritoryMap? map, FlightQuery? query)
    {
        volume?.Dispose();
        volume = null;
        picking = false;
        surface = probe = origin = landing = null;
        result = null;
        links = null;
    }

    private void ResetLinks(IReadOnlyList<(Vector2 Min, Vector2 Max)> tiles, IReadOnlyList<Vector3> changes)
        => Reset(null, null);

    internal void DrawActiveVoxelOverlays() => volume?.DrawActiveOverlays();

    internal void Draw()
    {
        if (territory.Map?.Volume is not { } grid || territory.Query is not { } query)
        {
            ImGui.TextDisabled(L.T("No flight volume loaded for this territory."));
            return;
        }
        UiWidgets.SwitchLabel(L.T("Use raycasts for flight routing"), ref territory.UseRaycasts);
        volume ??= new(grid, query.VolumeQuery, tree, overlay);
        Probe(grid, volume);
        volume.Draw();
    }

    internal void DrawLinks()
    {
        if (territory.Map is not { } map) return;
        links ??= new(map, overlay);
        links.Draw();
    }

    private void Probe(VoxelMap grid, FlightInspector inspector)
    {
        ImGui.Separator();
        ImGui.TextUnformatted(L.T("Flight probe"));
        if (ImGui.Button(picking ? L.T("Cancel picking") : L.T("Pick surface"))) picking = !picking;
        ImGui.SameLine();
        if (ImGui.Button(L.T("Use player position"))) surface = Svc.Objects.LocalPlayer?.Position;
        ImGui.SameLine();
        if (ImGui.Button(L.T("Clear probe")))
        {
            surface = probe = origin = landing = null;
            result = null;
            picking = false;
        }
        if (picking && WorldPicker.TryPoint(ref wasDown, out var hit, out var clicked))
        {
            overlay.DrawWorldPointFilled(hit, 5, 0xff00ffff);
            if (clicked) { surface = hit; picking = false; }
        }
        ImGui.SetNextItemWidth(200);
        ImGui.SliderFloat(L.T("Height above surface"), ref altitude, 0, 100, "%.1f m");
        if (surface is not { } point) return;
        var target = point + Vector3.UnitY * altitude;
        overlay.DrawWorldPointFilled(target, 5, 0xff00ffff);
        if (probe != target || ImGui.Button(L.T("Retest from player")))
        {
            probe = target;
            var cell = grid.FindLeafVoxel(target);
            voxel = cell.voxel;
            landing = territory.FindPointOnFloor(target);
            origin = Svc.Objects.LocalPlayer?.Position;
            result = voxel == VoxelMap.InvalidVoxel ? L.T("Outside flight volume") :
                !cell.empty ? L.T("Occupied voxel") : L.T("Free voxel");
            if (cell.empty && voxel != VoxelMap.InvalidVoxel && origin is { } from)
            {
                var start = grid.FindLeafVoxel(from);
                result += !start.empty || start.voxel == VoxelMap.InvalidVoxel ? L.T(" / player outside free space") :
                    VoxelSearch.LineOfSight(grid, start.voxel, voxel, from, target) ? L.T(" / clear ray") : L.T(" / blocked ray");
            }
        }
        ImGui.TextUnformatted(L.F($"{result}    Voxel {voxel:X}    {target:F2}"));
        if (voxel != VoxelMap.InvalidVoxel) inspector.VisualizeVoxel(voxel);
        if (origin is { } source) overlay.DrawWorldLine(source, target, 0xffffffff);
        if (landing is { } floor)
        {
            ImGui.TextUnformatted(L.F($"Ground below probe    {floor:F2}"));
            overlay.DrawWorldPointFilled(floor, 5, 0xff00ff00);
            overlay.DrawWorldLine(target, floor, 0xff00ff00);
        }
        else ImGui.TextDisabled(L.T("No landing floor found."));
    }
}
