using SharpDX.D3DCompiler;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using Format = SharpDX.DXGI.Format;
using Buffer = SharpDX.Direct3D11.Buffer;

namespace MappingTheRealm.Navigation.Render;

[StructLayout(LayoutKind.Sequential)]
internal readonly record struct OverlayPrimitive(Vector3 From, Vector3 To, float HalfWidth, uint Color, float Shape = 0);

// Values must match the shape constants in OverlayShader.
internal enum OverlayShape
{
    Circle = 0,
    Heart = 1,
    Sparkle = 2
}

public sealed class OverlayPipeline : IDisposable
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Constants
    {
        public Matrix4x4 ViewProj;
        public Vector3 CameraPos;
        public float LightingWorldYThreshold;
        public Matrix4x4 InvViewProj;
        public Vector2 ViewportSize;
        public Vector2 DepthScale;
        public float OcclusionTolerance;
        public float UIMaskEnabled;
        public Vector2 UIMaskScale;
    }

    private readonly Buffer frame;
    private readonly InputLayout layout, primitiveLayout;
    private readonly VertexShader surface, lines, primitives;
    private readonly PixelShader flat, shaded, primitivePixels;
    private readonly RasterizerState wire;
    private readonly DepthStencilState primitiveDepth;

    public ShaderResourceView? SceneDepth { get; set; }
    public ShaderResourceView? UIMask { get; set; }

    public OverlayPipeline(RenderContext render)
    {
        var device = render.Device;
        using var triangles = Compile("vs", "vs_5_0");
        using var segments = Compile("vsLines", "vs_5_0");
        using var unlit = Compile("psUnlit", "ps_5_0");
        using var lit = Compile("ps", "ps_5_0");
        using var shapes = Compile("vsPrimitive", "vs_5_0");
        using var shapePixels = Compile("psPrimitive", "ps_5_0");
        try
        {
            surface = new(device, triangles.Bytecode);
            lines = new(device, segments.Bytecode);
            flat = new(device, unlit.Bytecode);
            shaded = new(device, lit.Bytecode);
            primitives = new(device, shapes.Bytecode);
            primitivePixels = new(device, shapePixels.Bytecode);
            frame = new(device, Marshal.SizeOf<Constants>(), ResourceUsage.Default, BindFlags.ConstantBuffer,
                CpuAccessFlags.None, ResourceOptionFlags.None, 0);
            layout = new(device, triangles.Bytecode,
            [
                new("Position", 0, Format.R32G32B32_Float, 0),
                Column("World", 0), Column("World", 1), Column("World", 2), Column("Color", 0)
            ]);
            primitiveLayout = new(device, shapes.Bytecode,
            [
                PrimitiveColumn("Position", 0, Format.R32G32B32_Float),
                PrimitiveColumn("Position", 1, Format.R32G32B32_Float),
                PrimitiveColumn("Width", 0, Format.R32_Float),
                PrimitiveColumn("Color", 0, Format.R8G8B8A8_UNorm),
                PrimitiveColumn("Shape", 0, Format.R32_Float)
            ]);
            var depth = DepthStencilStateDescription.Default();
            depth.IsDepthEnabled = false;
            primitiveDepth = new(device, depth);
            var raster = RasterizerStateDescription.Default();
            raster.FillMode = FillMode.Wireframe;
            wire = new(device, raster);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private static InputElement Column(string semantic, int index)
        => new(semantic, index, Format.R32G32B32A32_Float, -1, 1, InputClassification.PerInstanceData, 1);

    private static InputElement PrimitiveColumn(string semantic, int index, Format format)
        => new(semantic, index, format, -1, 0, InputClassification.PerInstanceData, 1);

    private static CompilationResult Compile(string entry, string profile)
    {
        var result = ShaderBytecode.Compile(OverlayShader.Source, entry, profile);
        Svc.Log.Debug($"{entry} compile: {result.Message}");
        return result;
    }

    public void UpdateConstants(RenderContext render, Constants values)
    {
        values.ViewProj = Matrix4x4.Transpose(values.ViewProj);
        values.InvViewProj = Matrix4x4.Transpose(values.InvViewProj);
        render.Context.UpdateSubresource(ref values, frame);
    }

    public void Bind(RenderContext render, bool unlit, bool wireframe)
        => Select(render.Context, false, unlit, wireframe);

    public void BindLines(RenderContext render)
        => Select(render.Context, true, true, false);

    private void Select(DeviceContext commands, bool lineList, bool unlit, bool wireframe)
    {
        var input = commands.InputAssembler;
        input.InputLayout = layout;
        input.PrimitiveTopology = lineList ? PrimitiveTopology.LineList : PrimitiveTopology.TriangleList;
        commands.Rasterizer.State = wireframe ? wire : null;
        var vertex = commands.VertexShader;
        vertex.Set(lineList ? lines : surface);
        vertex.SetConstantBuffer(0, frame);
        BindPixels(commands, unlit ? flat : shaded);
    }

    private void BindPixels(DeviceContext commands, PixelShader shader)
    {
        var pixel = commands.PixelShader;
        pixel.Set(shader);
        pixel.SetConstantBuffer(0, frame);
        pixel.SetShaderResource(0, SceneDepth);
        pixel.SetShaderResource(1, UIMask);
    }

    internal void DrawPrimitives(RenderContext render, MeshStream<OverlayPrimitive> batch)
    {
        var commands = render.Context;
        var input = commands.InputAssembler;
        input.InputLayout = primitiveLayout;
        input.PrimitiveTopology = PrimitiveTopology.TriangleStrip;
        input.SetVertexBuffers(0, batch.Binding);
        commands.Rasterizer.State = null;
        commands.OutputMerger.SetDepthStencilState(primitiveDepth);
        commands.VertexShader.Set(primitives);
        commands.VertexShader.SetConstantBuffer(0, frame);
        BindPixels(commands, primitivePixels);
        commands.DrawInstanced(4, batch.Count, 0, 0);
    }

    public void Draw(RenderContext render, MeshBatch batch) => DrawSubset(render, batch, 0, batch.Meshes.Count);

    public void DrawSubset(RenderContext render, MeshBatch batch, int firstMesh, int numMeshes)
    {
        Bind(render, false, false);
        batch.DrawSubset(render, firstMesh, numMeshes);
    }

    public void Dispose()
    {
        primitiveDepth?.Dispose();
        primitiveLayout?.Dispose();
        primitivePixels?.Dispose();
        primitives?.Dispose();
        wire?.Dispose();
        layout?.Dispose();
        frame?.Dispose();
        shaded?.Dispose();
        flat?.Dispose();
        lines?.Dispose();
        surface?.Dispose();
    }
}
