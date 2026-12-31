using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using MappingTheRealm.IO;
using MappingTheRealm.Navigation.Terrain;

namespace MappingTheRealm.Navigation;

internal sealed partial class GameFishingMap(NavigationSession session, TravelUI.WorldTravelUI travel, MapTools tools)
{
    private const float TextureSize = 2048;
    private readonly MapLegend legend = new();
    private readonly RemoteMapPaths remotePaths = new();
    private bool leftDown;
    private readonly HashSet<(int X, int Y)> occupied = [];
    private (uint Territory, uint Map, Vector2 Mouse, FishingFile.Stand Stand)? pressedStand;

    internal void CancelPending()
    {
        pressedStand = null;
        reachability.StopProbe();
        remotePaths.Clear();
    }

    internal void Draw()
    {
        BeginOverlay();
        try { DrawMap(); }
        finally
        {
            ImGui.End();
            remotePaths.EndFrame();
        }
        tools.DrawSelection();
    }

    private static void BeginOverlay()
    {
        ImGuiHelpers.ForceNextWindowMainViewport();
        ImGui.SetNextWindowPos(ImGuiHelpers.MainViewport.Pos);
        ImGui.SetNextWindowSize(ImGuiHelpers.MainViewport.Size);
        using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, Vector2.Zero);
        ImGui.Begin("##MtrAreaMap", ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoInputs | ImGuiWindowFlags.NoBackground |
            ImGuiWindowFlags.NoMove | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoDocking |
            ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoBringToFrontOnFocus);
    }

    private unsafe void DrawMap()
    {
        var pressed = pressedStand;
        pressedStand = null;
        var down = Debug.WorldPicker.IsDown(1);
        var justPressed = down && !leftDown;
        var justReleased = !down && leftDown;
        leftDown = down;
        var input = UIInputData.Instance();
        var focused = input != null && input->CursorInputs.IsGameWindowFocused || Debug.WorldPicker.GameFocused;
        tools.BeginFrame(focused);
        var settings = NavigationPreferences.Current.Display;
        if (!settings.ShowReachable || Svc.Objects.LocalPlayer == null || reachability.Expired) reachability.Clear();
        if (!(tools.Enabled || settings.ShowFishingOnGameMap || settings.ShowExploration || settings.ShowPreviewRoute || settings.ShowLiveRoute || settings.ShowReachable) ||
            !AddonHelper.TryGetAddonByName("AreaMap", out AddonAreaMap* addon) ||
            !AddonHelper.IsAddonReady(&addon->AtkUnitBase))
            return;

        var agent = AgentMap.Instance();
        var territory = (uint)Svc.ClientState.TerritoryType;
        if (territory == 0 || agent == null || agent->SelectedMapId == 0 || agent->SelectedMapSizeFactor <= 0)
            return;

        var component = addon->ComponentMap;
        if (component == null || component->OwnerNode == null || !(component->MapScale > 0))
            return;
        var owner = &component->OwnerNode->AtkResNode;
        var uiScale = new Vector2(owner->Transform.M11, owner->Transform.M22);
        var viewport = ImGuiHelpers.MainViewport;
        var clipMin = viewport.Pos + new Vector2(owner->ScreenX, owner->ScreenY);
        var clipMax = clipMin + new Vector2(owner->Width, owner->Height) * uiScale;
        var textureSpan = TextureSize * component->MapScale * uiScale;
        var textureOrigin = TextureOrigin(clipMin, uiScale, new(component->MapWidth, component->MapHeight),
            new(component->MapOffsetX, component->MapOffsetY), component->MapScale);
        if (!(clipMin.X < clipMax.X && clipMin.Y < clipMax.Y) ||
            !float.IsFinite(textureOrigin.X + textureOrigin.Y + textureSpan.X + textureSpan.Y))
            return;

        var mapOffset = new Vector2(-agent->SelectedOffsetX, -agent->SelectedOffsetY);
        var mapScale = agent->SelectedMapSizeFactor / 100f;
        var mouse = ImGui.GetMousePos();
        var stage = FFXIVClientStructs.FFXIV.Component.GUI.AtkStage.Instance();
        var hit = stage == null || stage->AtkCollisionManager == null ? null : stage->AtkCollisionManager->IntersectingAddon;
        var hovering = (hit == null || hit == &addon->AtkUnitBase) && focused &&
            mouse.X >= clipMin.X && mouse.X < clipMax.X && mouse.Y >= clipMin.Y && mouse.Y < clipMax.Y &&
            !(ImGui.IsWindowHovered(ImGuiHoveredFlags.AnyWindow) && ImGui.GetIO().WantCaptureMouse);
        FishingFile.Stand? hoveredStand = null;
        var nearest = 36f;
        var draw = ImGui.GetWindowDrawList();
        draw.PushClipRect(clipMin, clipMax, true);
        var local = agent->CurrentTerritoryId == territory && agent->SelectedMapId == agent->CurrentMapId;
        legend.Begin();
        var view = new MapView(textureOrigin, textureSpan, mapOffset, mapScale, mouse, hovering && !legend.Contains(mouse), legend);
        FishingFile.Stand[] stands = [];
        try
        {
            if (settings.ShowReachable && local) reachability.Draw(session, view);
            if (settings.ShowExploration) DrawExploration(view, agent->SelectedMapId);
            if (settings.ShowPreviewRoute || settings.ShowLiveRoute) DrawRoutes(view, agent->SelectedMapId, local);
            if (local && settings.ShowFishingOnGameMap &&
                session.Ground.GetFishingPreview(territory) is { IsCompletedSuccessfully: true } preview)
            {
                stands = preview.Result;
                occupied.Clear();
                DrawSpots(unconfirmed: false, MapLegend.Fishing);
                DrawSpots(unconfirmed: true, MapLegend.Unconfirmed);
            }
            var handled = tools.Enabled && tools.Handle(view,agent->SelectedMapId,local,justPressed,justReleased);
            legend.Draw(draw, clipMin, clipMax);
            if (handled) return;
        }
        finally { draw.PopClipRect(); }
        if (stands.Length > 0 && hovering && !legend.Contains(mouse))
        {
            var mapId = (uint)agent->SelectedMapId;
            if (justPressed)
                pressed = hoveredStand is { } target ? (territory, mapId, mouse, target) : null;
            if (pressed is { } selection && selection.Territory == territory && selection.Map == mapId &&
                Vector2.DistanceSquared(selection.Mouse, mouse) <= 36f)
            {
                if (justReleased)
                    session.TravelToFishingStand(territory, selection.Stand);
                else if (leftDown)
                    pressedStand = selection;
            }
            if (hoveredStand is { } hovered && !leftDown)
                ImGui.SetTooltip(L.F($"{hovered.Spot}\nClick to travel here and face the water."));
        }

        void DrawSpots(bool unconfirmed, uint color)
        {
            var before = occupied.Count;
            foreach (var stand in stands)
            {
                if ((stand.Spot == FishingAreas.Unconfirmed) != unconfirmed) continue;
                var uv = MapUtils.WorldToMapUv(new(stand.Position.X, stand.Position.Z), mapOffset, mapScale);
                if (uv.X is < 0 or > 1 || uv.Y is < 0 or > 1) continue;
                var point = textureOrigin + uv * textureSpan;
                if (point.X < clipMin.X || point.X >= clipMax.X || point.Y < clipMin.Y || point.Y >= clipMax.Y ||
                    !occupied.Add(((int)((point.X - clipMin.X) / 4), (int)((point.Y - clipMin.Y) / 4))))
                    continue;
                draw.AddCircleFilled(point, 2, color, 6);
                if (!hovering) continue;
                var distance = Vector2.DistanceSquared(point, mouse);
                if (distance < nearest)
                {
                    nearest = distance;
                    hoveredStand = stand;
                }
            }
            if (occupied.Count > before) legend.Mark(color);
        }
    }

    internal static Vector2 TextureOrigin(Vector2 clipOrigin, Vector2 uiScale, Vector2 mapSize, Vector2 mapOffset, float zoom) =>
        clipOrigin + (mapSize / 2 - (new Vector2(TextureSize / 2) + mapOffset) * zoom) * uiScale;
}
