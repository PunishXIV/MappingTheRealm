using System;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

internal sealed class ZoneMapView
{
    private ISharedImmediateTexture? texture;
    private Vector2 offset, min, origin, size;
    private float scale, zoom = 1;
    private bool dragged;
    private uint mapId;
    internal bool Hovering { get; private set; }
    internal bool Clicked { get; private set; }

    internal void Load(Map? row)
    {
        if (row?.RowId == mapId && texture != null) return;
        mapId = row?.RowId ?? 0;
        texture = null;
        zoom = 1;
        min = Vector2.Zero;
        if (row is not { SizeFactor: > 0 } map) return;
        if (TexturePath(map) is not { } path) return;
        texture = Svc.Texture.GetFromGame(path);
        scale = map.SizeFactor / 100f;
        offset = new(map.OffsetX, map.OffsetY);
    }

    private static string? TexturePath(Map map)
    {
        var id = map.Id.ToString();
        var path = $"ui/map/{id}/{id.Replace("/", "", StringComparison.Ordinal)}_m.tex";
        return id.Length != 0 && Svc.Data.FileExists(path) ? path : null;
    }

    internal static async Task<TravelReport.ReplayMap?> ExportMap(uint mapId)
    {
        try
        {
            if (Svc.Data.GetExcelSheet<Map>().GetRowOrDefault(mapId) is not { SizeFactor: > 0 } map ||
                TexturePath(map) is not { } path) return null;
            var jpeg = Svc.TextureReadback.GetSupportedImageEncoderInfos().First(e => e.MimeTypes.Contains("image/jpeg"));
            using var texture = await Svc.Texture.GetFromGame(path).RentAsync().ConfigureAwait(false);
            using var stream = new MemoryStream();
            await Svc.TextureReadback.SaveToStreamAsync(texture, jpeg.ContainerGuid, stream,
                leaveWrapOpen: true, leaveStreamOpen: true).ConfigureAwait(false);
            var span = 2048f / (map.SizeFactor / 100f);
            return new(-map.OffsetX - span / 2, -map.OffsetY - span / 2, span,
                Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length));
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Replay map {MapId} unavailable", mapId);
            return null;
        }
    }

    private Vector2 Uv(Vector3 point) => MapUtils.WorldToMapUv(new(point.X, point.Z), offset, scale);

    internal void Center(Vector3 point) =>
        min = Vector2.Clamp(Uv(point) - new Vector2(0.5f / zoom), Vector2.Zero, new Vector2(1 - 1 / zoom));

    internal bool Project(Vector3 point, out Vector2 screen)
    {
        var relative = (Uv(point) - min) * zoom;
        screen = origin + relative * size;
        return relative.X is >= 0 and <= 1 && relative.Y is >= 0 and <= 1;
    }

    internal Vector2 ToWorld(Vector2 screen) => ((screen - origin) / (size * zoom) + min - new Vector2(.5f)) * (2048f / scale) - offset;

    internal bool Draw(Vector2 extent, bool allowPan = true)
    {
        if (texture?.GetWrapOrDefault() is not { } image)
        {
            ImGui.TextDisabled(texture == null ? L.T("No map available.") : L.T("Loading map texture..."));
            return false;
        }
        origin = ImGui.GetCursorScreenPos();
        size = extent;
        var clicked = ImGui.InvisibleButton("##zoneMap", size);
        ImGuiP.SetItemUsingMouseWheel();
        if (ImGui.IsItemActivated()) dragged = false;
        var io = ImGui.GetIO();
        if (allowPan && ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left))
        {
            dragged = true;
            min -= io.MouseDelta / (size * zoom);
        }
        Clicked = clicked && !dragged;
        Hovering = ImGui.IsItemHovered() && !(dragged && ImGui.IsItemActive());
        if (allowPan && ImGui.IsItemHovered() && io.MouseWheel != 0)
        {
            var cursor = (ImGui.GetMousePos() - origin) / size;
            var next = Math.Clamp(zoom * MathF.Pow(1.25f, io.MouseWheel), 1, 16);
            min += cursor * (1 / zoom - 1 / next);
            zoom = next;
        }
        var span = new Vector2(1 / zoom);
        min = Vector2.Clamp(min, Vector2.Zero, Vector2.One - span);
        ImGui.GetWindowDrawList().AddImage(image.Handle, origin, origin + size, min, min + span);
        return true;
    }
}
