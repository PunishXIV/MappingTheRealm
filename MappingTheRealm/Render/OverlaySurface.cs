using Dalamud.Bindings.ImGui;
using SharpDX.Direct3D11;
using System;
using System.Numerics;
using Format = SharpDX.DXGI.Format;

namespace MappingTheRealm.Navigation.Render;

public sealed class OverlaySurface : IDisposable
{
    private readonly Texture2D color;
    private readonly RenderTargetView output;
    private readonly ShaderResourceView image;
    private readonly Texture2D depth;
    private readonly DepthStencilView depthView;
    private readonly DepthStencilState test;
    private readonly float clearDepth;

    public Vector2 Size { get; }
    public ImTextureID ImguiHandle => new(image.NativePointer);

    public OverlaySurface(RenderContext render, int width, int height, bool reverseDepth = true)
    {
        Size = new(width, height);
        clearDepth = reverseDepth ? 0 : 1;
        var device = render.Device;
        var texture = new Texture2DDescription
        {
            Width = width,
            Height = height,
            ArraySize = 1,
            MipLevels = 1,
            SampleDescription = new(1, 0),
            Format = Format.R8G8B8A8_UNorm,
            BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource
        };

        color = new(device, texture);
        try
        {
            output = new(device, color);
            image = new(device, color);
            texture.Format = Format.D32_Float;
            texture.BindFlags = BindFlags.DepthStencil;
            depth = new(device, texture);
            depthView = new(device, depth);
            var rule = DepthStencilStateDescription.Default();
            rule.DepthComparison = reverseDepth ? Comparison.GreaterEqual : Comparison.Less;
            test = new(device, rule);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Bind(RenderContext render)
    {
        var commands = render.Context;
        commands.ClearRenderTargetView(output, default);
        commands.ClearDepthStencilView(depthView, DepthStencilClearFlags.Depth, clearDepth, 0);
        commands.Rasterizer.SetViewport(0, 0, Size.X, Size.Y);
        var merger = commands.OutputMerger;
        merger.SetDepthStencilState(test);
        merger.SetTargets(depthView, output);
    }

    public void Dispose()
    {
        test?.Dispose();
        depthView?.Dispose();
        depth?.Dispose();
        image?.Dispose();
        output?.Dispose();
        color.Dispose();
    }
}
