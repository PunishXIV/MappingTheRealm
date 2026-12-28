using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using MappingTheRealm.Navigation.TravelUI;
using static MappingTheRealm.Navigation.TravelUI.UiWidgets;
using static MappingTheRealm.Navigation.L;

namespace MappingTheRealm.Navigation;

internal sealed class SetupWindow : Window
{
    private readonly MappingPluginConfiguration config;
    private readonly ZonePage zones;
    private readonly (string Section, string Title, string Article, Action Controls)[] pages;
    private int step;
    private IDisposable? theme;

    internal SetupWindow(MappingPluginConfiguration config, WorldTravelUI travel, PreferencesPanel preferences, Action overlays, ZonePage zones)
        : base($"MappingTheRealm — {T("Setup")}###MTRSetup", ImGuiWindowFlags.NoCollapse)
    {
        this.config = config;
        this.zones = zones;
        Size = new Vector2(740, 570);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new(530, 340), MaximumSize = new(float.MaxValue) };
        var nav = new NavigationSettingsPanel(NavigationPreferences.Current);
        pages =
        [
            ("Setup", "Language", "Setup.Welcome", preferences.DrawLanguage),
            ("Travel", "Movement", "Setup.TransportModes", () => travel.TravelMovement(setup: true)),
            ("Travel", "Teleports and transport", "Setup.Transfers", () => travel.TravelTransport(setup: true)),
            ("Travel", "Cost", "Setup.Fares", () => travel.TravelCost(setup: true)),
            ("Travel", "Profile", "Setup.Profiles", () => travel.TravelProfiles(showHint: false)),
            ("Navigation", "Mesh folder", "Setup.Storage", preferences.DrawFolder),
            ("Navigation", "Zone data", "Setup.Generation", () => nav.Generation(Svc.ClientState.TerritoryType)),
            ("Navigation", "Jumps and drops", "Setup.Jumps", nav.Jumps),
            ("Navigation", "Setup.Workers", "Setup.Resources", nav.Workers),
            ("Navigation", "Flight", "Setup.Flight", nav.Flight),
            ("Navigation", "Movement", "Setup.Style", () =>
            {
                NavigationSettingsPanel.DrawStyleCombo(NavigationPreferences.Current);
                nav.Movement();
            }),
            ("Navigation", "Stop when stuck", "Setup.Recovery", nav.Recovery),
            ("Display", "Status display", "Setup.Status", WorldTravelUI.StatusDisplay),
            ("Display", "Game map", "Setup.Map", nav.GameMap),
            ("Display", "In world", "Setup.World", nav.InWorld),
            ("Display", "Diagnostic overlays", "Setup.Overlays", overlays),
            ("Navigation", "Build zones in advance", "Setup.Prebuild", zones.DrawSetupGeneration),
        ];
        if (config.SetupPending) Open();
    }

    internal void Open()
    {
        if (IsOpen) { BringToFront(); return; }
        step = config.SetupPending ? Math.Clamp(config.SetupStep, 0, pages.Length - 1) : 0;
        IsOpen = true;
    }

    private void GoTo(int next, bool save = false)
    {
        IsOpen = next < pages.Length;
        step = IsOpen ? next : 0;
        if (!config.SetupPending && !save) return;
        config.SetupStep = step;
        config.SetupPending = IsOpen;
        Svc.PluginInterface.SavePluginConfig(config);
    }

    public override void PreDraw()
    {
        theme = WorldTravelTheme.Push();
        var viewport = ImGui.GetMainViewport();
        ImGui.SetNextWindowPos(viewport.WorkPos + viewport.WorkSize / 2, ImGuiCond.FirstUseEver, new Vector2(0.5f));
    }

    public override void PostDraw() => theme?.Dispose();

    public override void Draw()
    {
        WorldTravelTheme.DrawWindowBackground();
        using var font = UiFonts.PushText();
        var page = pages[step];
        ImGui.TextColored(WorldTravelTheme.Accent, $"{T(page.Section)}    /    {T(page.Title)}");
        var counter = $"{T("Step")} {step + 1} / {pages.Length}";
        ImGui.SameLine(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - ImGui.CalcTextSize(counter).X);
        ImGui.TextUnformatted(counter);
        using (ImRaii.PushColor(ImGuiCol.PlotHistogram, WorldTravelTheme.Accent))
            ImGui.ProgressBar((step + 1f) / pages.Length, new Vector2(-1, Px(4)), "");

        var gap = ImGui.GetStyle().ItemSpacing;
        var height = ImGui.GetFrameHeight() + Px(8);
        using (var body = ImRaii.Child(page.Article, new Vector2(0, -height - gap.Y * 2), false, ImGuiWindowFlags.AlwaysUseWindowPadding))
        {
            if (body)
            {
                ImGui.TextWrapped(T(page.Article));
                ImGui.Spacing();
                if (page.Title == "Profile") page.Controls();
                else using (BeginCard(T(page.Title))) page.Controls();
            }
        }

        var last = step == pages.Length - 1;
        var next = T(last ? "Finish setup" : "Next");
        var previous = T("Previous");
        var width = Math.Max(Px(112), Math.Max(ImGui.CalcTextSize(next).X, ImGui.CalcTextSize(previous).X) + Px(28));
        var right = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - 2 * width - gap.X;
        if (last)
            ImGui.SetCursorPosX(right);
        else
        {
            if (Button(T("Setup.Skip"), ButtonKind.Quiet, 0, height)) GoTo(pages.Length);
            ImGui.SameLine(right);
        }
        using (ImRaii.Disabled(step == 0))
            if (Button(previous, ButtonKind.Normal, width, height)) GoTo(step - 1);
        ImGui.SameLine();
        if (Button(next, ButtonKind.Primary, width, height)) GoTo(step + 1, last && zones.QueueSetupGeneration());
    }
}
