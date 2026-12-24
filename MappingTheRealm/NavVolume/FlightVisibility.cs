using System;
using System.Numerics;
using System.Runtime.Intrinsics;

namespace MappingTheRealm.Navigation.NavVolume;

internal sealed class FlightVisibility(Func<ulong, ulong, Vector3, Vector3, bool> evaluate)
{
    private struct Entry
    {
        public ulong From, To;
        public Vector3 Origin, Target;
        public bool Valid, Clear;
    }

    private readonly Entry[] entries = new Entry[8192];

    public void Reset() => Array.Clear(entries);

    public bool CanSee(int destination, ulong from, ulong to, Vector3 origin, Vector3 target)
    {
        ref var entry = ref entries[destination & (entries.Length - 1)];
        if (entry.Valid && entry.From == from && entry.To == to &&
            SameBits(entry.Origin, origin) && SameBits(entry.Target, target))
            return entry.Clear;

        bool clear = evaluate(from, to, origin, target);
        entry = new Entry { From = from, To = to, Origin = origin, Target = target, Valid = true, Clear = clear };
        return clear;
    }

    private static bool SameBits(Vector3 a, Vector3 b) =>
        a.AsVector128().AsInt32() == b.AsVector128().AsInt32();
}
