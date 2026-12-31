using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace MappingTheRealm.Navigation;

internal sealed class MapLegend
{
    internal const uint Foot = 0xff63eb69, Mount = 0xff42eaff, Fly = 0xffffa338, Water = 0xffff63cc,
        Transit = 0xff378cff, Teleport = 0xffffffff;
    internal const uint Walk = 0x6046e34e, Transfer = 0x663484ff, Disconnected = 0x665051ff, Dive = 0x66ffef23;
    internal const uint Undiscovered = 0x3544baff, Fishing = 0xffc9ea29, Unconfirmed = 0xffc9c1b6;

    internal const uint Blocked = 0xff4343ff, Costly = 0xff44acff;
    private const uint PlannedLeg = 1, LocalPath = 2;
    private enum Symbol { Line, Area, Dot, Dashed, Solid }
    private static readonly (uint Key, Symbol Shape, string Label)[] Entries =
    [
        (Foot, Symbol.Line, "Walk / sprint"),
        (Mount, Symbol.Line, "Mounted"),
        (Fly, Symbol.Line, "Flight"),
        (Water, Symbol.Line, "Swim / dive"),
        (Transit, Symbol.Line, "Aethernet / transfer"),
        (Teleport, Symbol.Line, "Teleport"),
        (PlannedLeg, Symbol.Dashed, "Planned leg"),
        (LocalPath, Symbol.Solid, "Ground or live path"),
        (Walk, Symbol.Area, "Walkable"),
        (Transfer, Symbol.Area, "Requires transfer"),
        (Disconnected, Symbol.Area, "Ground disconnected"),
        (Dive, Symbol.Area, "Dive area"),
        (Undiscovered, Symbol.Area, "Undiscovered"),
        (Blocked, Symbol.Line, "Exclusion"),
        (Costly, Symbol.Line, "Avoid if possible"),
        (Fishing, Symbol.Dot, "Fishing stand"),
        (Unconfirmed, Symbol.Dot, "Unconfirmed stand"),
    ];

    private readonly HashSet<uint> visible = [];
    private Vector2 min, max;

    internal void Begin() => visible.Clear();
    internal void Mark(uint color) => visible.Add(color);
    internal void Path(uint color, bool dashed)
    {
        Mark(color);
        visible.Add(dashed ? PlannedLeg : LocalPath);
    }

    internal bool Contains(Vector2 p) => p.X >= min.X && p.Y >= min.Y && p.X < max.X && p.Y < max.Y;

    internal void Draw(ImDrawListPtr draw, Vector2 topLeft, Vector2 bottomRight)
    {
        min = max = default;
        if (visible.Count == 0) return;
        var font = ImGui.GetFontSize();
        var width = ImGui.CalcTextSize(L.T("MTR   LEGEND")).X;
        foreach (var entry in Entries)
            if (visible.Contains(entry.Key)) width = Math.Max(width, ImGui.CalcTextSize(L.T(entry.Label)).X);
        var size = new Vector2(width + 2.8f * font, (2.1f + visible.Count * 1.18f) * font);
        var available = bottomRight - topLeft - new Vector2(1.2f, 2.4f) * font;
        var scale = Math.Min(0.9f, Math.Min(available.X / size.X, available.Y / size.Y));
        if (scale <= 0) return;
        min = new(topLeft.X + 0.6f * font, bottomRight.Y - 1.8f * font - size.Y * scale);
        max = min + size * scale;
        var unit = font * scale;
        draw.AddRectFilled(min, max, 0xe11c1816, unit * 0.4f);
        draw.AddRect(min, max, 0x807d9aba, unit * 0.4f);
        draw.AddText(ImGui.GetFont(), unit, min + new Vector2(0.55f, 0.4f) * unit, 0xff99ceff, L.T("MTR   LEGEND"));
        var center = min + new Vector2(1.15f, 2.15f) * unit;
        foreach (var (key, shape, label) in Entries)
        {
            if (!visible.Contains(key)) continue;
            var color = key | 0xff000000;
            var half = new Vector2(0.6f * unit, 0);
            switch (shape)
            {
                case Symbol.Area:
                    draw.AddRectFilled(center - new Vector2(unit * 0.34f), center + new Vector2(unit * 0.34f), color, 2);
                    break;
                case Symbol.Dot:
                    draw.AddCircleFilled(center, unit * 0.26f, color);
                    break;
                case Symbol.Dashed:
                    draw.AddLine(center - half, center - half * 0.2f, 0xffdddddd, 2);
                    draw.AddLine(center + half * 0.2f, center + half, 0xffdddddd, 2);
                    break;
                default:
                    draw.AddLine(center - half, center + half, shape == Symbol.Solid ? 0xffdddddd : color, 3);
                    break;
            }
            draw.AddText(ImGui.GetFont(), unit, center + new Vector2(1, -0.5f) * unit, 0xfff6f6f6, label);
            center.Y += 1.18f * unit;
        }
    }
}
