using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using System;
using ControlPoint = FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer.PathLayoutInstance.ControlPointData.ControlPoint;

namespace MappingTheRealm.Navigation;

internal static unsafe class ClientPathLayout
{
    public static ReadOnlySpan<ControlPoint> Read(ILayoutInstance* instance)
    {
        var data = instance == null ? null : ((ClientPathLayoutInstance*)instance)->Data;
        return data == null || data->ControlPoints == null || data->Count <= 0
            ? [] : new ReadOnlySpan<ControlPoint>(data->ControlPoints, data->Count);
    }
}
