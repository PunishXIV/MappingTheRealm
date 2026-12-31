using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal sealed class DestinationSearch(NavigationSession session) : Window("Find destination###MtrFindBar", ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoResize)
{
    private sealed record Result(string Kind, string Name, uint Territory, Vector3? Position, Func<Task> Go, uint MapId = 0,
        bool RequiresExtendedArrLog = false);
    private Task<Result[]>? index;
    private Result[] matches = [];
    private string input = "";
    private bool focus;
    private string? last;
    private bool lastExtendedArr;
    private int selected;
    private Task? trip;
    private readonly Dictionary<uint,string> zones = [];

    internal void Open(string text)
    {
        input = text;
        focus = true;
        last = null;
        IsOpen = true;
        if (index is { IsFaulted: true } or { IsCanceled: true }) index = null;
    }

    public override void PreDraw()
    {
        if (focus) ImGui.SetNextWindowFocus();
        var viewport = ImGui.GetMainViewport();
        var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        var height = string.IsNullOrWhiteSpace(input)
            ? ImGui.GetFrameHeight() + 2 * ImGui.GetStyle().WindowPadding.Y : 430 * scale;
        ImGui.SetNextWindowSize(Vector2.Min(new Vector2(740 * scale, height), viewport.WorkSize));
        ImGui.SetNextWindowPos(viewport.WorkPos + new Vector2(viewport.WorkSize.X / 2, 36),
            ImGuiCond.FirstUseEver, new Vector2(.5f, 0));
    }

    private async Task<Result[]> Build()
    {
        var host = session.Travel;
        var stops = await host.Transport;
        var landmarks = await host.Landmarks;
        var places = await host.GetTravelPlacesFromUiAsync(CancellationToken.None);
        var npcs = await host.ReadNpcsAsync();
        return await Task.Run(() =>
        {
            var list = new List<Result>();
            foreach (var t in Svc.Data.GameData.GetExcelSheet<TerritoryType>()!)
            {
                if (!t.IsInUse || t.TerritoryIntendedUse.RowId is not (0 or 1 or 2)) continue;
                var name = t.PlaceName.ValueNullable?.Name.ExtractText();
                if (!string.IsNullOrWhiteSpace(name))
                    list.Add(new("Zone",name,t.RowId,null,() => host.TravelFromUiAsync(t.RowId,null,null)));
            }
            foreach (var l in landmarks)
                list.Add(new(l.Areas.Length>0?"Landmark":"Map label",l.Name,l.Territory,l.Target,
                    ()=>host.LandmarkAsync(l.Territory,l.Id),l.MapId));
            foreach (var s in stops.Where(s => s.Position != null && !s.TargetOnly))
                list.Add(new(s.Kind,s.Name,s.Territory,s.Position,() => host.TravelFromUiAsync(s.Territory,s.Position,null)));
            foreach (var kind in new[]{DiscoveryKind.Sightseeing,DiscoveryKind.AetherCurrent})
                foreach (var zone in DiscoveryCatalog.Read(Svc.Data.GameData,kind))
                    foreach (var entry in zone.Destinations)
                        list.Add(new(kind == DiscoveryKind.Sightseeing ? "Vista" : "Aether currents",entry.Name,entry.Territory,entry.Position,
                            () => host.TravelToDiscoveryFromUiAsync(entry),entry.Map,entry.RequiresExtendedArrLog));
            foreach (var area in FishingPage.ReadCatalog())
                foreach (var s in area.Spots)
                    list.Add(new("Fishing",s.Name,area.Territory,s.Circle is { } c ? new(c.X,0,c.Z) : null,
                        () => session.TravelToFishingAsync(area.Territory,s.Id),area.MapId));
            foreach (var p in places.Places.DistinctBy(p => (p.Id,p.TerritoryId,p.Position)))
                if (!string.IsNullOrWhiteSpace(p.Name))
                    list.Add(new(p.Category switch {0=>"Mender",2=>"Bell",_=>"NPC"},p.Name,p.TerritoryId,p.Position,
                        () => host.TravelToPlaceFromUiAsync(p,null)));
            foreach (var npc in npcs.SelectMany(group => group))
                if (!string.IsNullOrWhiteSpace(npc.Name))
                    list.Add(new("NPC", npc.Name, npc.Territory, npc.Position, () => host.VisitNpcAsync(npc), npc.Map));
            foreach (var q in Svc.Data.GameData.GetExcelSheet<Quest>()!)
            {
                if (q.IssuerLocation.ValueNullable is not { } l || l.Territory.RowId == 0) continue;
                var name = q.Name.ExtractText();
                if (name.Length == 0) continue;
                var p = new Vector3(l.X,l.Y,l.Z);
                list.Add(new("Quest start",name,l.Territory.RowId,p,() => host.TravelFromUiAsync(l.Territory.RowId,p,null)));
            }
            return list.DistinctBy(r => (r.Kind, r.Name, r.Territory, r.Position, r.MapId)).ToArray();
        });
    }

    private string Zone(uint territory)
    {
        if (!zones.TryGetValue(territory,out var name))
            zones[territory] = name = Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.PlaceName.ValueNullable?.Name.ExtractText() ?? $"T{territory}";
        return name;
    }

    public override void Draw()
    {
        if (focus)
        {
            ImGui.SetKeyboardFocusHere();
            focus = false;
        }
        else if (!ImGui.IsWindowFocused(ImGuiFocusedFlags.ChildWindows) || ImGui.GetIO().AppFocusLost ||
                 ImGui.IsKeyPressed(ImGuiKey.Escape))
        {
            IsOpen = false;
            return;
        }
        ImGui.SetNextItemWidth(-1);
        var enter = ImGui.InputTextWithHint("##find",L.T("Destination, category or zone"),ref input,150,ImGuiInputTextFlags.EnterReturnsTrue);
        if (Svc.Objects.LocalPlayer == null || string.IsNullOrWhiteSpace(input))
        {
            last = null;
            return;
        }
        index ??= Build();
        if (!index.IsCompletedSuccessfully)
        {
            ImGui.TextWrapped(L.Message(index.Exception?.GetBaseException().Message) ?? L.T("Indexing destinations..."));
            return;
        }
        var extendedArr = DiscoveryPage.ExtendedArrLogUnlocked();
        var changed = input != last || extendedArr != lastExtendedArr;
        if (changed)
        {
            lastExtendedArr = extendedArr;
            last = input;
            selected = 0;
            var terms = input.Split(' ',StringSplitOptions.RemoveEmptyEntries);
            var addresses = session.Travel.Shared.Addresses.Values.Select(a => new Result("Address",a.Name,a.TerritoryId,a.Position,
                () => session.Travel.TravelFromUiAsync(a.TerritoryId,a.Position,a.Ward)));
            var all = addresses.Concat(index.Result).Where(r => extendedArr || !r.RequiresExtendedArrLog);
            const StringComparison comparison = StringComparison.OrdinalIgnoreCase;
            matches = all.Where(r => terms.All(t =>
                r.Name.Contains(t,comparison) || r.Kind.Contains(t,comparison) || L.T(r.Kind).Contains(t,comparison) || Zone(r.Territory).Contains(t,comparison)))
                .OrderBy(r => r.Name.Equals(input,comparison) ? 0 : r.Kind == "Zone" ? 1 : r.Name.StartsWith(input,comparison) ? 2 : 3)
                .ThenByDescending(r => r.Territory == Svc.ClientState.TerritoryType)
                .GroupBy(r => r.Kind).SelectMany(group => group.Select((row, i) => (row, i)))
                .OrderBy(x => x.i).Select(x => x.row).ToArray();
        }
        ImGui.TextDisabled(L.T("Up / Down to select, Enter to travel. Quest results lead to the issuer."));
        bool busy = session.Travel.IsPathing || trip is { IsCompleted: false };
        if (busy) ImGui.TextDisabled(L.T("Travel in progress..."));
        if (matches.Length == 0) { ImGui.TextDisabled(L.T("No matches.")); return; }
        var previous = selected;
        if (ImGui.IsKeyPressed(ImGuiKey.DownArrow)) selected = Math.Min(matches.Length-1,selected+1);
        if (ImGui.IsKeyPressed(ImGuiKey.UpArrow)) selected = Math.Max(0,selected-1);
        if (enter && !busy) { Go(matches[selected]); return; }
        using var table = ImRaii.Table("##found",3,DestinationTable.Flags,new Vector2(0,-1));
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0,1);
        ImGui.TableSetupColumn(L.T("Destination"),ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.NoHide,2);
        ImGui.TableSetupColumn(L.T("Type"));
        ImGui.TableSetupColumn(L.T("Zone"));
        ImGui.TableHeadersRow();
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(matches.Length);
            if (previous != selected || changed)
                ImGui.SetScrollY(Math.Max(0, selected * (ImGui.GetTextLineHeight() + 2 * ImGui.GetStyle().CellPadding.Y) -
                    ImGui.GetWindowHeight() / 2));
            while (clipper.Step())
                for (int i = clipper.DisplayStart; i < clipper.DisplayEnd; ++i)
                {
                    var r = matches[i];
                    using var id = ImRaii.PushId(i);
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    using (ImRaii.Disabled(busy))
                        if (ImGui.Selectable(r.Name, i == selected, ImGuiSelectableFlags.SpanAllColumns))
                        {
                            Go(r);
                            return;
                        }
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(L.T(r.Kind));
                    ImGui.TableNextColumn(); ImGui.TextUnformatted(Zone(r.Territory));
                }
        }
        finally { clipper.Destroy(); }
    }

    private void Go(Result row)
    {
        IsOpen = false;
        trip = session.Travel.RunUserTravelAsync(row.Go);
    }
}
