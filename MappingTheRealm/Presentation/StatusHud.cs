using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using MappingTheRealm.Navigation.TravelUI;
using static MappingTheRealm.Navigation.TravelUI.UiWidgets;
using static MappingTheRealm.Navigation.TravelUI.WorldTravelTheme;

namespace MappingTheRealm.Navigation;

internal sealed partial class StatusHud : Window
{
    private readonly NavigationActivity activity;
    private readonly UiLayout layout;
    private readonly Action stop, openMain, save;
    private IDisposable? theme;
    private bool dragged;
    private static bool Detailed => NavigationPreferences.Current.Display.DetailedStatusHud;
    private BuildRow? CurrentBuild => flight.Running && (!ground.Running || flight.Work >= ground.Work)
        ? flight : ground.Running ? ground : queue.Running ? queue : null;

    internal StatusHud(NavigationSession session, NavigationActivity activity, UiLayout layout, Action stop, Action openMain, Action<bool> openZones, Action save)
        : base("MappingTheRealm status###MappingTheRealmStatusHud",
            ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.NoScrollWithMouse |
            ImGuiWindowFlags.NoBackground | ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize |
            ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav)
    {
        this.session = session;
        this.openZones = openZones;
        this.activity = activity;
        this.layout = layout;
        this.stop = stop;
        this.openMain = openMain;
        this.save = save;
        RespectCloseHotkey = false;
        IsOpen = true;
    }

    public override bool DrawConditions()
    {
        if (NavigationPreferences.Current.Display.UseDtrBar && Svc.ClientState.IsLoggedIn)
        {
            UpdateDtr();
            return false;
        }
        RemoveDtr();
        if (!Svc.ClientState.IsLoggedIn) return false;
        UpdateBuilds();
        return activity.Running || activity.ShowingOutcome ||
            (Detailed ? flight.Visible || ground.Visible || queue.Visible : CurrentBuild != null);
    }

    public override void PreDraw()
    {
        theme = WorldTravelTheme.Push();
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(new Vector2(viewport.WorkPos.X + viewport.WorkSize.X / 2, viewport.WorkPos.Y + viewport.WorkSize.Y - Px(90)),
            ImGuiCond.FirstUseEver, new Vector2(0.5f, 1));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(Px(4)));
    }

    public override void PostDraw()
    {
        ImGui.PopStyleVar();
        theme?.Dispose();
        theme = null;
    }

    public override void Draw()
    {
        using var font = UiFonts.PushText();
        var viewport = ImGui.GetMainViewport();
        var pos = ImGui.GetWindowPos();
        var clamped = Vector2.Clamp(pos, viewport.WorkPos, viewport.WorkPos + Vector2.Max(Vector2.Zero, viewport.WorkSize - ImGui.GetWindowSize()));
        if (pos != clamped) ImGui.SetWindowPos(clamped);

        var build = Detailed ? null : CurrentBuild;
        if (activity.Running)
        {
            var title = build is { Phase: not "Queued" } ? build.SimpleTitle : null;
            if (layout.HudCollapsed) DrawBubble(title ?? L.Message(activity.Title));
            else DrawBar(title);
        }
        else if (build != null && activity.Outcome != NavigationActivity.Result.Failed)
            DrawBuild(build, "##build");
        else if (activity.ShowingOutcome) DrawBar();
        if (!Detailed) return;
        if (flight.Visible) DrawBuild(flight, "##flight");
        if (ground.Visible) DrawBuild(ground, "##ground");
        if (queue.Visible) DrawBuild(queue, "##queue");
    }

    private bool DragButton(string id, Vector2 size)
    {
        ImGui.InvisibleButton(id, size);
        if (ImGui.IsItemActive() && ImGui.IsMouseDragging(ImGuiMouseButton.Left, 2))
        {
            dragged = true;
            ImGui.SetWindowPos(ImGui.GetWindowPos() + ImGui.GetIO().MouseDelta);
        }
        var clicked = ImGui.IsItemDeactivated() && !dragged && ImGui.IsItemHovered();
        if (ImGui.IsItemDeactivated()) dragged = false;
        return clicked;
    }

    private void DrawBubble(string title)
    {
        var side = Px(34);
        var start = ImGui.GetCursorScreenPos();
        var clicked = DragButton("##bubble", new Vector2(side));
        var draw = ImGui.GetWindowDrawList();
        draw.AddRectFilled(start, start + new Vector2(side), U32(Bar), Rounding);
        draw.AddRect(start, start + new Vector2(side), U32(Line2), Rounding);
        Spinner(start + new Vector2(side / 2), Px(8), Px(2));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.F($"{title}\nClick to expand. Right-click opens MappingTheRealm."));
        if (clicked) SetCollapsed(false);
        if (ImGui.IsItemClicked(ImGuiMouseButton.Right)) openMain();
    }

    internal static Vector4 Mark(NavigationActivity.Result outcome) => outcome switch
    {
        NavigationActivity.Result.Arrived => Success,
        NavigationActivity.Result.Failed => Danger,
        _ => Warning,
    };

    internal static FontAwesomeIcon Icon(NavigationActivity.Result outcome) => outcome switch
    {
        NavigationActivity.Result.Arrived => FontAwesomeIcon.Check,
        NavigationActivity.Result.Failed => FontAwesomeIcon.Exclamation,
        _ => FontAwesomeIcon.Stop,
    };

    private void DrawBar(string? simpleTitle = null)
    {
        var running = activity.Running;
        var failed = activity.Outcome == NavigationActivity.Result.Failed;
        var height = Px(34);
        var width = Px(400);
        var start = ImGui.GetCursorScreenPos();
        var end = start + new Vector2(width, height);
        var draw = ImGui.GetWindowDrawList();
        var mark = running ? Accent : Mark(activity.Outcome);
        draw.AddRectFilled(start, end, U32(Pane), height / 2);
        draw.AddRect(start, end, U32(Line2), height / 2);
        var fraction = simpleTitle != null ? 0 : running ? activity.Progress : 1;
        var stripStart = start.X + height / 2;
        var stripWidth = width - height;
        if (fraction > 0)
            draw.AddRectFilled(new Vector2(stripStart, end.Y - Px(3)), new Vector2(stripStart + stripWidth * fraction, end.Y - Px(1)), U32(mark), Px(1));

        var icon = start + new Vector2(height / 2);
        if (running) Spinner(icon + new Vector2(Px(2), 0), Px(8), Px(2));
        else
        {
            draw.AddCircleFilled(icon, Px(9), U32(mark with { W = 0.18f }), 24);
            Glyph(icon, Icon(activity.Outcome), mark, Px(10));
        }

        var buttonHeight = Px(24);
        var buttons = running ? Px(56 + 4 + 24) : failed ? Px(52 + 4 + 66) : Px(66);
        var slot = simpleTitle == null ? Px(80) : 0;
        var info = simpleTitle != null ? string.Empty : running
            ? activity.Count > 0 ? $"{activity.Step + 1}/{activity.Count} · {Clock(activity.Elapsed)}" : Clock(activity.Elapsed)
            : failed ? Clock(activity.Duration) : $"{Math.Max(0, activity.OutcomeSecondsLeft)} s";
        var lineHeight = ImGui.GetTextLineHeight();
        var textY = start.Y + (height - lineHeight) / 2;
        var textX = start.X + height + Px(2);
        var slotX = end.X - Px(6) - buttons - Px(6) - slot;
        draw.PushClipRect(new Vector2(textX, start.Y), new Vector2(slotX - Px(6), end.Y), true);
        Bold(draw, new Vector2(textX, textY), Text, simpleTitle ?? L.Message(running ? activity.Title : activity.OutcomeTitle));
        draw.PopClipRect();
        draw.AddText(new Vector2(slotX + slot - ImGui.CalcTextSize(info).X, textY), U32(Text3), info);

        ImGui.Dummy(new Vector2(width - buttons - Px(4), height));
        if (ImGui.IsItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Right)) openMain();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(running ? L.F($"{L.Message(activity.Title)}\nRight-click opens MappingTheRealm.")
                : L.F($"{L.Message(activity.OutcomeTitle)}\n{L.Message(activity.OutcomeDetail)}\nRight-click opens MappingTheRealm."));

        ImGui.SetCursorScreenPos(new Vector2(end.X - buttons - Px(6), start.Y + (height - buttonHeight) / 2));
        if (running)
        {
            if (Button(L.T("Stop") + "##hud", ButtonKind.Danger, Px(56), buttonHeight)) stop();
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Stop travel, local movement, guidance and route previews.  /mtr stop"));
            ImGui.SameLine(0, Px(4));
            if (IconButton("##collapse", FontAwesomeIcon.ChevronDown, L.T("Shrink to a square"), size: 24)) SetCollapsed(true);
        }
        else
        {
            if (failed)
            {
                if (Button(L.T("Open") + "##hud", ButtonKind.Normal, Px(52), buttonHeight)) openMain();
                ImGui.SameLine(0, Px(4));
            }
            if (Button(L.T("Dismiss") + "##hud", ButtonKind.Quiet, Px(66), buttonHeight)) activity.Dismiss();
        }
    }

    private void SetCollapsed(bool collapsed)
    {
        layout.HudCollapsed = collapsed;
        save();
    }
}
