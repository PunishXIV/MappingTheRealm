using SharpDX.Direct3D11;
using SharpDX.DXGI;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Render;

public class GameUIMask : IDisposable
{
    private Texture2D? _copy;
    private bool _failed;
    public ShaderResourceView? View { get; private set; }
    public Vector2 Size { get; private set; }

    public unsafe bool Update(RenderContext ctx)
    {
        var device = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device.Instance();
        var bb = device != null && device->SwapChain != null ? device->SwapChain->BackBuffer : null;
        if (_failed || bb == null || bb->D3D11Texture2D == null)
            return false;

        var texture = new Texture2D((nint)bb->D3D11Texture2D);
        try
        {
            var desc = texture.Description;
            if (desc.SampleDescription.Count > 1)
                return false;
            if (_copy == null || _copy.Description.Width != desc.Width || _copy.Description.Height != desc.Height)
            {
                View?.Dispose();
                _copy?.Dispose();
                desc.BindFlags = BindFlags.ShaderResource;
                desc.Usage = ResourceUsage.Default;
                desc.CpuAccessFlags = CpuAccessFlags.None;
                desc.OptionFlags = ResourceOptionFlags.None;
                desc.Format = desc.Format switch
                {
                    Format.R8G8B8A8_Typeless => Format.R8G8B8A8_UNorm,
                    Format.B8G8R8A8_Typeless => Format.B8G8R8A8_UNorm,
                    Format.R10G10B10A2_Typeless => Format.R10G10B10A2_UNorm,
                    _ => desc.Format
                };
                _copy = new(ctx.Device, desc);
                View = new(ctx.Device, _copy);
            }
            ctx.Context.CopyResource(texture, _copy);
            Size = new(desc.Width, desc.Height);
            return true;
        }
        catch (Exception ex)
        {
            Svc.Log.Error($"Failed to copy back buffer, debug drawing won't be hidden behind game ui: {ex.Message}");
            _failed = true;
            return false;
        }
        finally
        {
            texture.NativePointer = 0;
        }
    }

    public void Dispose()
    {
        View?.Dispose();
        View = null;
        _copy?.Dispose();
        _copy = null;
    }
}
