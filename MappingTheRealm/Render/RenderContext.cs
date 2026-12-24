using SharpDX.Direct3D11;
using System;
using System.Runtime.InteropServices;
using GameDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace MappingTheRealm.Navigation.Render;

public sealed class RenderContext : IDisposable
{
    public Device Device { get; }
    public DeviceContext Context { get; }

    public unsafe RenderContext() : this((nint)GameDevice.Instance()->D3D11Forwarder) { }

    internal RenderContext(nint device)
    {
        if (device == 0)
            throw new InvalidOperationException("No Direct3D device is available.");

        Marshal.AddRef(device);
        Device = new(device);
        try
        {
            Context = new(Device);
        }
        catch
        {
            Device.Dispose();
            throw;
        }
    }

    public void Execute()
    {
        using var commands = Context.FinishCommandList(false);
        Device.ImmediateContext.ExecuteCommandList(commands, true);
    }

    public void Dispose()
    {
        Context.Dispose();
        Device.Dispose();
    }
}
