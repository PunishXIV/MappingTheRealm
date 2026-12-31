using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Game.Gui.ContextMenu;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Navigation.TravelUI;

namespace MappingTheRealm.Navigation;

internal sealed partial class MapTools(NavigationSession session, WorldTravelUI travel, QuestGuideButton guide) : Window(L.T("Map inspector") + "###MtrPoint")
{
    private MappingPluginConfiguration Config => session.Travel.Shared;
    private readonly MapPolygon polygon = new();
    private (uint Map,Vector2 Mouse,MapAction Action)? down;
    private uint territory, map, drawing;
    private bool placingCircle;
    private Vector2 center;
    private Vector3 point;
    private Vector3[] floors=[];
    private bool cachedFloors;
    private int ward;
    private string status="", name="";
    private Task? trip;
    private bool ground=true, flight, save, hard=true;
    private float radius=12, penalty=80;
    private IDisposable? theme;
    internal bool Enabled => Config.MapTravel || Config.MapPreview || Config.MapSave || Config.MapInspector || drawing!=0 || session.Territory.Restrictions.Length!=0;

    private void Save() => Svc.PluginInterface.SavePluginConfig(Config);

    internal void Options()
    {
        using (var column = UiWidgets.Column("##mapLeft", 0, 2))
            if (column)
            {
                using (UiWidgets.BeginCard(L.T("Map shortcuts"), L.T("on the game map")))
                {
                    if (Option(L.T("Ctrl + left-click to travel"), Config.MapTravel) is { } mapTravel) { Config.MapTravel = mapTravel; Save(); }
                    if (Option(L.T("Shift + left-click to preview"), Config.MapPreview) is { } mapPreview) { Config.MapPreview = mapPreview; Save(); }
                    if (Option(L.T("Alt + left-click to save an address"), Config.MapSave) is { } mapSave) { Config.MapSave = mapSave; Save(); }
                    if (Option(L.T("Ctrl + Shift + left-click to inspect"), Config.MapInspector, L.T("Inspect a point or draw avoidance areas.")) is { } mapInspector) { Config.MapInspector = mapInspector; Save(); }
                    UiWidgets.Note(L.T("Travel and preview ask for an elevation when there are multiple floors. Ctrl + Shift opens the inspector. Ctrl + right-click places a game flag."));
                }
                using (UiWidgets.BeginCard(L.T("Menus")))
                {
                    if (Option(L.T("Travel with MTR in game menus"), Config.MenuTravel) is { } menuTravel)
                    {
                        Config.ChatTwoTravel ??= Config.MenuTravel;
                        Config.MenuTravel = menuTravel;
                        Save();
                    }
                    if (Config.MenuTravel)
                        UiWidgets.Note(L.T("Right-click a nearby target, an aetheryte in Teleport or a selected journal quest. Native chat and map menus use the current flag when available."));
                    if (Option(L.T("Travel with MTR in ChatTwo"), ChatTwoEnabled) is { } chatTravel) { Config.ChatTwoTravel = chatTravel; Save(); }
                    if (ChatTwoEnabled)
                        UiWidgets.Note(L.T("Right-click a map link, then Integrations, then Travel with MTR or Inspect with MTR. This uses the linked position directly."));
                }
            }
        using (var column = UiWidgets.Column("##mapRight", 1, 2))
            if (column)
                using (UiWidgets.BeginCard(L.T("Avoidance areas")))
                {
                    UiWidgets.Note(L.T("Open the map inspector with Ctrl + Shift + left-click. Choose Place circle, then click its center on the map."));
                    DrawRegisteredAreas(null);
                }
    }

    private static bool? Option(string label, bool value, string? hint = null) =>
        UiWidgets.SwitchRow(label, ref value, hint) ? value : null;

    private void DrawRegisteredAreas(uint? filter)
    {
        var areas = session.Areas.Where(a => filter == null || a.Territory == filter).ToArray();
        if (areas.Length == 0) ImGui.TextDisabled(L.T("No avoidance areas."));
        foreach (var area in areas)
        {
            using var id = ImRaii.PushId(area.Id);
            if (!session.IsOwnedArea(area.Id)) ImGui.TextDisabled(L.T("Plugin"));
            else if (ImGui.SmallButton(L.T("Remove")))
            {
                session.RemoveArea(area.Id);
                status = L.T("Area removed.");
            }
            ImGui.SameLine();
            var shape = area.Radius > 0 ? L.F($"Circle r={area.Radius:F1}") : L.T("Polygon");
            var cost = area.Penalty == 0 ? L.T("Blocked") : $"+{area.Penalty:F0} y";
            ImGui.TextWrapped($"{TravelTerritories.TerritoryName(area.Territory)}   {shape}   X {area.Center.X:F1} Z {area.Center.Y:F1}   {(area.Ground?L.T("Ground"):"")} {(area.Flight?L.T("Flight"):"")}   {cost}");
        }
    }

    internal void Cancel()
    {
        CancelSelection();
        ResetInspector();
    }

    private void ResetInspector()
    {
        gesture.Clear();
        StopEdit();
        ClearAnalysis();
        CancelDrawing();
    }

    private void CancelDrawing()
    {
        down=null;
        drawing=0;
        placingCircle=false;
        polygon.Corners.Clear();
    }

    internal bool ChatTwoEnabled => Config.ChatTwoTravel ?? Config.MenuTravel;
    internal void OpenLink(uint t, uint id, int x, int z, bool travelNow) =>
        Select(t, id, new(x / 1000f, z / 1000f), travelNow ? MapAction.Travel : MapAction.Inspect);

    internal unsafe void Menu(IMenuOpenedArgs args)
    {
        if (!Config.MenuTravel || args.Target is not MenuTargetDefault target || Svc.Objects.LocalPlayer is not { } player) return;
        var journal=AgentQuestJournal.Instance();
        if (args.AddonName is "Journal" or "JournalDetail" && journal!=null && journal->SelectedQuestId!=0)
        {
            args.AddMenuItem(new MenuItem { Name=L.T("Guide to selected quest with MTR"),OnClicked=_=>guide.GuideSelected() });
            return;
        }
        if (args.AddonName=="Teleport")
        {
            var tp=AgentTeleport.Instance();
            if (tp==null || tp->AetheryteList==null || tp->ContextMenuAetheryteIndex>=tp->AetheryteCount ||
                tp->ContextMenuAetheryteIndex>=tp->AetheryteList->Count) return;
            var entry=(*tp->AetheryteList)[tp->ContextMenuAetheryteIndex];
            if (entry.AetheryteId!=0 && !entry.IsApartment && !entry.IsSharedHouse)
                args.AddMenuItem(new MenuItem { Name=L.T("Travel to aetheryte with MTR"),OnClicked=_=>Run(ToCrystal(entry.AetheryteId)) });
            return;
        }
        var context = AgentContext.Instance();
        if (context!=null && target.TargetContentId!=0 && context->TargetContentId==target.TargetContentId)
        {
            var house=context->HouseId;
            if (house.Id!=0 && house.WorldId==player.CurrentWorld.RowId && TravelTerritories.IsHousing(house.TerritoryTypeId) &&
                !house.IsApartment && house.WardIndex is >=0 and <30 && house.PlotIndex is >=0 and <60)
                args.AddMenuItem(new MenuItem { Name=L.F($"MTR to ward {house.WardIndex+1}, plot {house.PlotIndex+1}"),
                    OnClicked=_=>Run(travel.TravelAsync(house.TerritoryTypeId,null,house.WardIndex+1,house.PlotIndex+1))});
        }
        if (target.TargetObject is { } obj && obj.GameObjectId!=player.GameObjectId && obj.IsTargetable)
        {
            var objectId=obj.GameObjectId;
            var t=(uint)Svc.ClientState.TerritoryType;
            args.AddMenuItem(new MenuItem { Name=L.T("Travel with MTR"),OnClicked=_=>
            {
                if (Svc.ClientState.TerritoryType==t && Svc.Objects.SearchById(objectId) is {} live)
                    Run(session.Travel.ApproachAsync(t,live.Position,3));
            }});
        }
        else if (args.AddonName is "AreaMap" or "ChatLog" && MapUtils.ReadMapFlag() is {} marker)
        {
            args.AddMenuItem(new MenuItem { Name=L.F($"MTR to current flag ({TravelTerritories.TerritoryName(marker.Territory)})"),OnClicked=_=>
                Select(marker.Territory,Svc.Data.GetExcelSheet<TerritoryType>().GetRow(marker.Territory).Map.RowId,new(marker.Position.X,marker.Position.Z),MapAction.Travel)});
        }
    }

    private async Task ToCrystal(uint id)
    {
        var generation = session.Travel.StopGeneration;
        var stop=(await session.Travel.Transport).FirstOrDefault(s=>s.Kind=="Aetheryte" && s.Id==id)
            ?? throw new InvalidOperationException("No indexed approach for this aetheryte.");
        if (generation != session.Travel.StopGeneration) return;
        await session.Travel.TravelFromUiAsync(stop.Territory,stop.Position,null);
    }

    private async void Run(Task action)
    {
        trip=action;
        try { await action; }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Svc.Chat.Print($"[MTR] {L.Message(ex.GetBaseException().Message)}"); }
    }

    private bool receivedInput, escapeDown, escapePressed;
    internal void BeginFrame(bool gameFocused)
    {
        if (!receivedInput) down = null;
        receivedInput = false;
        visibleMap = 0;
        bool escape = ImGui.IsKeyDown(ImGuiKey.Escape) ||
            gameFocused && Debug.WorldPicker.IsDown((int)VirtualKey.ESCAPE);
        escapePressed = escape && !escapeDown;
        escapeDown = escape;
        if (drawing != 0) RespectCloseHotkey = false;
        else if (!escape) RespectCloseHotkey = true;
        if (drawing != 0 && escapePressed)
        {
            CancelDrawing();
            status = L.T("Drawing cancelled.");
        }
    }

    internal bool Handle(MapView view,uint mapId,bool local,bool pressed,bool released)
    {
        visibleMap = mapId;
        var t=local ? Svc.ClientState.TerritoryType : Svc.Data.GetExcelSheet<Map>().GetRowOrDefault(mapId)?.TerritoryType.RowId ?? 0;
        foreach (var a in session.Areas)
        {
            if (a.Territory!=t) continue;
            var ring=a.Ring();
            var color=a.Penalty==0 ? MapLegend.Blocked : MapLegend.Costly;
            view.Legend.Mark(color);
            for (int i=0;i<ring.Length;i++)
                view.Draw.AddLine(view.Screen(ring[i]),view.Screen(ring[(i+1)%ring.Length]),color,3);
        }
        if (drawing==mapId && placingCircle && view.Hovering)
        {
            float pixels = Vector2.Distance(view.Mouse,view.Screen(view.World + new Vector2(radius,0)));
            view.Draw.AddCircleFilled(view.Mouse,pixels,0x405555ff);
            view.Draw.AddCircle(view.Mouse,pixels,hard ? MapLegend.Blocked : MapLegend.Costly,48,3);
            ImGui.SetTooltip(L.F($"Left-click to place circle   X {view.World.X:F1} Z {view.World.Y:F1}   Radius {radius:F1}"));
        }
        else if (drawing==mapId)
        {
            var corners = polygon.Corners;
            bool closing = view.Hovering && polygon.IsAtStart(view.Mouse, view.Screen, UiWidgets.Px(9));
            for (int i=0;i<corners.Count;i++)
            {
                var vertex = view.Screen(corners[i]);
                view.Draw.AddCircleFilled(vertex, i == 0 ? 6 : 4, i == 0 ? MapLegend.Costly : 0xffffffff);
                if (i + 1 < corners.Count)
                    view.Draw.AddLine(vertex, view.Screen(corners[i+1]), 0xffffffff, 2);
                else if (view.Hovering)
                    view.Draw.AddLine(vertex, closing ? view.Screen(corners[0]) : view.Mouse, 0xffffffff, 2);
            }
            if (closing) ImGui.SetTooltip(L.T("Click to close the polygon"));
        }
        if (!view.Hovering || t==0 || Debug.WorldPicker.IsDown(2)) { down=null; return false; }
        receivedInput = true;
        var ctrl = Debug.WorldPicker.IsDown(0x11);
        var shift = Debug.WorldPicker.IsDown(0x10);
        var alt = Debug.WorldPicker.IsDown(0x12);
        var inspecting = Config.MapInspector && ctrl && shift && !alt && drawing == 0;
        if (inspecting)
        {
            var p = view.World;
            var distance = local && Svc.Objects.LocalPlayer is { } player
                ? $"   {Vector2.Distance(p,new(player.Position.X,player.Position.Z)):F0} y" : "";
            ImGui.SetTooltip(L.F($"{TravelTerritories.TerritoryName(t)}   T{t}   Map {mapId}\n{DestinationTable.Location(mapId,p)}   X {p.X:F2}, Z {p.Y:F2}{distance}\nLeft-click for elevations and travel options"));
        }
        var action = drawing==mapId ? MapAction.Draw : inspecting ? MapAction.Inspect :
            ctrl && !shift && !alt && Config.MapTravel ? MapAction.Travel :
            shift && !ctrl && !alt && Config.MapPreview ? MapAction.Preview :
            alt && !ctrl && !shift && Config.MapSave ? MapAction.Save : MapAction.None;
        if (action is MapAction.Travel or MapAction.Preview or MapAction.Save)
        {
            var hint = ActionLabel(action);
            ImGui.SetTooltip(L.F($"MTR   {hint}   {DestinationTable.Location(mapId,view.World)}\nLeft-click to select this position"));
        }
        if (pressed && action!=MapAction.None) down=(mapId,view.Mouse,action);
        if (down is not {} start) return false;
        if (mapId!=start.Map || Vector2.DistanceSquared(start.Mouse,view.Mouse)>25) { down=null; return true; }
        if (released)
        {
            down=null;
            if (start.Action == MapAction.Draw)
            {
                if (drawing == mapId && t == territory)
                {
                    if (placingCircle) AddArea([view.World],radius);
                    else if (polygon.Click(view.World, view.Mouse, view.Screen, UiWidgets.Px(9))) FinishPolygon();
                }
            }
            else Select(t,mapId,view.World,start.Action, fromMap: true);
        }
        return true;
    }

    private int? Ward => TravelTerritories.IsHousing(territory) ? ward : null;

    private void Go()
    {
        if (Busy) return;
        if (via.Count != 0)
        {
            Run(session.Travel.TravelViaAsync(territory, [..via, point], Ward));
            return;
        }
        Run(travel.TravelAsync(territory,point,Ward,flag:floors.Length==0));
    }
    private bool MovementBusy => session.Travel.IsPathing || session.Movement.TaskInProgress ||
        session.Follower.Waypoints.Count!=0 || Svc.Objects.LocalPlayer==null;
    private bool Busy => MovementBusy || editRequest != null || travel.PreviewPending || trip is {IsCompleted:false};

    private void Preview()
    {
        if (Busy || Ward is <1 or >30) return;
        EnablePreview();
        if (via.Count == 0) Run(travel.PreviewAsync(territory,point,planner:true,flag:floors.Length==0,ward:Ward));
        else Run(PreviewViaAsync());
    }

    private static void EnablePreview()
    {
        if (NavigationPreferences.Current.Display.ShowPreviewRoute) return;
        NavigationPreferences.Current.Display.ShowPreviewRoute = true;
        NavigationPreferences.Current.NotifyModified();
    }

    private void SaveAddress()
    {
        if (name.Trim().Length==0 || floors.Length==0 || Ward is <1 or >30) return;
        SaveAddress(name, territory, point, Ward);
        status=L.T("Saved to address book.");
    }

    private void SaveAddress(string address, uint zone, Vector3 location, int? housingWard)
    {
        Config.Addresses.Add(Config.NextAddressId++, new MappingAddress{Name=address.Trim(),TerritoryId=zone,Position=location,Ward=housingWard});
        Save();
    }

    public override void PreDraw() => theme = WorldTravelTheme.Push();
    public override void PostDraw() => theme?.Dispose();

    public override void Draw()
    {
        WorldTravelTheme.DrawWindowBackground();
        using var font = UiFonts.PushText();
        ImGui.TextWrapped(L.F($"{TravelTerritories.TerritoryName(territory)}   T{territory}   Map {map}   {DestinationTable.Location(map,new(point.X,point.Z))}"));
        if (selection is { Action: MapAction.Inspect } && floorLookup is { IsCompleted: false })
        {
            ImGui.TextDisabled(L.T("Reading cached ground elevations..."));
            return;
        }
        if (cachedFloors) ImGui.TextDisabled(L.T("Elevations from cached ground mesh"));
        if (floors.Length!=0)
        {
            UiWidgets.FitCombo("-0000.00");
            using (var combo=ImRaii.Combo(L.T("Ground elevation"),$"{point.Y:F2}"))
                if (combo)
                    foreach (var floor in floors)
                        if (ImGui.Selectable($"{floor.Y:F2}",floor==point))
                        {
                            StopEdit();
                            ClearAnalysis();
                            point=floor;
                            if (via.Count > 0 && !Busy) Preview();
                        }
            ImGui.TextUnformatted(L.F($"World {point.X:F2}, {point.Y:F2}, {point.Z:F2}"));
            if (ImGui.SmallButton(L.T("Copy coordinates"))) ImGui.SetClipboardText(FormattableString.Invariant($"{point.X}, {point.Y}, {point.Z}"));
            ImGui.SameLine();
            if (ImGui.SmallButton(L.T("Copy IPC destination"))) ImGui.SetClipboardText(FormattableString.Invariant($"({territory}u, new Vector3({point.X}f, {point.Y}f, {point.Z}f))"));
        }
        else ImGui.TextWrapped(L.F($"X {point.X:F2}, Z {point.Z:F2}   Ground height unresolved. Travel checks the floor on arrival."));
        if (territory==Svc.ClientState.TerritoryType && Svc.Objects.LocalPlayer is {} player)
        {
            ImGui.TextUnformatted(L.F($"Horizontal distance {Vector2.Distance(new(player.Position.X,player.Position.Z),new(point.X,point.Z)):F0} y"));
            if (floors.Length>0 && session.Ground.WalkSnapshot(session.Territory.CurrentKey) is {} mesh)
            {
                var landing=GroundRoutes.Landing(mesh.Locator,session.Ground.Collision,point,session.Territory.GroundGuardAreas);
                ImGui.TextUnformatted(landing.Known?landing.Point!=null?L.T("Landing supported"):L.T("Landing restricted"):L.T("Landing unknown"));
            }
        }
        if (session.Travel.Transport is {IsCompletedSuccessfully:true} stops &&
            stops.Result.Where(s=>s.Kind=="Aetheryte" && s.Territory==territory && s.Position!=null)
                .MinBy(s=>Vector3.DistanceSquared(point,s.Position!.Value)) is {} nearest)
            ImGui.TextWrapped(L.F($"Nearest aetheryte   {nearest.Name}"));
        if (session.Travel.Landmarks is {IsCompletedSuccessfully:true} places && floors.Length>0)
            ImGui.TextWrapped(string.Join(" / ",places.Result.Where(l=>l.Territory==territory && l.Areas.Any(b=>b.Contains(point))).Select(l=>l.Name)));
        if (Ward is { } previous && ImGui.InputInt(L.T("Ward"),ref ward))
        {
            StopEdit();
            ClearAnalysis();
            travel.ClearPlannerPreview(territory, point, previous);
            status = "";
        }
        if (Ward is <1 or >30) ImGui.TextDisabled(L.T("Select a ward from 1 to 30."));
        else if (floors.Length > 0) DrawEditor();
        DrawPointAnalysis();
        using (ImRaii.Disabled(Busy || Ward is <1 or >30))
        {
            if (ImGui.Button(L.T("Travel"))) Go();
            ImGui.SameLine();
            if (ImGui.Button(L.T("Preview"))) Preview();
        }
        if (floors.Length>0)
        {
            ImGui.InputText(L.T("Address"),ref name,128);
            if (ImGui.Button(L.T("Save address"))) SaveAddress();
        }
        if (status.Length>0) ImGui.TextWrapped(L.Message(status));
        if (ImGui.CollapsingHeader(L.T("Avoidance areas"))) DrawArea();
        else if (drawing != 0) CancelDrawing();
        travel.DrawPlannerRoute(territory,point, followPlayer: !Busy && !gesture.Pressed && via.Count == 0, edited: via.Count > 0, ward: Ward);
    }

    private void DrawArea()
    {
        UiWidgets.SwitchLabel(L.T("Ground"),ref ground); ImGui.SameLine(); UiWidgets.SwitchLabel(L.T("Flight"),ref flight);
        ImGui.SameLine(); UiWidgets.SwitchLabel(L.T("Persistent"),ref save);
        UiWidgets.SwitchLabel(L.T("Block crossing"),ref hard);
        if (!hard) ImGui.SliderFloat(L.T("Penalty (yalms)"),ref penalty,1,1000);
        if (drawing==0 || placingCircle)
        {
            ImGui.SliderFloat(L.T("Radius"),ref radius,1,300);
        }
        if (drawing==0)
        {
            if (ImGui.Button(L.T("Place circle"))) { drawing=map; placingCircle=true; status=""; }
            ImGui.SameLine();
            if (ImGui.Button(L.T("Draw polygon"))) { drawing=map; polygon.Corners.Clear(); status=""; }
            ImGui.TextWrapped(L.T("Click the center or corners on the game map. Your destination stays selected."));
            if (ImGui.TreeNode(L.T("Enter exact world coordinates")))
            {
                ImGui.InputFloat(L.T("Center X"),ref center.X);
                ImGui.InputFloat(L.T("Center Z"),ref center.Y);
                if (ImGui.Button(L.T("Add circle at X/Z"))) AddArea([center],radius);
                ImGui.TreePop();
            }
        }
        else if (placingCircle)
        {
            ImGui.TextWrapped(L.T("Left-click the center on the game map to place the circle."));
            if (ImGui.Button(L.T("Cancel placement"))) CancelDrawing();
        }
        else
        {
            var corners = polygon.Corners;
            ImGui.TextWrapped(L.F($"Click corners in order around a convex shape. {corners.Count} selected."));
            ImGui.TextWrapped(L.T("Click the first corner to close the polygon. Press Esc to cancel."));
            if (corners.Count>=3 && ImGui.Button(L.T("Finish polygon"))) FinishPolygon();
            if (corners.Count>0 && ImGui.Button(L.T("Undo corner"))) corners.RemoveAt(corners.Count-1);
            if (ImGui.Button(L.T("Cancel drawing"))) CancelDrawing();
        }
        DrawRegisteredAreas(territory);
    }

    private void FinishPolygon()
    {
        if (polygon.Corners.Count < 3) { status = L.T("Choose at least three corners."); return; }
        AddArea(polygon.Corners.ToArray(), 0);
    }

    private void AddArea(Vector2[] p,float r)
    {
        try { session.AddArea("",territory,p,r,ground,flight,hard?0:penalty,save); CancelDrawing(); status=L.T("Area added."); }
        catch (Exception ex) { status=ex.Message; }
    }
    public override void OnClose()
    {
        if (selection is { Action: MapAction.Inspect }) CancelSelection();
        ResetInspector();
    }
}
