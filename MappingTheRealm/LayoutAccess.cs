using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.Interop;
using FFXIVClientStructs.STD;
using System;

namespace MappingTheRealm.Navigation;

internal static unsafe class LayoutAccess
{
    internal static string ReadString(byte* data)
        => data == null ? string.Empty : MemoryHelper.ReadStringNullTerminated((nint)data);

    internal static string ReadString(RefCountedString* data)
        => data == null ? string.Empty : data->DataString;

    internal static TValue* FindPtr<TKey, TValue>(this ref StdMap<TKey, Pointer<TValue>> entries, TKey key)
        where TKey : unmanaged, IComparable where TValue : unmanaged
    {
        if (!entries.TryGetValuePointer(key, out var item) || item == null)
            return null;
        return item->Value;
    }

    internal static ILayoutInstance* FindInstance(LayoutManager* layout, ulong key)
    {
        if (layout != null)
            foreach (var (_, group) in layout->InstancesByType)
            {
                if (group.Value == null)
                    continue;
                var match = group.Value->FindPtr(key);
                if (match != null)
                    return match;
            }
        return null;
    }

    public static LayoutManager.Filter* FindFilter(LayoutManager* layout)
    {
        LayoutManager.Filter* firstTerritory = null;
        foreach (var (_, entry) in layout->Filters)
        {
            var filter = entry.Value;
            if (layout->CfcId != 0 && filter->CfcId == layout->CfcId)
                return filter;
            if (layout->TerritoryTypeId != 0 && firstTerritory == null && filter->TerritoryTypeId == layout->TerritoryTypeId)
            {
                firstTerritory = filter;
                if (layout->CfcId == 0)
                    break;
            }
        }
        return layout->TerritoryTypeId != 0 ? firstTerritory : layout->Filters.FindPtr(layout->LayerFilterKey);
    }
}
