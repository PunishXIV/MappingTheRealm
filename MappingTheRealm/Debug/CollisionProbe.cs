using MappingTheRealm.Navigation.TravelUI;
using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Dalamud.Interface.Utility;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal unsafe sealed class CollisionProbe : IDisposable
{
    private delegate bool Trace(SceneWrapper* scene, RaycastHit* hit, ulong layers, RaycastParams* request);
    private Hook<Trace>? hook;
    internal RaycastHit? Saved;

    public void Dispose() => hook?.Dispose();

    internal void Suspend()
    {
        if (hook?.IsEnabled == true) hook.Disable();
        Saved = null;
    }

    internal void Controls()
    {
        bool enabled = hook?.IsEnabled == true;
        if (UiWidgets.SwitchLabel(L.T("Log raycasts"), ref enabled))
        {
            if (enabled && hook == null)
            {
                foreach (var scene in Framework.Instance()->BGCollisionModule->SceneManager->Scenes)
                {
                    if (scene == null || scene->VirtualTable == null) continue;
                    hook = Svc.Hook.HookFromAddress<Trace>((nint)scene->VirtualTable->Raycast, Log);
                    break;
                }
            }
            if (enabled) hook?.Enable();
            else hook?.Disable();
        }
        if (Saved.HasValue && ImGui.Button(L.T("Clear pinned hit"))) Saved = null;
    }

    private bool Log(SceneWrapper* scene, RaycastHit* result, ulong layers, RaycastParams* query)
    {
        if (query != null && query->Origin != null && query->Direction != null && query->MaxDistance != null)
        {
            var material = query->MaterialFilter;
            var filter = material == null ? "<none>" : $"{material->Value:X}/{material->Mask:X}";
            Svc.Log.Debug($"Raycast: layer={layers:X}, algo={query->Algorithm}, origin={*query->Origin}, dir={*query->Direction}, maxnorm={query->MaxPlaneNormalY}, maxdist={*query->MaxDistance}, filter={filter}");
        }
        return hook!.Original(scene, result, layers, query);
    }

    internal void Draw(SceneWrapper* scene, int index, CollisionInspector panel)
    {
        var tree = panel.Tree;
        using var root = tree.Node($"Scene {index}: raycasts");
        if (!root.Opened)
            return;
        var viewport = ImGuiHelpers.MainViewport;
        var mouse = ImGui.GetMousePos() - viewport.Pos;
        if (mouse.X < 0 || mouse.Y < 0 || mouse.X > viewport.Size.X || mouse.Y > viewport.Size.Y)
        {
            tree.Item("Mouse is outside window");
            return;
        }
        if ((Saved ?? Cast(scene, mouse, panel)) is not { } hit)
        {
            tree.Item("Raycast: N/A");
            return;
        }
        var normal = Vector3.Normalize(Vector3.Cross(hit.V2 - hit.V1, hit.V3 - hit.V1));
        float angle = MathF.Acos(normal.Y) * (180 / MathF.PI);
        tree.Item($"Raycast: {panel.View.Origin} + {hit.Distance} = {hit.Point}");
        tree.Item($"Normal: {normal} (slope={angle:f0})");
        tree.Item($"Material: {hit.Material:X}");
        if (hit.Object != null)
        {
            panel.Inspect(hit.Object);
            panel.Highlight(hit.Object);
        }
        tree.Item($"Vertices: {hit.V1}, {hit.V2}, {hit.V3}");
        panel.View.DrawWorldTriangle(hit.V1, hit.V2, hit.V3, 0xff0000ff, 2);
    }

    private RaycastHit? Cast(SceneWrapper* scene, Vector2 pixel, CollisionInspector panel)
    {
        var view = panel.View;
        var size = view.ViewportSize;
        Vector3 clip = new(2 * pixel.X / size.X - 1, 1 - 2 * pixel.Y / size.Y, 1);
        if (size.X <= 0 || size.Y <= 0 || !Matrix4x4.Invert(view.ViewProj, out var inverse)) return null;
        Vector4 position = Vector4.Transform(clip, inverse);
        if (MathF.Abs(position.W) < 1e-8f) return null;
        var point = new Vector3(position.X, position.Y, position.Z) / position.W;
        var direction = Vector3.Normalize(point - view.Origin);
        panel.Tree.Item($"Mouse pos: screen={pixel}, clip={clip}, dir={direction}");

        var selection = panel.Selection;
        var material = new RaycastMaterialFilter { Mask = selection.Mask, Value = selection.Material };
        Vector4 origin = new(view.Origin, 1);
        float distance = 100000;
        var query = new RaycastParams
        {
            Direction = &direction,
            Origin = &origin,
            MaterialFilter = &material,
            MaxDistance = &distance
        };
        RaycastHit hit = default;
        if (!scene->Raycast(&hit, selection.Layers, &query))
            return null;
        if (ImGui.GetIO().KeyShift)
            Saved = hit;
        return hit;
    }
}
