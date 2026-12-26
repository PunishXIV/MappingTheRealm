using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Utility.Raii;
using static MappingTheRealm.Navigation.TravelUI.WorldTravelTheme;

namespace MappingTheRealm.Navigation.TravelUI;

internal enum ButtonKind { Normal, Primary, Danger, Quiet }

internal static class UiWidgets
{
    internal static float Px(float value) => value * ImGuiHelpers.GlobalScale;

    internal static bool Button(string label, ButtonKind kind, float width = 0, float height = 0)
    {
        var (background, hovered, text) = kind switch
        {
            ButtonKind.Primary => (Accent, Accent with { W = 0.85f }, Ink),
            ButtonKind.Danger => (DangerSoft, Danger with { W = 0.26f }, Danger),
            ButtonKind.Quiet => (Vector4.Zero, Field, Text2),
            _ => (Field, FieldHovered, Text),
        };
        if (kind == ButtonKind.Primary && IsPride(ThemePart.Accent) && width > 0 && height > 0)
        {
            var start = ImGui.GetCursorScreenPos();
            RainbowFill(ImGui.GetWindowDrawList(), start, start + new Vector2(width, height), Rounding);
            background = Vector4.Zero;
            hovered = Vector4.One with { W = 0.22f };
        }
        using var colors = ImRaii.PushColor(ImGuiCol.Button, background)
            .Push(ImGuiCol.ButtonHovered, hovered)
            .Push(ImGuiCol.ButtonActive, hovered)
            .Push(ImGuiCol.Text, text);
        return ImGui.Button(label, new Vector2(width, height));
    }

    internal static bool IconButton(string id, FontAwesomeIcon icon, string tooltip, bool pressed = false, float size = 26)
    {
        var side = Px(size);
        var start = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(id, new Vector2(side, side));
        var hovered = ImGui.IsItemHovered();
        var disabled = ImGui.GetStyle().Alpha < 1;
        var draw = ImGui.GetWindowDrawList();
        if (pressed) draw.AddRectFilled(start, start + new Vector2(side), U32(AccentSoft), Rounding);
        else if (hovered && !disabled) draw.AddRectFilled(start, start + new Vector2(side), U32(Field), Rounding);
        var glyph = icon.ToIconString();
        var glyphSize = Px(13);
        var extent = GlyphSize(glyph, glyphSize);
        var color = pressed ? Accent : hovered && !disabled ? Text : Text2;
        draw.AddText(UiBuilder.IconFont, glyphSize, start + (new Vector2(side) - extent) / 2, U32(color with { W = color.W * ImGui.GetStyle().Alpha }), glyph);
        if (hovered && tooltip.Length > 0) ImGui.SetTooltip(tooltip);
        return clicked;
    }

    internal static bool Switch(string id, ref bool value) => SwitchLabel(id, ref value);

    internal static bool SwitchLabel(string label, ref bool value)
    {
        var split = label.IndexOf("##", StringComparison.Ordinal);
        var shown = split < 0 ? label : label[..split];
        var track = new Vector2(Px(28), Px(16));
        var height = MathF.Max(track.Y, ImGui.GetFrameHeight());
        var textWidth = shown.Length > 0 ? Px(6) + ImGui.CalcTextSize(shown).X : 0;
        var start = ImGui.GetCursorScreenPos();
        var clicked = ImGui.InvisibleButton(label, new Vector2(track.X + textWidth, height));
        var hovered = ImGui.IsItemHovered();
        if (clicked) value = !value;
        var alpha = ImGui.GetStyle().Alpha;
        var top = start + new Vector2(0, (height - track.Y) / 2);
        var draw = ImGui.GetWindowDrawList();
        var fill = value ? Accent : hovered ? FieldHovered : Line2;
        if (value && IsPride(ThemePart.Accent)) RainbowFill(draw, top, top + track, track.Y / 2);
        else draw.AddRectFilled(top, top + track, U32(fill with { W = fill.W * alpha }), track.Y / 2);
        var knob = value ? Ink : Text3;
        var radius = track.Y / 2 - Px(2.5f);
        var x = value ? top.X + track.X - track.Y / 2 : top.X + track.Y / 2;
        draw.AddCircleFilled(new Vector2(x, top.Y + track.Y / 2), radius, U32(knob with { W = knob.W * alpha }), 16);
        if (shown.Length > 0)
            draw.AddText(new Vector2(start.X + track.X + Px(6), start.Y + (height - ImGui.GetTextLineHeight()) / 2),
                U32((hovered ? Text : Text2) with { W = alpha }), shown);
        return clicked;
    }

    internal static void FitCombo(params ReadOnlySpan<string> entries)
    {
        var widest = 0f;
        foreach (var entry in entries) widest = MathF.Max(widest, ImGui.CalcTextSize(entry).X);
        FitComboWidth(widest);
    }

    internal static void FitComboWidth(float textWidth) =>
        ImGui.SetNextItemWidth(MathF.Max(1, MathF.Min(ImGui.GetContentRegionAvail().X,
            textWidth + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFrameHeight())));

    internal static void Progress(float fraction, string label)
    {
        fraction = Math.Clamp(float.IsFinite(fraction) ? fraction : 0, 0, 1);
        var start = ImGui.GetCursorScreenPos();
        var size = new Vector2(ImGui.GetContentRegionAvail().X, ImGui.GetFrameHeight());
        var end = start + size;
        var split = new Vector2(start.X + size.X * fraction, end.Y);
        var rounding = ImGui.GetStyle().FrameRounding;
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, end, U32(Field), rounding);
        if (IsPride(ThemePart.Accent)) RainbowFill(draw, start, split, rounding);
        else if (fraction > 0) draw.AddRectFilled(start, split, U32(Accent), rounding);
        var textSize = ImGui.CalcTextSize(label);
        var text = start + (size - textSize) / 2;
        draw.PushClipRect(start, split, true);
        draw.AddText(text, U32(Ink), label);
        draw.PopClipRect();
        draw.PushClipRect(new Vector2(split.X, start.Y), end, true);
        draw.AddText(text, U32(Text), label);
        draw.PopClipRect();
        ImGui.Dummy(size);
    }

    internal static void Bold(ImDrawListPtr draw, Vector2 pos, Vector4 color, string text)
    {
        var col = U32(color);
        pos = Snap(pos);
        draw.AddText(pos, col, text);
        draw.AddText(pos + new Vector2(MathF.Max(1, MathF.Round(Px(0.6f))), 0), col, text);
    }

    internal static Vector2 Snap(Vector2 pos) => new(MathF.Round(pos.X), MathF.Round(pos.Y));

    internal static void BoldText(string text, Vector4? color = null)
    {
        var pos = ImGui.GetCursorScreenPos();
        var size = ImGui.CalcTextSize(text);
        Bold(ImGui.GetWindowDrawList(), pos, color ?? Text, text);
        ImGui.Dummy(size + new Vector2(1, 0));
    }

    internal static float BoldWidth(string text) => ImGui.CalcTextSize(text).X + 1;

    internal static float SegmentedWidth(ReadOnlySpan<string> labels)
    {
        var width = Px(4);
        foreach (var label in labels) width += ImGui.CalcTextSize(label).X + Px(16) + Px(1);
        return width - Px(1);
    }

    internal static bool Segmented(string id, ReadOnlySpan<string> labels, ref int selected, float height = 22)
    {
        var start = ImGui.GetCursorScreenPos();
        var pad = Px(2);
        var size = new Vector2(SegmentedWidth(labels), Px(height));
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + size, U32(Window), Rounding + pad);
        var x = start.X + pad;
        var changed = false;
        var alpha = ImGui.GetStyle().Alpha;
        ImGui.PushID(id);
        for (var i = 0; i < labels.Length; i++)
        {
            var text = ImGui.CalcTextSize(labels[i]);
            var button = new Vector2(text.X + Px(16), size.Y - 2 * pad);
            var min = new Vector2(x, start.Y + pad);
            ImGui.SetCursorScreenPos(min);
            if (ImGui.InvisibleButton(labels[i], button) && selected != i)
            {
                selected = i;
                changed = true;
            }
            var hovered = ImGui.IsItemHovered();
            var on = selected == i;
            if (on && IsPride(ThemePart.Accent)) RainbowFill(draw, min, min + button, Rounding);
            else if (on) draw.AddRectFilled(min, min + button, U32(Field with { W = alpha }), Rounding);
            var pos = min + (button - text) / 2;
            var color = (on && IsPride(ThemePart.Accent) ? Ink : on || hovered ? Text : Text3) with { W = alpha };
            if (on) Bold(draw, pos, color, labels[i]);
            else draw.AddText(pos, U32(color), labels[i]);
            x += button.X + Px(1);
        }
        ImGui.PopID();
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(size);
        return changed;
    }

    internal static void Chip(string text, Vector4 color)
    {
        var start = ImGui.GetCursorScreenPos();
        var height = Px(17);
        var size = new Vector2(ImGui.CalcTextSize(text).X + Px(12), height);
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + size, U32(color with { W = 0.14f }), height / 2);
        draw.AddText(Snap(start + new Vector2(Px(6), (height - ImGui.GetTextLineHeight()) / 2)), U32(color), text);
        ImGui.Dummy(size);
    }

    internal static void Notice(FontAwesomeIcon icon, Vector4 color, string text)
    {
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var textX = Px(8 + 13 + 6);
        var wrap = width - textX - Px(8);
        var textSize = ImGui.CalcTextSize(text, false, wrap);
        var size = new Vector2(width, textSize.Y + Px(6));
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + size, U32(color with { W = 0.12f }), Rounding);
        Glyph(start + new Vector2(Px(8 + 6.5f), Px(3) + ImGui.GetTextLineHeight() / 2), icon, color, Px(11));
        draw.AddText(ImGui.GetFont(), ImGui.GetFontSize(), start + new Vector2(textX, Px(3)), U32(Text2), text, wrap);
        ImGui.Dummy(size);
    }

    internal static void SettingRow(string label, float controlWidth, float controlHeight, string? hint = null, string? chip = null)
    {
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.GetContentRegionAvail().X;
        var height = Px(26);
        var draw = ImGui.GetWindowDrawList();
        draw.AddLine(start, start + new Vector2(width, 0), U32(Line));
        var textY = start.Y + (height - ImGui.GetTextLineHeight()) / 2;
        draw.AddText(new Vector2(start.X, textY), U32(Text), label);
        if (chip != null)
        {
            ImGui.SetCursorScreenPos(new Vector2(start.X + ImGui.CalcTextSize(label).X + Px(6), start.Y + (height - Px(17)) / 2));
            Chip(chip, Warning);
        }
        ImGui.SetCursorScreenPos(start);
        ImGui.Dummy(new Vector2(MathF.Max(1, width - controlWidth - Px(8)), RowItemHeight));
        if (hint != null && ImGui.IsItemHovered()) ImGui.SetTooltip(hint);
        ImGui.SetCursorScreenPos(new Vector2(start.X + width - controlWidth, start.Y + (height - controlHeight) / 2));
    }

    internal static void EndSettingRow(Vector2 rowStart)
    {
        ImGui.SetCursorScreenPos(rowStart);
        ImGui.Dummy(new Vector2(1, RowItemHeight));
    }

    private static float RowItemHeight => MathF.Max(1, Px(26) - ImGui.GetStyle().ItemSpacing.Y);

    internal static float RowControlWidth => MathF.Min(Px(200), ImGui.GetContentRegionAvail().X * 0.5f);

    internal static Vector2 ControlRow(string label, string? hint = null, float width = 0)
    {
        var start = ImGui.GetCursorScreenPos();
        if (width <= 0) width = RowControlWidth;
        SettingRow(label, width, ImGui.GetFrameHeight(), hint);
        ImGui.SetNextItemWidth(width);
        return start;
    }

    internal static void ValueRow(string label, string value, string? hint = null)
    {
        var start = ImGui.GetCursorScreenPos();
        var width = ImGui.CalcTextSize(value).X;
        SettingRow(label, width, ImGui.GetTextLineHeight(), hint);
        ImGui.TextColored(Text3, value);
        EndSettingRow(start);
    }

    internal static float ComboWidth(float textWidth) => textWidth + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFrameHeight();

    internal static void Note(string text)
    {
        using var color = ImRaii.PushColor(ImGuiCol.Text, Text4);
        ImGui.TextWrapped(text);
    }

    internal static ColumnScope Column(string id, int index, int count)
    {
        var gap = Px(8);
        var total = ImGui.GetWindowContentRegionMax().X - ImGui.GetWindowContentRegionMin().X;
        var width = MathF.Floor((total - gap * (count - 1)) / count);
        if (index > 0) ImGui.SameLine(0, gap);
        var padding = ImGui.GetStyle().WindowPadding;
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Px(8), 0));
        var open = ImGui.BeginChild(id, new Vector2(index == count - 1 ? 0 : width, 0), false, ImGuiWindowFlags.AlwaysUseWindowPadding);
        ImGui.PopStyleVar();
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, padding);
        return new ColumnScope(open);
    }

    internal readonly struct ColumnScope(bool open) : IDisposable
    {
        public bool Success => open;
        public static implicit operator bool(ColumnScope scope) => scope.Success;

        public void Dispose()
        {
            ImGui.PopStyleVar();
            ImGui.EndChild();
        }
    }

    internal static bool SwitchRow(string label, ref bool value, string? hint = null, string? chip = null)
    {
        var start = ImGui.GetCursorScreenPos();
        SettingRow(label, Px(28), ImGui.GetFrameHeight(), hint, chip);
        ImGui.PushID(label);
        var changed = Switch("##switch", ref value);
        ImGui.PopID();
        EndSettingRow(start);
        return changed;
    }

    internal static Card BeginCard(string title, string? meta = null, bool inline = false) => new(title, meta, inline);

    internal static void DrawPanel(ImDrawListPtr draw, Vector2 min, Vector2 max)
    {
        var radius = Rounding + 1;
        draw.AddRectFilled(min, max, U32(IsPride(ThemePart.Panels) ? Pane with { W = 0.38f } : Pane), radius);
        draw.AddRect(min, max, U32(Line), radius);
        if (IsPride(ThemePart.Panels))
            RainbowFill(draw, min + new Vector2(radius, 0), new(max.X - radius, min.Y + Px(2)));
    }

    internal readonly struct Card : IDisposable
    {
        private readonly float top, header;

        internal Card(string title, string? meta, bool inline)
        {
            var draw = ImGui.GetWindowDrawList();
            draw.ChannelsSplit(2);
            draw.ChannelsSetCurrent(1);
            var start = ImGui.GetCursorScreenPos();
            top = start.Y;
            header = start.Y + Px(8);
            var row = Px(22);
            var textY = header + (row - ImGui.GetTextLineHeight()) / 2;
            Bold(draw, new Vector2(start.X, textY), Text, title);
            if (meta is { Length: > 0 })
                draw.AddText(new Vector2(inline ? start.X + BoldWidth(title) + Px(6) : Right - ImGui.CalcTextSize(meta).X, textY), U32(Text4), meta);
            ImGui.SetCursorScreenPos(new Vector2(start.X, header + row + Px(6)));
        }

        private static float Right => ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMax().X;

        internal Vector2 HeaderControl(float width, float height = 22)
        {
            var back = ImGui.GetCursorScreenPos();
            ImGui.SetCursorScreenPos(new Vector2(Right - width, header + (Px(22) - Px(height)) / 2));
            return back;
        }

        public void Dispose()
        {
            var draw = ImGui.GetWindowDrawList();
            var bottom = ImGui.GetCursorScreenPos().Y - ImGui.GetStyle().ItemSpacing.Y + Px(8);
            var padding = ImGui.GetStyle().WindowPadding.X;
            var left = ImGui.GetWindowPos().X + ImGui.GetWindowContentRegionMin().X - padding;
            var right = Right + padding;
            draw.ChannelsSetCurrent(0);
            DrawPanel(draw, new(left, top), new(right, bottom));
            draw.ChannelsMerge();
            ImGui.SetCursorScreenPos(new Vector2(ImGui.GetCursorScreenPos().X, bottom + Px(8)));
            ImGui.Dummy(Vector2.Zero);
        }
    }

    internal static void Spinner(Vector2 center, float radius, float thickness)
    {
        var draw = ImGui.GetWindowDrawList();
        draw.AddCircle(center, radius, U32(Text with { W = 0.14f }), 32, thickness);
        var start = (float)(ImGui.GetTime() * 3.2 % (Math.PI * 2));
        draw.PathArcTo(center, radius, start, start + 1.7f, 20);
        draw.PathStroke(U32(Accent), ImDrawFlags.None, thickness);
    }

    internal static void Glyph(Vector2 center, FontAwesomeIcon icon, Vector4 color, float size) => Glyph(center, icon.ToIconString(), color, size);

    internal static void Glyph(Vector2 center, string glyph, Vector4 color, float size)
    {
        var extent = GlyphSize(glyph, size);
        ImGui.GetWindowDrawList().AddText(UiBuilder.IconFont, size, center - extent / 2, U32(color), glyph);
    }

    private static Vector2 GlyphSize(string glyph, float size)
    {
        ImGui.PushFont(UiBuilder.IconFont);
        var extent = ImGui.CalcTextSize(glyph) * (size / ImGui.GetFontSize());
        ImGui.PopFont();
        return extent;
    }

    internal static string Clock(TimeSpan time) => time.TotalHours >= 1
        ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
        : $"{time.Minutes}:{time.Seconds:00}";
}
