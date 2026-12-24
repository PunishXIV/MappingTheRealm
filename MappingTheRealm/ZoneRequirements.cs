using System;
using System.Runtime.InteropServices;
using Lumina.Excel.Sheets;

namespace MappingTheRealm.Navigation;

[StructLayout(LayoutKind.Explicit, Size = 74)]
internal unsafe struct ExdZoneSharedGroup
{
    [FieldOffset(0)] private uint _group;
    [FieldOffset(4)] private fixed uint _rows[7];
    [FieldOffset(32)] private fixed uint _sequences[7];
    [FieldOffset(60)] private fixed byte _types[7];
    [FieldOffset(67)] private fixed byte _flags[7];

    public static implicit operator ExdZoneSharedGroup(ZoneSharedGroup source)
    {
        ExdZoneSharedGroup data = default;
        data._group = source.LGBSharedGroup;
        for (int i = 0; i < 6; i++)
        {
            data._rows[i] = source.RequirementRow[i].RowId;
            data._sequences[i] = source.RequirementQuestSequence[i];
            data._types[i] = source.RequirementType[i];
        }
        data._rows[6] = source.Unknown0;
        data._sequences[6] = source.Unknown1;
        data._types[6] = source.Unknown8;
        data._flags[0] = Convert.ToByte(source.Unknown9);
        data._flags[1] = Convert.ToByte(source.Unknown10);
        data._flags[2] = Convert.ToByte(source.Unknown11);
        data._flags[3] = Convert.ToByte(source.Unknown12);
        data._flags[4] = Convert.ToByte(source.Unknown13);
        data._flags[5] = Convert.ToByte(source.Unknown14);
        data._flags[6] = Convert.ToByte(source.Unknown15);
        return data;
    }

    public readonly uint CompletedIndex()
    {
        for (int i = 6; i >= 0; --i)
            if (_types[i] is >= 1 and <= 5)
                return (uint)i + 1;
        return 0;
    }
}

internal static unsafe class ZoneRequirements
{
    private static readonly Lazy<nint> Selector = new(() => Svc.SigScanner.ScanText(Signatures.GetEnabledRequirementIndex));

    public static uint Select(ExdZoneSharedGroup packed)
    {
        var select = (delegate* unmanaged<ExdZoneSharedGroup*, uint>)Selector.Value;
        return select(&packed);
    }

    public static uint[] Active(uint territory)
    {
        if (EnglishData.Row<TerritoryType>(territory) is not { } row)
            return [];

        var groups = row.ZoneSharedGroup.Value;
        var result = new uint[groups.Count];
        int i = 0;
        foreach (var group in groups)
            result[i++] = Select(group);
        return result;
    }
}
