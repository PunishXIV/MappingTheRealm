using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;
using MappingTheRealm.IO;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal sealed class FishingMapWindow : Window
{
    private readonly GroundMeshManager ground;
    private readonly Action<uint, FishingFile.Stand> travelTo;
    private string fishingMapTitle = "";
    private readonly ZoneMapView view = new();
    private FishingFile.Stand? pressedStand;

    internal uint Territory { get; private set; }

    internal FishingMapWindow(GroundMeshManager ground, Action<uint, FishingFile.Stand> travelTo) : base(L.T("Fishing map") + "###MappingTheRealmFishingMap")
    {
        this.ground = ground;
        this.travelTo = travelTo;
        Size = new Vector2(560, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
        Flags = ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse | ImGuiWindowFlags.NoFocusOnAppearing;
        AllowClickthrough = true;
        AllowBackgroundBlur = false;
        RespectCloseHotkey = true;
    }

    internal void Open(uint territoryId, string territoryName)
    {
        Territory = territoryId;
        pressedStand = null;
        fishingMapTitle = territoryName;
        var currentMap = EnglishData.Row<Map>(Svc.ClientState.MapId);
        var zoneMap = currentMap?.TerritoryType.RowId == territoryId
            ? currentMap
            : EnglishData.Row<TerritoryType>(territoryId)?.Map.ValueNullable;
        view.Load(zoneMap);
        IsOpen = true;
    }

    public override void PreOpenCheck()
    {
        if (IsOpen && Territory != Svc.ClientState.TerritoryType)
            IsOpen = false;
    }

    public override void Draw()
    {
        ImGui.TextUnformatted(fishingMapTitle);
        var stands = ground.GetFishingPreview();
        if (stands is { IsCompletedSuccessfully: true })
            ImGui.TextDisabled(L.F($"{stands.Result.Length:N0} cast-checked positions. Grey: unconfirmed spot."));
        else if (stands?.Exception is { } error)
            ImGui.TextWrapped(L.Message(error.GetBaseException().Message));
        else
            ImGui.TextDisabled(stands == null
                ? ground.HasArchive ? L.T("No fishing preview for this zone.") : L.T("Waiting for the ground cache...")
                : L.T("Preparing fishing stands..."));

        var available = ImGui.GetContentRegionAvail();
        var size = new Vector2(MathF.Max(1, MathF.Min(available.X, available.Y)));
        var origin = ImGui.GetCursorScreenPos();
        if (!view.Draw(size)) return;
        var hovered = stands is { IsCompletedSuccessfully: true }
            ? DrawFishingMarkers(stands.Result, origin, size, view.Hovering) : null;
        if (ImGui.IsItemActivated()) pressedStand = hovered;
        if (view.Clicked && pressedStand is { } stand)
        {
            pressedStand = null;
            travelTo(Territory, stand);
        }
    }

    private FishingFile.Stand? DrawFishingMarkers(FishingFile.Stand[] stands, Vector2 origin, Vector2 size, bool hovering)
    {
        var draw = ImGui.GetWindowDrawList();
        var mouse = ImGui.GetMousePos();
        FishingFile.Stand? hoveredStand = null;
        var nearest = 36f;
        draw.PushClipRect(origin, origin + size, true);
        foreach (var stand in stands)
        {
            if (!view.Project(stand.Position, out var marker)) continue;
            draw.AddCircleFilled(marker, 3, 0xe0203028);
            draw.AddCircleFilled(marker, 2, stand.Spot == FishingAreas.Unconfirmed ? 0xffc9c1b6 : 0xffc9ea29);
            var distance = Vector2.DistanceSquared(marker, mouse);
            if (hovering && distance < nearest)
            {
                nearest = distance;
                hoveredStand = stand;
            }
        }
        draw.PopClipRect();
        if (hoveredStand is { } target)
            ImGui.SetTooltip(L.F($"{target.Spot}\nClick to travel here and face the water."));
        return hoveredStand;
    }
}
