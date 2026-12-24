using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Navigation.Terrain;

namespace MappingTheRealm.Navigation;

internal sealed partial class MapTools
{
    private Task<string>? analysis;
    private CancellationTokenSource? analysisRequest;

    private void ClearAnalysis()
    {
        analysisRequest?.Cancel();
        analysisRequest?.Dispose();
        analysisRequest = null;
        analysis = null;
    }

    private void DrawPointAnalysis()
    {
        if (!ImGui.CollapsingHeader("Navigation diagnostics")) return;
        var local = territory == Svc.ClientState.TerritoryType;
        var xz = new Vector2(point.X, point.Z);
        foreach (var area in session.Areas)
            if (area.Territory == territory && area.Intersects(xz, xz))
                ImGui.TextWrapped($"Inside {(area.Penalty == 0 ? "blocked area" : $"area with {area.Penalty:F0} y penalty")}   {(area.Ground ? "Ground" : "")} {(area.Flight ? "Flight" : "")}");
        if (floors.Length == 0)
        {
            ImGui.TextWrapped(local && session.Ground.Current != null ? "No walkable polygon at this X/Z." :
                "No floor resolved. The mesh may be missing, incomplete or outside the selected position.");
            return;
        }
        if (!local) ImGui.TextWrapped("Cached floor only. Collision materials and local connectivity require the live zone.");
        if (local && session.Ground.WalkSnapshot(session.Territory.CurrentKey) is { } mesh &&
            mesh.Locator.Nearest(point, new(.5f), 1, out var poly, out _))
        {
            ImGui.TextUnformatted($"Polygon {poly:X}    Mesh tiles {mesh.TilesDone}/{mesh.TilesTotal}");
            foreach (var area in session.Territory.GroundGuardAreas)
                if (xz.X >= area.Min.X && xz.Y >= area.Min.Y && xz.X <= area.Max.X && xz.Y <= area.Max.Y)
                    ImGui.TextWrapped("Collision changed here. The ground mesh may be stale.");
        }
        using (ImRaii.Disabled(Busy || analysis is { IsCompleted: false } || Ward is <1 or >30))
            if (ImGui.SmallButton("Check routes"))
            {
                ClearAnalysis();
                analysisRequest = new();
                analysis = AnalyzePointAsync(territory, point, Ward, analysisRequest.Token);
            }
        if (analysis is { } result)
            ImGui.TextWrapped(result.IsCompletedSuccessfully ? result.Result :
                result.Exception?.GetBaseException().Message ?? (result.IsCanceled ? "Check cancelled." : "Checking routes..."));
    }

    private async Task<string> AnalyzePointAsync(uint zone, Vector3 goal, int? ward, CancellationToken token)
    {
        var lines = new List<string>();
        var here = Svc.Objects.LocalPlayer!.Position;
        if (ward.HasValue && zone == Svc.ClientState.TerritoryType && ward != MappingAddressBookUI.GetHousingWard())
            lines.Add("Collision and walking connectivity reflect the loaded ward. The automatic route includes the ward change.");
        if (zone == Svc.ClientState.TerritoryType && session.Ground.WalkSnapshot(session.Territory.CurrentKey) is { } mesh)
        {
            var body = session.Ground.Collision(new(goal - Vector3.One, goal + new Vector3(1,2,1)));
            if (body != null && body.StandingTriangle(goal, .3f, out var triangle))
            {
                body.StandingFace(goal, .3f, out var flags);
                lines.Add($"Surface material 0x{body.Soup.Material[triangle]:X}   {flags}");
            }
            else lines.Add("No supporting collision triangle resolved.");
            if (mesh.Locator.Nearest(here, new(1), 2, out var from, out _) &&
                mesh.Locator.Nearest(goal, new(.5f), 1, out var to, out _))
                lines.Add(await Task.Run(() =>
                {
                    var pieces = PieceReach.Get(mesh.World);
                    return $"Walking components {pieces.PieceOf(from)} → {pieces.PieceOf(to)}. " +
                        (pieces.CanWalk(from, to, token) ? "Connected by walking links." : "No walking link. A transfer or flight may be needed.");
                }, token));
            token.ThrowIfCancellationRequested();
            if (session.Ground.WalkSnapshot(session.Territory.CurrentKey) != mesh) return "Mesh changed. Check again.";
            var report = new GroundPreviewReport();
            try
            {
                await session.Territory.QueryGroundRoutePreview(here, goal, token, report);
                var route = report.Route;
                lines.Add(route.Found ? $"Ground route {route.Length:F1} y, {route.Points.Length} points." : $"Ground rejected. {route.Reason}");
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { lines.Add(ex.GetBaseException().Message); }
        }
        var steps = await session.Travel.PreviewFromUiAsync(zone, goal, token, ward: ward);
        lines.Add(steps.Length > 0 ? $"Automatic route found with {steps.Length} legs." :
            zone == Svc.ClientState.TerritoryType && Vector3.DistanceSquared(here, goal) < 1 ? "Already at destination." :
            "Automatic planner found no route with current unlocks and settings.");
        return string.Join("\n", lines);
    }
}
