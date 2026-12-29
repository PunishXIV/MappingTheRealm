using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using System;

namespace MappingTheRealm.Navigation;

internal readonly struct NavigationSettingsPanel(NavigationPreferences prefs)
{
    internal static void Draw(NavigationPreferences settings, uint territory, PreferencesPanel preferences)
    {
        var panel = new NavigationSettingsPanel(settings);
        using (var column = TravelUI.UiWidgets.Column("##navLeft", 0, 2))
            if (column)
            {
                using (TravelUI.UiWidgets.BeginCard(L.T("Zone data")))
                {
                    panel.Generation(territory);
                    panel.Jumps();
                    panel.Workers();
                }
                using (TravelUI.UiWidgets.BeginCard(L.T("Mesh folder")))
                    preferences.DrawFolder();
            }
        using (var column = TravelUI.UiWidgets.Column("##navRight", 1, 2))
            if (column)
            {
                using (var card = TravelUI.UiWidgets.BeginCard(L.T("Movement")))
                {
                    var back = card.HeaderControl(StyleComboWidth(), ImGui.GetFrameHeight() / Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale);
                    DrawStyleCombo(settings);
                    ImGui.SetCursorScreenPos(back);
                    panel.Movement();
                    panel.Recovery();
                    TravelUI.UiWidgets.Note("Balanced and Gentle round ground and flight turns where there is room, ease ground arrivals and slow camera turns when alignment is on. Jump approaches and precise arrivals stay unchanged.");
                }
                using (TravelUI.UiWidgets.BeginCard(L.T("Flight")))
                    panel.Flight();
            }
    }

    internal static float StyleComboWidth()
    {
        var widest = 0f;
        foreach (var style in Styles) widest = MathF.Max(widest, ImGui.CalcTextSize(style).X);
        return widest + ImGui.GetStyle().FramePadding.X * 2 + ImGui.GetFrameHeight();
    }

    internal static void DrawStyleCombo(NavigationPreferences prefs)
    {
        ImGui.SetNextItemWidth(StyleComboWidth());
        using (var style = ImRaii.Combo("##style", Styles[prefs.Movement.Style]))
            if (style)
                for (int i = 0; i < Styles.Length; i++)
                    if (ImGui.Selectable(Styles[i], prefs.Movement.Style == i))
                    {
                        prefs.Movement.Style = i;
                        prefs.NotifyModified();
                    }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip("Movement style. Balanced and Gentle round turns where there is room and ease arrivals.");
    }

    internal static void DrawQuick(NavigationPreferences prefs, uint territory)
    {
        var panel = new NavigationSettingsPanel(prefs);
        panel.ZoneLoading();
        var enabled = prefs.GroundMeshWanted(territory);
        if (TravelUI.UiWidgets.SwitchRow(L.T("Ground mesh in this zone"), ref enabled, "Without it, this zone has no walking routes."))
            prefs.SetGroundMesh(territory, enabled);
        panel.Row(L.T("Align camera to movement"), ref prefs.Movement.AlignCamera);
        panel.Row(L.T("Cancel on manual movement"), ref prefs.Movement.CancelOnInput, "Cancel the current path when you move the character yourself.");
        panel.Row(L.T("Stop when stuck"), ref prefs.Movement.StopOnStall);
        panel.Row(L.T("Jumps and drops"), ref prefs.Ground.AllowJumps, "Off builds walking geometry only.", "Experimental");
        panel.Row(L.T("Automatic drop limit"), ref prefs.Ground.AutomaticDropLimit, "No depth cap outside combat. Combat limits drops to 9 m. Off sets a manual cap.");
        var scale = Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;
        if (!prefs.Ground.AutomaticDropLimit)
        {
            var start = ImGui.GetCursorScreenPos();
            TravelUI.UiWidgets.SettingRow(L.T("Max drop depth"), 160 * scale, ImGui.GetFrameHeight());
            ImGui.SetNextItemWidth(160 * scale);
            panel.Number("##maxDrop", ref prefs.Ground.MaxDrop, 1f, 30f, "%.1f m");
            TravelUI.UiWidgets.EndSettingRow(start);
        }
        panel.Speed();
    }

    private void Row(string label, ref bool value, string? hint = null, string? chip = null)
    {
        if (TravelUI.UiWidgets.SwitchRow(label, ref value, hint, chip))
            prefs.NotifyModified();
    }

    private static readonly string[] Styles = ["Direct", "Balanced", "Gentle"];

    private void ZoneLoading()
    {
        Row(L.T("Automatically load cached zone data"), ref prefs.AutoLoad, "Load saved navigation data when changing zones. Turn off to load manually with /mtr reload.");
        using (ImRaii.Disabled(!prefs.AutoLoad))
            Row(L.T("Automatically build missing zone data"), ref prefs.AutoBuild, "Build missing or outdated data on zone entry. When off, use /mtr reload to build it manually.");
    }

    internal void Generation(uint territory)
    {
        ZoneLoading();
        Row(L.T("Automatically build fishing spots"), ref prefs.Ground.AutoBuildFishing, L.T("Generate fishing stands after ground builds. Off saves time and disk space. You can build them later in Zone management."));
        if (territory == 0 || !Svc.ClientState.IsLoggedIn)
        {
            TravelUI.UiWidgets.Note(L.T("Setup.NoZone"));
            return;
        }
        var enabled = prefs.GroundMeshWanted(territory);
        if (TravelUI.UiWidgets.SwitchRow(L.T("Ground mesh in this zone"), ref enabled,
                "Walking routes use the ground mesh. Off, this zone has none."))
            prefs.SetGroundMesh(territory, enabled);
    }

    internal void Jumps()
    {
        Row(L.T("Jumps and drops"), ref prefs.Ground.AllowJumps,
            "Off builds walking geometry only. Jump routes, drops, jump recovery and /mtr jumpto are then unavailable.", "Experimental");
        Row(L.T("Automatic drop limit"), ref prefs.Ground.AutomaticDropLimit,
            "Verified drops have no depth cap outside combat and may leave you at 1 HP. Combat limits drops to 9 m. Off sets a manual cap.");
        if (!prefs.Ground.AutomaticDropLimit)
            Slider("Max drop depth", ref prefs.Ground.MaxDrop, 1f, 30f, "%.1f m");
        if (Svc.ClientState.IsLoggedIn)
            TravelUI.UiWidgets.ValueRow("Current drop limit", Terrain.GroundMovement.Live.DropLimitText);
    }

    private void Speed()
    {
        var ground = prefs.Ground;
        var start = TravelUI.UiWidgets.ControlRow(L.T("Build speed"),
            "Quiet uses one core per build at the lowest priority. Builds take much longer, especially in large zones. " +
            "Balanced uses half the logical processors, and a quarter for jumps. Fast uses all but one. Custom uses your number for everything. " +
            "Ground and flight builds can overlap, each with its own cores. Applies to the next build.");
        using (var combo = ImRaii.Combo("##buildSpeed", L.T(ground.Speed.ToString())))
            if (combo)
                foreach (var speed in Enum.GetValues<BuildSpeed>())
                    if (ImGui.Selectable(L.T(speed.ToString()), ground.Speed == speed) && ground.Speed != speed)
                    {
                        ground.SetSpeed(speed);
                        prefs.NotifyModified();
                    }
        TravelUI.UiWidgets.EndSettingRow(start);
        if (ground.Speed == BuildSpeed.Custom)
            IntSlider(L.T("Used CPU Core Amount"), ref ground.BuildThreads, 1, Environment.ProcessorCount, "%d");
    }

    internal void Workers()
    {
        Speed();
        if (prefs.Ground.Speed != BuildSpeed.Quiet)
            Row(L.T("Lowest thread priority"), ref prefs.Ground.LowestPriority, "Run ground and flight builds at the lowest thread priority.");
        if (Svc.PluginInterface.IsDev)
            Row(L.T("Release memory after builds"), ref prefs.Ground.ReleaseMemoryAfterBuild,
                "For development. A blocking, compacting full GC of the Dalamud heap after each zone build and prebuild; the game pauses briefly. " +
                "Without it .NET keeps the freed memory committed.", "Dev");
    }

    internal void Display(System.Action overlays)
    {
        using (var column = TravelUI.UiWidgets.Column("##displayLeft", 0, 2))
            if (column)
            {
                using (TravelUI.UiWidgets.BeginCard(L.T("Game map")))
                    GameMap();
                using (TravelUI.UiWidgets.BeginCard(L.T("In world")))
                    InWorld();
            }
        using (var column = TravelUI.UiWidgets.Column("##displayRight", 1, 2))
            if (column)
            {
                using (TravelUI.UiWidgets.BeginCard(L.T("Diagnostic overlays"), "this session"))
                    overlays();
            }
    }

    internal void GameMap()
    {
        Row(L.T("Active route"), ref prefs.Display.ShowLiveRoute);
        Row(L.T("Route preview"), ref prefs.Display.ShowPreviewRoute);
        Row(L.T("Fishing spots"), ref prefs.Display.ShowFishingOnGameMap);
        Row(L.T("Undiscovered regions"), ref prefs.Display.ShowExploration);
        Row(L.T("Ground reachability"), ref prefs.Display.ShowReachable,
            "Green = walking, orange = transfer, red = disconnected on ground, cyan = dive area. Hold Shift over a floor to check a route.");
    }

    internal void InWorld()
    {
        Row(L.T("Active waypoints"), ref prefs.Display.ShowWaypoints);
        Row(L.T("Sparkle route trail"), ref prefs.Display.SparkleRoute, "Draw routes in the world as drifting sparkles instead of a line with arrows.");
        using (ImRaii.Disabled(!prefs.Display.SparkleRoute))
            Slider(L.T("Sparkle intensity"), ref prefs.Display.SparkleIntensity, 0.25f, 4f, "%.2fx", "How densely sparkles fill the route.");
        Row(L.T("Fishing stands"), ref prefs.Display.ShowFishingInWorld);
        Row(L.T("Game collision"), ref prefs.Display.ShowCollision, "Always draw the game's collision.");
    }

    internal void Movement()
    {
        Row(L.T("Align camera to movement"), ref prefs.Movement.AlignCamera);
        using (ImRaii.Disabled(!prefs.Movement.AlignCamera))
            Slider("Camera height", ref prefs.Movement.CameraPitch, -75, 75, "%.0f°");
    }

    internal void Recovery()
    {
        Row(L.T("Cancel on manual movement"), ref prefs.Movement.CancelOnInput, "Cancel the current path when you move the character yourself.");
        Row(L.T("Stop when stuck"), ref prefs.Movement.StopOnStall);
        if (prefs.Movement.StopOnStall)
        {
            Slider("Stuck tolerance", ref prefs.Movement.MinimumSpeed, 0.05f, 3f, "%.2f y/s",
                "The distance per second below which you count as stuck.");
            IntSlider("Stuck timeout", ref prefs.Movement.StallTimeoutMs, 100, 10_000, "%d ms",
                "How long you can stay under the stuck tolerance before pathing stops.");
            Row(L.T("Reroute when stuck"), ref prefs.Movement.RetryOnStall, "Find a new path after being stuck.");
        }
    }

    internal void Flight()
    {
        Slider("Randomness", ref prefs.Flight.Randomness, 0f, 1.0f, "%.2f");
    }

    private void Slider(string label, ref float value, float min, float max, string format, string? hint = null)
    {
        var start = TravelUI.UiWidgets.ControlRow(label, hint);
        ImGui.PushID(label);
        if (ImGui.SliderFloat("##value", ref value, min, max, format))
            prefs.NotifyModified();
        ImGui.PopID();
        TravelUI.UiWidgets.EndSettingRow(start);
    }

    private void IntSlider(string label, ref int value, int min, int max, string format, string? hint = null)
    {
        var start = TravelUI.UiWidgets.ControlRow(label, hint);
        ImGui.PushID(label);
        if (ImGui.SliderInt("##value", ref value, min, max, format))
            prefs.NotifyModified();
        ImGui.PopID();
        TravelUI.UiWidgets.EndSettingRow(start);
    }

    private void Number(string label, ref float value, float min, float max, string? format = null)
    {
        if (format == null ? ImGui.SliderFloat(label, ref value, min, max) : ImGui.SliderFloat(label, ref value, min, max, format))
            prefs.NotifyModified();
    }
}
