using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Render;

public class SceneDepth : IDisposable
{
    private nint _texture;
    public ShaderResourceView? View { get; private set; }
    public Vector2 Size { get; private set; }

    public unsafe bool Update(RenderContext ctx)
    {
        var rtm = RenderTargetManager.Instance();
        var depth = rtm != null ? rtm->DepthStencil : null;
        if (depth == null || depth->D3D11Texture2D == null)
            return false;

        if ((nint)depth->D3D11Texture2D != _texture)
        {
            View?.Dispose();
            View = null;
            _texture = (nint)depth->D3D11Texture2D;
            var texture = new Texture2D(_texture);
            try
            {
                View = new(ctx.Device, texture, new ShaderResourceViewDescription()
                {
                    Format = Format.R24_UNorm_X8_Typeless,
                    Dimension = ShaderResourceViewDimension.Texture2D,
                    Texture2D = new() { MostDetailedMip = 0, MipLevels = 1 }
                });
            }
            catch (Exception ex)
            {
                Svc.Log.Error($"Failed to create scene depth view, debug geometry won't be occluded: {ex.Message}");
            }
            finally
            {
                texture.NativePointer = 0;
            }
        }

        Size = new(depth->ActualWidth, depth->ActualHeight);
        return View != null;
    }

    public void Dispose()
    {
        View?.Dispose();
        View = null;
        _texture = 0;
    }
}
