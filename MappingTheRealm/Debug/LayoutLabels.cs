using FFXIVClientStructs.FFXIV.Client.Game;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.Debug;

internal static class LayoutLabels
{
    internal static string Festivals(ReadOnlySpan<GameMain.Festival> entries)
    {
        var a = TerritoryIdentity.Pack(entries[0]);
        var b = TerritoryIdentity.Pack(entries[1]);
        var c = TerritoryIdentity.Pack(entries[2]);
        var d = TerritoryIdentity.Pack(entries[3]);
        return $"{a:X}.{b:X}.{c:X}.{d:X}";
    }

    internal static string VectorSource(Vector3 value)
        => $"new Vector3({Component(value.X)}, {Component(value.Y)}, {Component(value.Z)})";

    private static string Component(float value)
    {
        float magnitude = MathF.Abs(value);
        if (magnitude < 0.001f)
            return "0";
        float nearest = MathF.Round(value);
        if (MathF.Abs(value - nearest) < 0.001f)
            return nearest.ToString();

        if (MathF.Abs(magnitude - MathF.PI) < 0.1f)
            return value < 0 ? "-pi" : "pi";
        if (MathF.Abs(magnitude - MathF.PI / 2) < 0.1f)
            return value < 0 ? "-hpi" : "hpi";
        return value.ToString("0.###f");
    }
}
