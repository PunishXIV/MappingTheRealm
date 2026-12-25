using Dalamud.Bindings.ImGui;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation.TravelUI;

internal enum UiThemeKind { Knight, Punish, Dalamud, Pride }

internal static class WorldTravelTheme
{
    private sealed record Palette(Vector4 Page, Vector4 Bar, Vector4 Window, Vector4 Pane, Vector4 Field, Vector4 FieldHovered,
        Vector4 Line, Vector4 Line2, Vector4 Text, Vector4 Text2, Vector4 Text3, Vector4 Text4, Vector4 Accent, Vector4 Ink,
        Vector4 Success, Vector4 Warning, Vector4 Danger, float Rounding);

    private static readonly Palette Punish = new(Hex(0x0D0C0C), Hex(0x141211), Hex(0x1A1817), Hex(0x221F1E), Hex(0x2A2625), Hex(0x322D2B),
        Hex(0x2C2725), Hex(0x3A312E), Hex(0xF2EDE8), Hex(0xCFC5BE), Hex(0xB0A49C), Hex(0x968A83), Hex(0xFD9642), Hex(0x1E1208),
        Hex(0x8AC997), Hex(0xE6B326), Hex(0xF2705F), 3);

    private static readonly Palette Knight = new(Hex(0x0E0E0E), Hex(0x141414), Hex(0x1A1A1A), Hex(0x262626), Hex(0x2E2E2E), Hex(0x333333),
        Hex(0x2C2C2C), Hex(0x404040), Hex(0xE0E0E0), Hex(0xC8C8C8), Hex(0xB0B0B0), Hex(0x8C8C8C), Hex(0xFF6B9E), Hex(0x1A0A10),
        Hex(0x4ADE80), Hex(0xE6B326), Hex(0xF04545), 5);

    internal static readonly Vector4[] Rainbow =
        [Hex(0xFF707C), Hex(0xFFA452), Hex(0xFFDC61), Hex(0x52DB99), Hex(0x68B5FF), Hex(0xC295FF)];
    private static readonly Vector4[] RainbowBackground =
        [Hex(0x8B1334), Hex(0x793400), Hex(0x5D4A00), Hex(0x00512A), Hex(0x033E99), Hex(0x5F1BA6)];

    private static readonly Palette Pride = new(Hex(0x070A10), Hex(0x090D14), Hex(0x0C111A), Hex(0x111823), Hex(0x233141), Hex(0x354A61),
        Hex(0x516374), Hex(0x7487A3), Hex(0xFFFFFF), Hex(0xF5F7FE), Hex(0xE2E9F4), Hex(0xD6E0F0), Hex(0x85C6FF), Hex(0x0B1018),
        Rainbow[3], Rainbow[2], Hex(0xFFA8B0), 5);

    private static Palette current = Punish;

    internal static UiThemeKind Kind { get; set; } = UiThemeKind.Punish;
    internal static Vector4 KnightAccent => Knight.Accent;
    internal static Vector4 PunishAccent => Punish.Accent;

    internal static Vector4 Page => current.Page;
    internal static Vector4 Bar => current.Bar;
    internal static Vector4 Window => current.Window;
    internal static Vector4 Pane => current.Pane;
    internal static Vector4 Field => current.Field;
    internal static Vector4 FieldHovered => current.FieldHovered;
    internal static Vector4 Line => current.Line;
    internal static Vector4 Line2 => current.Line2;
    internal static Vector4 Text => current.Text;
    internal static Vector4 Text2 => current.Text2;
    internal static Vector4 Text3 => current.Text3;
    internal static Vector4 Text4 => current.Text4;
    internal static Vector4 Accent => current.Accent;
    internal static Vector4 Ink => current.Ink;
    internal static Vector4 AccentSoft => current.Accent with { W = 0.16f };
    internal static Vector4 Success => current.Success;
    internal static Vector4 Warning => current.Warning;
    internal static Vector4 Danger => current.Danger;
    internal static Vector4 DangerSoft => current.Danger with { W = 0.16f };
    internal static float Rounding => current.Rounding;

    private static readonly Vector4[] PunishTints = [Hex(0x6FD1C0), Hex(0xB9A2F0), Hex(0x8EBDF2)];
    private static readonly Vector4[] KnightTints = [Hex(0x2DD4BF), Hex(0xA78BFA), Hex(0x7DB4F5)];
    internal static Vector4 Tint(int index) => Kind == UiThemeKind.Pride ? Rainbow[index % Rainbow.Length]
        : (index & 3) == 0 ? Accent
        : (Kind == UiThemeKind.Punish ? PunishTints : KnightTints)[(index & 3) - 1];

    internal static Vector4 Selected => AccentSoft;
    internal static Vector4 Card => Pane;
    internal static Vector4 Border => Line2;
    internal static Vector4 ButtonHovered => FieldHovered;
    internal static Vector4 TextPrimary => Text;
    internal static Vector4 TextSecondary => Text3;

    internal static uint U32(Vector4 color) => ImGui.GetColorU32(color);

    internal static uint RainbowColor(float fraction)
    {
        var scaled = fraction * (Rainbow.Length - 1);
        var index = Math.Min((int)scaled, Rainbow.Length - 2);
        return U32(Vector4.Lerp(Rainbow[index], Rainbow[index + 1], scaled - index));
    }

    internal static void RainbowFill(ImDrawListPtr draw, Vector2 min, Vector2 max, float rounding = 0)
    {
        if (max.X <= min.X || max.Y <= min.Y) return;
        if (rounding > 0 && max.X - min.X > 2 * (rounding + 1))
        {
            var cap = rounding + 1;
            draw.AddRectFilled(min, max with { X = min.X + cap }, U32(Rainbow[0]), rounding, ImDrawFlags.RoundCornersLeft);
            draw.AddRectFilled(min with { X = max.X - cap }, max, U32(Rainbow[^1]), rounding, ImDrawFlags.RoundCornersRight);
            min.X += cap;
            max.X -= cap;
        }
        var span = (max.X - min.X) / (Rainbow.Length - 1);
        for (var i = 0; i < Rainbow.Length - 1; i++)
        {
            var left = U32(Rainbow[i]);
            var right = U32(Rainbow[i + 1]);
            draw.AddRectFilledMultiColor(new(min.X + i * span, min.Y), new(min.X + (i + 1) * span, max.Y),
                left, right, right, left);
        }
    }

    private static float RainbowPhase => (float)(ImGui.GetTime() / 5 % Rainbow.Length);

    internal static void DrawWindowBackground()
    {
        if (Kind != UiThemeKind.Pride) return;
        var draw = ImGui.GetWindowDrawList();
        var start = ImGui.GetWindowPos();
        var size = ImGui.GetWindowSize();
        var span = size.X / Rainbow.Length;
        var phase = RainbowPhase;
        var index = (int)phase;
        var x = start.X - (phase - index) * span;
        var left = RainbowBackground[index % Rainbow.Length];
        for (var i = 1; i <= Rainbow.Length + 1; i++)
        {
            var right = RainbowBackground[(index + i) % Rainbow.Length];
            var next = RainbowBackground[(index + i + 1) % Rainbow.Length];
            draw.AddRectFilledMultiColor(new(x, start.Y), new(x + span, start.Y + size.Y),
                U32(left), U32(right), U32(Darker(next)), U32(Darker(right)));
            left = right;
            x += span;
        }
    }

    internal static IDisposable Push()
    {
        if (Kind == UiThemeKind.Dalamud)
        {
            current = FromStyle();
            return Scope.Empty;
        }
        current = Kind switch
        {
            UiThemeKind.Knight => Knight,
            UiThemeKind.Pride => Pride,
            _ => Punish
        };
        var p = current;
        var title = p.Bar;
        var border = p.Line2;
        if (Kind == UiThemeKind.Pride)
        {
            var phase = RainbowPhase;
            var index = (int)phase;
            var next = (index + 1) % Rainbow.Length;
            title = Vector4.Lerp(RainbowBackground[index % Rainbow.Length], RainbowBackground[next], phase - index);
            border = Vector4.Lerp(Rainbow[index % Rainbow.Length], Rainbow[next], phase - index);
        }
        var check = Kind == UiThemeKind.Pride ? Rainbow[3] : p.Accent;
        var slider = Kind == UiThemeKind.Pride ? Rainbow[1] : p.Accent;
        var plot = Kind == UiThemeKind.Pride ? Rainbow[2] : p.Accent;
        ReadOnlySpan<(ImGuiCol, Vector4)> colors =
        [
            (ImGuiCol.WindowBg, p.Window), (ImGuiCol.ChildBg, Vector4.Zero), (ImGuiCol.PopupBg, p.Pane),
            (ImGuiCol.Border, border), (ImGuiCol.BorderShadow, Vector4.Zero),
            (ImGuiCol.FrameBg, p.Field), (ImGuiCol.FrameBgHovered, p.FieldHovered), (ImGuiCol.FrameBgActive, p.FieldHovered),
            (ImGuiCol.TitleBg, title), (ImGuiCol.TitleBgActive, title), (ImGuiCol.TitleBgCollapsed, title), (ImGuiCol.MenuBarBg, p.Bar),
            (ImGuiCol.ScrollbarBg, Vector4.Zero), (ImGuiCol.ScrollbarGrab, p.Line2), (ImGuiCol.ScrollbarGrabHovered, p.Text4),
            (ImGuiCol.ScrollbarGrabActive, p.Accent), (ImGuiCol.CheckMark, check), (ImGuiCol.SliderGrab, slider),
            (ImGuiCol.SliderGrabActive, plot), (ImGuiCol.Button, p.Field), (ImGuiCol.ButtonHovered, p.FieldHovered),
            (ImGuiCol.ButtonActive, p.Line2), (ImGuiCol.Header, p.Accent with { W = 0.16f }),
            (ImGuiCol.HeaderHovered, p.Field), (ImGuiCol.HeaderActive, p.Accent with { W = 0.24f }),
            (ImGuiCol.Separator, p.Line), (ImGuiCol.SeparatorHovered, p.Accent), (ImGuiCol.SeparatorActive, p.Accent),
            (ImGuiCol.ResizeGrip, Vector4.Zero), (ImGuiCol.ResizeGripHovered, p.Accent with { W = 0.5f }), (ImGuiCol.ResizeGripActive, p.Accent),
            (ImGuiCol.Tab, p.Bar), (ImGuiCol.TabHovered, p.Field), (ImGuiCol.TabActive, p.Window),
            (ImGuiCol.TabUnfocused, p.Bar), (ImGuiCol.TabUnfocusedActive, p.Window),
            (ImGuiCol.PlotLines, p.Accent), (ImGuiCol.PlotHistogram, plot),
            (ImGuiCol.TableHeaderBg, p.Bar), (ImGuiCol.TableBorderStrong, p.Line), (ImGuiCol.TableBorderLight, p.Line),
            (ImGuiCol.TableRowBg, Vector4.Zero), (ImGuiCol.TableRowBgAlt, p.Pane with { W = 0.6f }),
            (ImGuiCol.Text, p.Text), (ImGuiCol.TextDisabled, p.Text4), (ImGuiCol.TextSelectedBg, p.Accent with { W = 0.3f }),
            (ImGuiCol.NavHighlight, p.Accent), (ImGuiCol.ModalWindowDimBg, new Vector4(0, 0, 0, 0.5f)),
        ];
        foreach (var (slot, color) in colors)
            ImGui.PushStyleColor(slot, color);
        ReadOnlySpan<(ImGuiStyleVar, float)> sizes =
        [
            (ImGuiStyleVar.WindowRounding, p.Rounding + 2), (ImGuiStyleVar.ChildRounding, p.Rounding),
            (ImGuiStyleVar.FrameRounding, p.Rounding), (ImGuiStyleVar.PopupRounding, p.Rounding),
            (ImGuiStyleVar.ScrollbarRounding, p.Rounding), (ImGuiStyleVar.GrabRounding, p.Rounding),
            (ImGuiStyleVar.TabRounding, p.Rounding), (ImGuiStyleVar.WindowBorderSize, 1), (ImGuiStyleVar.ChildBorderSize, 0),
            (ImGuiStyleVar.FrameBorderSize, 0), (ImGuiStyleVar.PopupBorderSize, 1), (ImGuiStyleVar.ScrollbarSize, 10),
        ];
        foreach (var (slot, value) in sizes)
            ImGui.PushStyleVar(slot, value);
        var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding, new Vector2(7, 3) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemSpacing, new Vector2(6, 4) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.ItemInnerSpacing, new Vector2(5, 4) * scale);
        ImGui.PushStyleVar(ImGuiStyleVar.CellPadding, new Vector2(8, 3) * scale);
        return full ??= new Scope(colors.Length, sizes.Length + 4);
    }

    private static Scope? full;

    private static Palette FromStyle()
    {
        static Vector4 Slot(ImGuiCol slot) => ImGui.GetStyle().Colors[(int)slot];
        var window = Slot(ImGuiCol.WindowBg);
        var text = Slot(ImGuiCol.Text);
        var disabled = Slot(ImGuiCol.TextDisabled);
        var accent = Slot(ImGuiCol.CheckMark);
        var luminance = 0.2126f * accent.X + 0.7152f * accent.Y + 0.0722f * accent.Z;
        return new(Darker(window), Slot(ImGuiCol.TitleBg), window, Vector4.Lerp(window, Slot(ImGuiCol.FrameBg), 0.4f) with { W = 1 },
            Slot(ImGuiCol.FrameBg), Slot(ImGuiCol.FrameBgHovered), Slot(ImGuiCol.Separator), Slot(ImGuiCol.Border),
            text, Vector4.Lerp(text, disabled, 0.3f), Vector4.Lerp(text, disabled, 0.6f), disabled, accent,
            luminance > 0.45f ? new Vector4(0, 0, 0, 1) : Vector4.One,
            Hex(0x4ADE80), Hex(0xE6B326), Hex(0xF04545), ImGui.GetStyle().FrameRounding);
    }

    private static Vector4 Darker(Vector4 color) => new(color.X * 0.7f, color.Y * 0.7f, color.Z * 0.7f, 1);

    private static Vector4 Hex(uint rgb) => new(((rgb >> 16) & 0xFF) / 255f, ((rgb >> 8) & 0xFF) / 255f, (rgb & 0xFF) / 255f, 1f);

    private sealed class Scope(int colors, int vars) : IDisposable
    {
        internal static readonly Scope Empty = new(0, 0);

        public void Dispose()
        {
            if (vars > 0) ImGui.PopStyleVar(vars);
            if (colors > 0) ImGui.PopStyleColor(colors);
        }
    }
}
