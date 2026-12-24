using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using System;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Navigation;

[StructLayout(LayoutKind.Explicit, Size = 0x70)]
internal unsafe struct ClientPathLayout
{
    [FieldOffset(0x60)] private Definition* _data;

    [StructLayout(LayoutKind.Explicit, Size = 0x70)]
    private struct Definition
    {
        [FieldOffset(0x18)] public PathSegment* Points;
        [FieldOffset(0x20)] public ushort Count;
    }

    public static Span<PathSegment> Read(ILayoutInstance* instance)
    {
        var data = ((ClientPathLayout*)instance)->_data;
        return data == null || data->Points == null ? [] : new Span<PathSegment>(data->Points, data->Count);
    }
}

[StructLayout(LayoutKind.Explicit, Size = 0x10)]
public struct PathSegment
{
    [FieldOffset(0)] public Vector3 Position;
    [FieldOffset(12)] public ushort UnkWord;
    [FieldOffset(14)] public byte UnkByte;
}
