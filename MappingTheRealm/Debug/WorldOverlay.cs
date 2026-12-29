using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility;
using MappingTheRealm.Navigation.Render;
using SharpDX.Direct3D11;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using CameraManager = FFXIVClientStructs.FFXIV.Client.Game.Control.CameraManager;
using Control = FFXIVClientStructs.FFXIV.Client.Game.Control.Control;
using Device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace MappingTheRealm.Navigation.Debug;

public sealed partial class WorldOverlay : IDisposable
{
    private readonly RenderContext render = new();
    private readonly OverlayPipeline? pipeline;
    private readonly SceneDepth depth = new();
    private readonly GameUIMask mask = new();
    private OverlaySurface? surface;
    private bool prepared, submitted, occlusion, hideUI, haveDepth;

    private readonly List<(Vector3 From, Vector3 To, uint Color, int Width)> lines = [];
    private readonly List<(Vector3 Center, float Radius, uint Color, OverlayShape Shape)> circles = [];
    private MeshStream<OverlayPrimitive>? primitives;
    private int primitiveCapacity;
    private Vector2 offset;
    public Vector3 Origin { get; private set; }
    public Vector2 ViewportSize { get; private set; }
    public Matrix4x4 ViewProj { get; private set; }

    internal bool OccludeByScene = true;
    internal bool HideBehindGameUI = true;
    public bool ResolutionScaled => haveDepth && depth.Size != ViewportSize;

    public WorldOverlay()
    {
        try
        {
            pipeline = new(render);
        }
        catch (Exception error)
        {
            Svc.Log.Error($"Failed to set up renderer. Some debug visualization will be unavailable. {error}");
        }
    }

    internal RenderContext RenderContext
    {
        get
        {
            submitted = true;
            return render;
        }
    }

    internal OverlayPipeline? Pipeline
    {
        get
        {
            if (pipeline == null || ViewportSize.X <= 0 || ViewportSize.Y <= 0)
                return null;
            if (!prepared)
                Prepare(pipeline);
            return pipeline;
        }
    }

    public void StartFrame()
    {
        CaptureCamera();
        offset = ImGuiHelpers.MainViewport.Pos;
        haveDepth = pipeline != null && depth.Update(render);
        occlusion = OccludeByScene && haveDepth;
        hideUI = HideBehindGameUI && !ResolutionScaled;
    }

    private unsafe void CaptureCamera()
    {
        var camera = CameraManager.Instance()->GetActiveCamera();
        var scene = camera == null ? null : camera->SceneCamera.RenderCamera;
        if (scene == null)
            return;
        Origin = scene->Origin;
        Matrix4x4 view = scene->ViewMatrix;
        view.M44 = 1;
        ViewProj = Projection() ?? view * (Matrix4x4)scene->ProjectionMatrix;
        var device = Device.Instance();
        ViewportSize = new(device->Width, device->Height);
    }

    private static unsafe Matrix4x4? Projection()
    {
        var control = Control.Instance();
        if (control == null)
            return null;
        Matrix4x4 value = control->ViewProjectionMatrix;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Thread.MemoryBarrier();
            Matrix4x4 next = control->ViewProjectionMatrix;
            if (value == next)
                return value;
            value = next;
        }
        return value;
    }

    private void Prepare(OverlayPipeline effect)
    {
        submitted = true;
        bool masked = hideUI && mask.Update(render);
        effect.SceneDepth = occlusion ? depth.View : null;
        effect.UIMask = masked ? mask.View : null;
        Matrix4x4.Invert(ViewProj, out var inverse);
        effect.UpdateConstants(render, new()
        {
            CameraPos = Origin,
            ViewProj = ViewProj,
            InvViewProj = inverse,
            LightingWorldYThreshold = MathF.Cos(55 * (MathF.PI / 180)),
            ViewportSize = ViewportSize,
            DepthScale = depth.Size / ViewportSize,
            OcclusionTolerance = occlusion ? 0.5f : 0,
            UIMaskEnabled = masked ? 1 : 0,
            UIMaskScale = mask.Size / ViewportSize
        });

        if (surface?.Size != ViewportSize)
        {
            var next = new OverlaySurface(render, (int)ViewportSize.X, (int)ViewportSize.Y);
            surface?.Dispose();
            surface = next;
        }
        surface.Bind(render);
        prepared = true;
    }

    public void EndFrame()
    {
        try
        {
            DrawPrimitives();
            if (submitted)
                render.Execute();
            if (prepared && surface != null)
            {
                var draw = ImGui.GetBackgroundDrawList(ImGuiHelpers.MainViewport);
                draw.AddImage(surface.ImguiHandle, offset, offset + surface.Size);
            }
        }
        finally
        {
            lines.Clear();
            circles.Clear();
            prepared = submitted = false;
        }
    }

    private void DrawPrimitives()
    {
        int count = lines.Count + circles.Count;
        if (count == 0 || Pipeline is not { } effect) return;
        if (primitives == null || count > primitiveCapacity)
        {
            int capacity = Math.Max(count, Math.Max(256, primitiveCapacity * 2));
            var next = new MeshStream<OverlayPrimitive>(render, capacity, BindFlags.VertexBuffer);
            primitives?.Dispose();
            primitives = next;
            primitiveCapacity = capacity;
        }

        var origin = new Vector3(offset, 0);
        primitives.Begin();
        try
        {
            foreach (var line in lines)
                primitives.Write(new(line.From - origin, line.To - origin, line.Width * 0.5f, line.Color));
            foreach (var point in circles)
                primitives.Write(new(point.Center - origin, point.Center - origin, point.Radius, point.Color, (float)point.Shape));
        }
        finally { primitives.End(); }
        effect.DrawPrimitives(render, primitives);
    }

    public void Dispose()
    {
        primitives?.Dispose();
        pipeline?.Dispose();
        surface?.Dispose();
        mask.Dispose();
        depth.Dispose();
        render.Dispose();
    }
}
