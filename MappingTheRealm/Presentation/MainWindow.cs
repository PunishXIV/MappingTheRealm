using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Interface;
using Dalamud.Interface.Textures;
using MappingTheRealm.Navigation.Movement;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using MappingTheRealm.Navigation.TravelUI;
using static MappingTheRealm.Navigation.TravelUI.UiWidgets;
using static MappingTheRealm.Navigation.TravelUI.WorldTravelTheme;

namespace MappingTheRealm.Navigation;

public class MainWindow : Window, IDisposable
{
	private const string StopHint = "Stop travel, local movement, guidance and route previews.  /mtr stop";
	private readonly NavigationSession session;
	private readonly NavigationActivity activity;
	private readonly WorldDiagnostics diagnostics;
	private readonly ReplayPlayer replay;
	private readonly PerformancePage performance;
	private readonly FailurePanel failures;
	private readonly DiagnosticExport export;
	private readonly ZonePage zones;
	private readonly WorldTravelUI _travelUi;
	private readonly NavCategory[] categories;
	private readonly string[] categoryNames;
	private static readonly string Version = typeof(MainWindow).Assembly.GetName().Version?.ToString() ?? string.Empty;
	private readonly Dictionary<string, NavItem> pages = [];
	private readonly NavItem overview, groundPage, zonePage;
	private readonly UiLayout layout;
	private NavItem active;
	private readonly ISharedImmediateTexture?[] _logos = new ISharedImmediateTexture?[Enum.GetValues<UiThemeKind>().Length];
	internal SetupWindow Setup { get; }
	private bool _logoLoadAttempted;
	private Vector2 childPadding;
	private IDisposable? theme;
	private Vector4 dalamudAccent, dalamudTitle;

	internal MainWindow(NavigationSession session, WorldTravelUI travelUi, FishingMapWindow fishingMap, MapTools tools, NavigationActivity activity, PreferencesPanel preferences)
		: base("MappingTheRealm###World Travel", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
	{
		this.session = session;
		export = new(session, preferences.Dialogs);
		this.activity = activity;
		_travelUi = travelUi;
		diagnostics = new(session, travelUi);
		replay = new(session, preferences.Dialogs, diagnostics.Overlay);
		performance = new(session, diagnostics);
		try
		{
			var quick = () =>
			{
				NavigationSettingsPanel.DrawStyleCombo(NavigationPreferences.Current);
				NavigationSettingsPanel.DrawQuick(NavigationPreferences.Current, Svc.ClientState.TerritoryType);
			};
			overview = new NavItem("Overview", FontAwesomeIcon.MapMarkedAlt, DrawOverview);
			groundPage = new("Ground inspector", FontAwesomeIcon.LayerGroup, diagnostics.DrawGround);
			var flightPage = new NavItem("Flight inspector", FontAwesomeIcon.Plane, diagnostics.DrawFlight);
			zones = new(session, () => Open(groundPage), () => Open(flightPage), fishingMap);
			zonePage = new("Zone management", FontAwesomeIcon.Database, zones.Draw);
			Setup = new(session.Travel.Shared, travelUi, preferences, diagnostics.DrawOverlays, zones);
			preferences.PickAndGo = diagnostics.PickAndGo;
			preferences.ShowPage = id =>
			{
				if (id == null) IsOpen = !IsOpen;
				else if (pages.TryGetValue(id, out var page)) { Open(page); IsOpen = true; }
			};
			var currents = new NavItem("Aether currents", FontAwesomeIcon.Wind, new DiscoveryPage(session.Travel, DiscoveryKind.AetherCurrent).Draw);
			var unlocks = new NavItem("Unlocks", FontAwesomeIcon.Key, new UnlockPage(session).Draw);
			failures = new(session, () => Open(currents), () => Open(unlocks), export);
			categories =
			[
				new("Travel",
				[
					overview,
					new("Exploration", FontAwesomeIcon.Map, new ExplorationPage(session).Draw),
					unlocks,
					new("Transport network", FontAwesomeIcon.ProjectDiagram, new NetworkPage(session).Draw),
					new("Fishing", FontAwesomeIcon.Fish, new FishingPage(session).Draw),
					currents,
					new("Sightseeing", FontAwesomeIcon.Binoculars, new DiscoveryPage(session.Travel, DiscoveryKind.Sightseeing).Draw),
					new("Address book", FontAwesomeIcon.AddressBook, () => travelUi.DrawAddresses(preferences.DrawBinding)) { Hidden = !session.Travel.Shared.ShowWorldAndHousingUI },
					new("World Visit", FontAwesomeIcon.Globe, travelUi.DrawWorldVisit) { Hidden = !session.Travel.Shared.ShowWorldAndHousingUI },
				]),
				new("Navigation",
				[
					new("Route planner", FontAwesomeIcon.Crosshairs, diagnostics.DrawPlanner, quick, "Movement"),
					zonePage,
					new("Reachability", FontAwesomeIcon.ProjectDiagram, travelUi.DrawReachability),
				]),
				new("Settings",
				[
					new("Shortcuts", FontAwesomeIcon.Keyboard, preferences.DrawShortcuts),
					new("General", FontAwesomeIcon.Map, () => travelUi.DrawSettings(preferences, Setup)),
					new("Navigation", FontAwesomeIcon.Route, () => NavigationSettingsPanel.Draw(NavigationPreferences.Current, Svc.ClientState.TerritoryType, preferences)),
					new("Display", FontAwesomeIcon.Eye, diagnostics.DrawDisplay),
					new("Theme", FontAwesomeIcon.Palette, new ThemePage(session.Travel.Shared.Layout, SaveLayout).Draw),
					new("Tools", FontAwesomeIcon.Map, tools.Options),
				]),
				new("Developer",
				[
					new("Runtime diagnostics", FontAwesomeIcon.TachometerAlt, new RuntimeDiagnostics(session).Draw),
					new("Replay Player", FontAwesomeIcon.Play, replay.Draw),
					new("Performance", FontAwesomeIcon.Stopwatch, performance.Draw),
					groundPage,
					flightPage,
					new("Walkable grid", FontAwesomeIcon.Th, diagnostics.DrawWalkableGrid),
					new("Collision inspector", FontAwesomeIcon.Cube, diagnostics.DrawCollision),
					new("Layout inspector", FontAwesomeIcon.Sitemap, diagnostics.DrawLayout),
					new("NPC inspector", FontAwesomeIcon.User, new NpcPage(session).Draw),
					new("Travel database", FontAwesomeIcon.Database, DrawDatabase),
					new("Travel diagnostics", FontAwesomeIcon.Bug, DrawTravelDebug),
				]),
			];
			categoryNames = new string[categories.Length];
			for (var i = 0; i < categories.Length; i++)
			{
				categoryNames[i] = categories[i].Name;
				foreach (var item in categories[i].Items)
					pages[item.Id] = item;
			}

			layout = session.Travel.Shared.Layout;
			WorldTravelTheme.Kind = Enum.TryParse<UiThemeKind>(layout.Theme, out var kind) && Enum.IsDefined(kind) ? kind : UiThemeKind.Punish;
			WorldTravelTheme.Custom = layout.CustomTheme ??= WorldTravelTheme.CustomFrom(UiThemeKind.Punish);
			active = pages.TryGetValue(layout.ActivePage, out var last) && !last.Hidden ? last : overview;
			active.Category.Last = active;

			SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(760, 460), MaximumSize = new Vector2(float.MaxValue) };
			Size = new Vector2(1100, 720);
			SizeCondition = ImGuiCond.FirstUseEver;
			RespectCloseHotkey = true;
		}
		catch (Exception error)
		{
			diagnostics.Rollback(error);
			throw;
		}
	}

	public void Dispose()
	{
		performance.Dispose();
		zones.Dispose();
		diagnostics.Dispose();
	}
	internal void OpenZoneManagement(bool queue)
	{
		zones.SelectQueue = queue;
		Open(zonePage);
		IsOpen = true;
		BringToFront();
	}

	internal void OpenFromMenu()
	{
		if (!Svc.ClientState.IsLoggedIn) Open(zonePage);
		IsOpen = true;
	}

	internal bool EditingShortcuts => IsOpen && (active == pages["Settings/Shortcuts"] || active == pages["Travel/Address book"]);
	internal void ClearPlanner() { performance.Cancel(); diagnostics.ClearPlanner(); }
	public void StartFrame() { diagnostics.Begin(); performance.Tick(); }
	public void EndFrame() => diagnostics.Finish(IsOpen && active == groundPage);

	internal void SetGroundPreviewRoute(List<Waypoint> route) => diagnostics.Preview(route);

	internal void SaveLayout()
	{
		if (layout.Version == 0) layout.Version = 1;
		layout.Theme = WorldTravelTheme.Kind.ToString();
		layout.ActivePage = active.Category.Last.Id;
		Svc.PluginInterface.SavePluginConfig(session.Travel.Shared);
	}

	private void Open(NavItem page)
	{
		if (page == active) return;
		active = page;
		if (page.Hidden) return;
		page.Category.Last = page;
		SaveLayout();
	}

	public override void PreDraw()
	{
		dalamudAccent = ImGui.GetStyle().Colors[(int)ImGuiCol.CheckMark];
		dalamudTitle = ImGui.GetStyle().Colors[(int)ImGuiCol.TitleBgActive];
		WorldTravelTheme.CaptureStyle();
		theme = WorldTravelTheme.Push();
		childPadding = ImGui.GetStyle().WindowPadding;
		ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, Vector2.Zero);
	}

	public override void PostDraw()
	{
		ImGui.PopStyleVar();
		theme?.Dispose();
		theme = null;
	}

	public override void Draw()
	{
		using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, childPadding);
		if (!_logoLoadAttempted)
		{
			_logoLoadAttempted = true;
			try
			{
				var images = Path.Combine(Svc.PluginInterface.AssemblyLocation.Directory!.FullName, "Images");
				_logos[(int)UiThemeKind.Knight] = Svc.Texture.GetFromFile(Path.Combine(images, "icon_knight.png"));
				_logos[(int)UiThemeKind.Punish] = Svc.Texture.GetFromFile(Path.Combine(images, "icon.png"));
				_logos[(int)UiThemeKind.Dalamud] = Svc.Texture.GetFromFile(Path.Combine(images, "icon_dalamud.png"));
				_logos[(int)UiThemeKind.Pride] = _logos[(int)UiThemeKind.Custom] = _logos[(int)UiThemeKind.Dalamud];
			}
			catch (Exception exception)
			{
				Svc.Log.Error(exception, "MappingTheRealm icon could not be loaded");
			}
		}

		using var font = UiFonts.PushText();
		using var spacing = ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, Vector2.Zero);
		DrawWindowBackground();
		NavigationBar();
		var statusHeight = ImGui.GetTextLineHeight() + Px(5);
		var bodyHeight = MathF.Max(Px(100), ImGui.GetContentRegionAvail().Y - statusHeight);
		var inspector = layout.ShowInspector ? active.Inspector : null;
		var inspectorWidth = inspector != null ? Px(layout.InspectorWidth) + Px(5) : 0;
		Content(new Vector2(MathF.Max(Px(200), ImGui.GetContentRegionAvail().X - inspectorWidth), bodyHeight));
		if (inspector != null)
		{
			ImGui.SameLine(0, 0);
			var width = layout.InspectorWidth;
			Splitter("##inspectorSplit", ref width, -1, bodyHeight);
			layout.InspectorWidth = Math.Clamp(width, 200, 460);
			Inspector(inspector, bodyHeight);
		}
		StatusBar(statusHeight);
	}

	private static Vector4 BarBackground => IsPride(ThemePart.Bars) ? Bar with { W = 0.32f } : Bar;

	private void NavigationBar()
	{
		var logo = _logos[(int)WorldTravelTheme.Kind]?.GetWrapOrDefault();
		var slot = logo != null ? Px(104) : 0;
		var start = ImGui.GetCursorScreenPos();
		Header(slot);
		PageStrip(slot);
		Stats(slot);
		if (logo == null) return;

		var end = ImGui.GetCursorScreenPos();
		var height = end.Y - start.Y;
		var side = Px(96);
		var draw = ImGui.GetWindowDrawList();
		draw.AddRectFilled(start, start + new Vector2(slot, height - 1), U32(BarBackground));
		draw.AddLine(start + new Vector2(slot, 0), end + new Vector2(slot, -1), U32(Line));
		ImGui.SetCursorScreenPos(start + new Vector2((slot - side) / 2, (height - side) / 2));
		if (IsPride(ThemePart.Icons))
		{
			PrideFlag(draw, ImGui.GetCursorScreenPos(), new Vector2(side), logo.Handle);
			ImGui.InvisibleButton("##prideLogo", new Vector2(side));
		}
		else
		{
			var tint = WorldTravelTheme.Kind switch { UiThemeKind.Dalamud => dalamudTitle, UiThemeKind.Custom => Tint(0), _ => Vector4.One };
			ImGui.Image(logo.Handle, new Vector2(side), Vector2.Zero, Vector2.One, tint);
		}
		if (ImGui.IsItemClicked()) Open(overview);
		if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
		ImGui.SetCursorScreenPos(end);
	}

	private void Header(float logoWidth)
	{
		var height = logoWidth > 0 ? Px(36) : Px(32);
		var start = ImGui.GetCursorScreenPos();
		var width = ImGui.GetContentRegionAvail().X;
		var draw = ImGui.GetWindowDrawList();
		draw.AddRectFilled(start, start + new Vector2(width, height), U32(BarBackground));
		if (IsPride(ThemePart.Bars))
			RainbowFill(draw, start + new Vector2(logoWidth, height - Px(2)), start + new Vector2(width, height));
		else draw.AddLine(start + new Vector2(0, height - 1), start + new Vector2(width, height - 1), U32(Line));
		var x = start.X + logoWidth + Px(6);
		var mid = start.Y + height / 2;
		ImGui.SetCursorScreenPos(new Vector2(x, mid - Px(11)));
		for (int i = 0; i < categories.Length; i++) categoryNames[i] = L.T(categories[i].Name);
		var selected = Array.IndexOf(categories, active.Category);
		if (Segmented("##categories", categoryNames, ref selected)) Open(categories[selected].Last);
		x += SegmentedWidth(categoryNames) + Px(10);

		var dots = Px(_logos.Length * 14 + (_logos.Length - 1) * 4 + 10);
		ImGui.SetCursorScreenPos(new Vector2(start.X + width - dots, mid - Px(7)));
		Dot(UiThemeKind.Knight, L.T("Knight theme"), KnightAccent);
		ImGui.SameLine(0, Px(4));
		Dot(UiThemeKind.Punish, L.T("Punish theme"), PunishAccent);
		ImGui.SameLine(0, Px(4));
		Dot(UiThemeKind.Dalamud, L.T("Dalamud theme: your Dalamud style and font"), dalamudAccent);
		ImGui.SameLine(0, Px(4));
		Dot(UiThemeKind.Pride, L.T("Pride theme"));
		ImGui.SameLine(0, Px(4));
		Dot(UiThemeKind.Custom, L.T("Custom theme: click again to edit the colors"), WorldTravelTheme.Custom.Accent is { Pride: false, Color: var custom } ? custom : null);

		if (!NavigationPreferences.Current.Display.UseDtrBar && (activity.Running || activity.ShowingOutcome))
			Pill(x, start.X + width - dots - Px(10), mid);
		ImGui.SetCursorScreenPos(start + new Vector2(0, height));
	}

	private void Pill(float left, float right, float mid)
	{
		var running = activity.Running;
		var height = Px(22);
		var draw = ImGui.GetWindowDrawList();
		var text = L.Message(running ? activity.Title : activity.OutcomeTitle);
		var percent = running ? $"{activity.Progress * 100:F0}%" : string.Empty;
		var textWidth = MathF.Min(ImGui.CalcTextSize(text).X, Px(220));
		var dot = ImGui.CalcTextSize(" · ").X;
		var suffix = running ? dot + BoldWidth(percent) : 0;
		var stop = running ? ImGui.CalcTextSize(L.T("Stop")).X + Px(8 + 7 + 5 + 8) : 0;
		var fixedWidth = Px(8 + 12 + 6) + suffix + (running ? Px(6) + stop + Px(2) : Px(10));
		textWidth = MathF.Min(textWidth, right - left - fixedWidth);
		if (textWidth < 0) return;
		var width = fixedWidth + textWidth;
		var start = new Vector2(right - width, mid - height / 2);
		if (start.X < left) return;
		var end = start + new Vector2(width, height);
		draw.AddRectFilled(start, end, U32(Field), height / 2);
		var ring = new Vector2(start.X + Px(8 + 6), mid);
		if (running) Spinner(ring, Px(5), Px(2));
		else Glyph(ring, StatusHud.Icon(activity.Outcome), StatusHud.Mark(activity.Outcome), Px(10));
		var textX = start.X + Px(8 + 12 + 6);
		var textY = mid - ImGui.GetTextLineHeight() / 2;
		draw.PushClipRect(new Vector2(textX, start.Y), new Vector2(textX + textWidth, end.Y), true);
		draw.AddText(new Vector2(textX, textY), U32(Text), text);
		draw.PopClipRect();
		ImGui.SetCursorScreenPos(start);
		ImGui.Dummy(new Vector2(width - stop, height));
		if (ImGui.IsItemHovered())
			ImGui.SetTooltip(running ? L.F($"{L.Message(activity.Title)}\nStep {activity.Step + 1} of {activity.Count} · {Clock(activity.Elapsed)}")
				: $"{L.Message(activity.OutcomeTitle)}\n{L.Message(activity.OutcomeDetail)}");
		if (!running) return;
		draw.AddText(new Vector2(textX + textWidth, textY), U32(Text), " · ");
		Bold(draw, new Vector2(textX + textWidth + dot, textY), Text, percent);
		var button = new Vector2(end.X - Px(2) - stop, start.Y + Px(2));
		ImGui.SetCursorScreenPos(button);
		var size = new Vector2(stop, height - Px(4));
		if (ImGui.InvisibleButton("##pillStop", size)) _travelUi.Stop();
		var hovered = ImGui.IsItemHovered();
		draw.AddRectFilled(button, button + size, U32(Danger with { W = hovered ? 0.26f : 0.16f }), size.Y / 2);
		var square = Px(7);
		var squareMin = new Vector2(button.X + Px(8), button.Y + (size.Y - square) / 2);
		draw.AddRectFilled(squareMin, squareMin + new Vector2(square), U32(Danger), Px(1.5f));
		Bold(draw, new Vector2(squareMin.X + square + Px(5), textY), Danger, L.T("Stop"));
		if (hovered) ImGui.SetTooltip(L.T(StopHint));
	}

	private void PageStrip(float logoWidth)
	{
		var start = ImGui.GetCursorScreenPos();
		var width = ImGui.GetContentRegionAvail().X;
		var row = Px(24);
		var gap = Px(1);
		var tile = Px(18);
		var margin = logoWidth + Px(6);
		var toggle = active.Inspector != null ? Px(30) : 0;
		var items = active.Category.Items;

		var rows = 1;
		var x = margin;
		foreach (var item in items)
		{
			if (item.Hidden) continue;
			var w = ItemWidth(item, tile);
			if (x + w > width - toggle && x > margin) { rows++; x = margin; }
			x += w + gap;
		}
		var rowsHeight = rows * row + (rows - 1) * gap;
		var height = MathF.Max(logoWidth > 0 ? Px(36) : 0, rowsHeight + 2 * Px(2) + 1);
		var top = (height - rowsHeight - 1) / 2;
		var draw = ImGui.GetWindowDrawList();
		draw.AddRectFilled(start, start + new Vector2(width, height), U32(BarBackground));
		draw.AddLine(start + new Vector2(0, height - 1), start + new Vector2(width, height - 1), U32(Line));

		var pos = start + new Vector2(margin, top);
		foreach (var item in items)
		{
			if (item.Hidden) continue;
			var size = new Vector2(ItemWidth(item, tile), row);
			if (pos.X + size.X > start.X + width - toggle && pos.X > start.X + margin)
				pos = new Vector2(start.X + margin, pos.Y + row + gap);
			ImGui.SetCursorScreenPos(pos);
			if (ImGui.InvisibleButton(item.Id, size)) Open(item);
			var selected = item == active;
			var hovered = ImGui.IsItemHovered();
			if (selected) draw.AddRectFilled(pos, pos + size, U32(Field), Rounding);
			else if (hovered) draw.AddRectFilled(pos, pos + size, U32(Pane), Rounding);
			var tint = Tint(item.Tint);
			var tileMin = pos + new Vector2(Px(3), (row - tile) / 2);
			draw.AddRectFilled(tileMin, tileMin + new Vector2(tile), U32(tint with { W = 0.14f }), Px(4));
			Glyph(tileMin + new Vector2(tile / 2), item.IconText, tint, Px(11));
			var label = new Vector2(tileMin.X + tile + Px(5), pos.Y + (row - ImGui.GetTextLineHeight()) / 2);
			if (selected) Bold(draw, label, Text, item.Name);
			else draw.AddText(label, U32(hovered ? Text : Text3), item.Name);
			pos.X += size.X + gap;
		}

		if (active.Inspector != null)
		{
			ImGui.SetCursorScreenPos(start + new Vector2(width - toggle, top));
			if (IconButton("##inspector", FontAwesomeIcon.Columns, L.T("Show or hide the inspector"), layout.ShowInspector, 24))
			{
				layout.ShowInspector = !layout.ShowInspector;
				SaveLayout();
			}
		}
		ImGui.SetCursorScreenPos(start + new Vector2(0, height));
	}

	private static float ItemWidth(NavItem item, float tile) => Px(3) + tile + Px(5) + BoldWidth(item.Name) + Px(8);

	private void DrawOverview()
	{
		var gap = Px(8);
		var width = ImGui.GetContentRegionAvail().X;
		var left = MathF.Max(Px(340), MathF.Floor((width - gap) / 2.2f));
		using (ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(Px(8), 0)))
		{
			using (var column = ImRaii.Child("##overviewLeft", new Vector2(left, 0), false, ImGuiWindowFlags.AlwaysUseWindowPadding))
				if (column) OverviewLeft();
			ImGui.SameLine(0, gap);
			using (var column = ImRaii.Child("##overviewRight", Vector2.Zero, false, ImGuiWindowFlags.AlwaysUseWindowPadding))
				if (column) OverviewRight();
		}
	}

	private void OverviewLeft()
	{
		using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, childPadding);
		var busy = activity.Running || session.Guide.Path.Count > 0;
		using (var card = BeginCard(L.T("Travel to")))
		{
			var back = card.HeaderControl(_travelUi.DestinationKindsWidth);
			_travelUi.DrawDestinationKinds(busy);
			ImGui.SetCursorScreenPos(back);
			_travelUi.DrawDestinationRows(busy);
			var previewWidth = ImGui.CalcTextSize(L.T("Preview route")).X + Px(24);
			var actionWidth = ImGui.GetContentRegionAvail().X - previewWidth - Px(6);
			var buttonHeight = ImGui.GetFrameHeight() + Px(4);
			if (busy)
			{
				if (Button(L.T("Stop navigation"), ButtonKind.Danger, actionWidth, buttonHeight)) _travelUi.Stop();
				if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T(StopHint));
			}
			else
				using (ImRaii.Disabled(!_travelUi.CanStart))
					if (Button(L.T("Start travel"), ButtonKind.Primary, actionWidth, buttonHeight)) _travelUi.StartSelected();
			ImGui.SameLine(0, Px(6));
			using (ImRaii.Disabled(busy || !_travelUi.CanStart || _travelUi.PreviewPending))
				if (Button(L.T("Preview route"), ButtonKind.Normal, previewWidth, buttonHeight)) _travelUi.PreviewSelected();
			if (busy && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled)) ImGui.SetTooltip(L.T("Available when no route is running"));
			_travelUi.DrawTravelNotes();
		}
		var steps = _travelUi.RouteSteps.Count;
		using (BeginCard(L.T("Route"), steps == 0 ? null : steps == 1 ? L.T("1 step") : L.F($"{steps} steps")))
			_travelUi.DrawRoute();
		using (var card = BeginCard(L.T("Movement")))
		{
			var back = card.HeaderControl(NavigationSettingsPanel.StyleComboWidth(), ImGui.GetFrameHeight() / ImGuiHelpersScale);
			NavigationSettingsPanel.DrawStyleCombo(NavigationPreferences.Current);
			ImGui.SetCursorScreenPos(back);
			NavigationSettingsPanel.DrawQuick(NavigationPreferences.Current, Svc.ClientState.TerritoryType);
		}
	}

	private void OverviewRight()
	{
		using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, childPadding);
		using (var card = BeginCard(L.T("Zone data"), zones.OverviewMeta, inline: true))
		{
			var back = card.HeaderControl(ZonePage.ScopeWidth);
			zones.DrawScope();
			ImGui.SetCursorScreenPos(back);
			zones.DrawOverview(() => Open(zonePage));
		}
		export.Draw();
		if (_travelUi.LatestReport is { } report)
			using (BeginCard(L.T("Route activity")))
				_travelUi.DrawRouteActivity(report);
		if (_travelUi.HasComparison)
			using (BeginCard(L.T("Compare profiles")))
				_travelUi.DrawComparison();
	}

	private void Stats(float slot)
	{
		var origin = ImGui.GetCursorScreenPos();
		ImGui.SetCursorScreenPos(origin + new Vector2(slot, 0));
		var height = Px(32);
		var start = ImGui.GetCursorScreenPos();
		var width = ImGui.GetContentRegionAvail().X;
		var draw = ImGui.GetWindowDrawList();
		DrawPanel(draw, start, start + new Vector2(width, height));
		var steps = _travelUi.RouteSteps;
		var stepIndex = _travelUi.RouteStepIndex;
		var index = Math.Clamp(stepIndex, 0, Math.Max(0, steps.Count - 1));
		var seconds = 0f;
		var gil = 0ul;
		uint teleport = 0;
		for (var i = index; i < steps.Count; i++)
		{
			seconds += steps[i].Cost;
			gil += steps[i].GilCost;
			if (teleport == 0 && steps[i].GilCost > 0) teleport = steps[i].ToTerritoryId;
		}
		var cell = width / 4;
		if (stepIndex >= 0 && steps.Count > 0)
			Stat(draw, start, cell, height, 0, 0, FontAwesomeIcon.PaperPlane, $"{L.T("Step")} {index + 1} / {steps.Count}",
				WorldTravelUI.StepViaLabel(steps[index]), null, (float)index / steps.Count);
		else
			Stat(draw, start, cell, height, 0, 0, FontAwesomeIcon.PaperPlane, "Route", steps.Count == 0 ? "None" : string.Format(System.Globalization.CultureInfo.CurrentCulture, L.T("{0} steps"), steps.Count), null, -1);
		Stat(draw, start, cell, height, 1, 3, FontAwesomeIcon.Clock, "Arrival",
			steps.Count == 0 ? "-" : $"~{Clock(TimeSpan.FromSeconds(seconds))}", steps.Count == 0 ? null : string.Format(System.Globalization.CultureInfo.CurrentCulture, L.T("{0} steps"), steps.Count - index), -1);
		var territory = session.Territory;
		var progress = territory.LoadTaskProgress;
		Stat(draw, start, cell, height, 2, 1, FontAwesomeIcon.Database, "Zone data",
			progress >= 0 ? $"{progress * 100:F0}%" : territory.Map != null ? "Ready" : "Not ready", null, progress);
		Stat(draw, start, cell, height, 3, 2, FontAwesomeIcon.Gem, "Teleport", steps.Count == 0 ? "-" : $"{gil:N0} gil",
			teleport == 0 ? null : TravelTerritories.TerritoryName(teleport), -1);
		for (int i = 0; i < 4; ++i)
		{
			ImGui.SetCursorScreenPos(start + new Vector2(i * cell, 0));
			var page = i switch { 1 => pages["Navigation/Route planner"], 2 => zonePage, 3 => pages["Settings/General"], _ => overview };
			if (ImGui.InvisibleButton($"##stat{i}", new Vector2(cell, height))) Open(page);
			if (ImGui.IsItemHovered())
			{
				ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
				draw.AddLine(start + new Vector2(i * cell, height - 1), start + new Vector2((i + 1) * cell, height - 1), U32(Text));
			}
		}
		ImGui.SetCursorScreenPos(origin + new Vector2(0, height));
	}

	private static void Stat(ImDrawListPtr draw, Vector2 origin, float cell, float height, int index, int tintIndex, FontAwesomeIcon icon,
		string label, string value, string? meta, float fraction)
	{
		label = L.T(label);
		if (value is "None" or "Ready" or "Not ready") value = L.T(value);
		var x = origin.X + cell * index;
		if (index > 0) draw.AddLine(new Vector2(x, origin.Y + 1), new Vector2(x, origin.Y + height - 1), U32(Line));
		var tint = Tint(tintIndex);
		var tile = Px(22);
		var tileMin = new Vector2(x + Px(10), origin.Y + (height - tile) / 2);
		draw.AddRectFilled(tileMin, tileMin + new Vector2(tile), U32(tint with { W = 0.14f }), Px(5));
		Glyph(tileMin + new Vector2(tile / 2), icon, tint, Px(12));
		var textX = tileMin.X + tile + Px(8);
		var line = ImGui.GetTextLineHeight();
		var textY = fraction >= 0 ? origin.Y + (height - line - Px(5)) / 2 : origin.Y + (height - line) / 2;
		var clip = x + cell - Px(10);
		draw.PushClipRect(new Vector2(textX, origin.Y), new Vector2(clip, origin.Y + height), true);
		draw.AddText(new Vector2(textX, textY), U32(Text3), label);
		var valueX = textX + ImGui.CalcTextSize(label).X + Px(5);
		Bold(draw, new Vector2(valueX, textY), Text, value);
		if (meta != null)
		{
			var metaX = valueX + BoldWidth(value) + Px(4);
			draw.AddText(new Vector2(metaX, textY), U32(Text4), "·");
			draw.AddText(new Vector2(metaX + ImGui.CalcTextSize("· ").X, textY), U32(Text4), meta);
		}
		draw.PopClipRect();
		if (fraction < 0) return;
		var barY = textY + line + Px(2);
		draw.AddRectFilled(new Vector2(textX, barY), new Vector2(clip, barY + Px(3)), U32(FieldHovered), Px(2));
		var progress = new Vector2(textX + (clip - textX) * Math.Clamp(fraction, 0, 1), barY + Px(3));
		if (IsPride(ThemePart.Accent)) RainbowFill(draw, new(textX, barY), progress);
		else draw.AddRectFilled(new Vector2(textX, barY), progress, U32(tint), Px(2));
	}

	private static void PrideFlag(ImDrawListPtr draw, Vector2 start, Vector2 size, ImTextureID? texture = null)
	{
		for (var i = 0; i < Rainbow.Length; i++)
		{
			var top = (float)i / Rainbow.Length;
			var bottom = (float)(i + 1) / Rainbow.Length;
			var min = start + new Vector2(0, top * size.Y);
			var max = start + new Vector2(size.X, bottom * size.Y);
			var color = U32(Rainbow[i]);
			if (texture is { } handle) draw.AddImage(handle, min, max, new Vector2(0, top), new Vector2(1, bottom), color);
			else draw.AddRectFilled(min, max, color);
		}
	}

	private void Dot(UiThemeKind kind, string tooltip, Vector4? color = null)
	{
		var side = Px(14);
		var start = ImGui.GetCursorScreenPos();
		if (ImGui.InvisibleButton(tooltip, new Vector2(side)))
		{
			if (WorldTravelTheme.Kind != kind || layout.Version == 0)
			{
				WorldTravelTheme.Kind = kind;
				SaveLayout();
			}
			else if (kind == UiThemeKind.Custom) Open(pages["Settings/Theme"]);
		}
		var center = start + new Vector2(side / 2);
		var draw = ImGui.GetWindowDrawList();
		if (color is { } solid) draw.AddCircleFilled(center, Px(4.5f), U32(solid with { W = 1 }), 16);
		else PrideFlag(draw, center - new Vector2(Px(5), Px(3)), new Vector2(Px(10), Px(6)));
		if (WorldTravelTheme.Kind == kind) draw.AddCircle(center, Px(6.5f), U32(Text), 16, Px(1.2f));
		else if (ImGui.IsItemHovered()) draw.AddCircle(center, Px(6.5f), U32(Text4), 16, Px(1));
		if (ImGui.IsItemHovered()) ImGui.SetTooltip(tooltip);
	}

	private void Splitter(string id, ref float width, float direction, float height)
	{
		ImGui.SameLine(0, 0);
		var start = ImGui.GetCursorScreenPos();
		var size = new Vector2(Px(5), height);
		ImGui.InvisibleButton(id, size);
		var hot = ImGui.IsItemHovered() || ImGui.IsItemActive();
		if (hot) ImGui.SetMouseCursor(ImGuiMouseCursor.ResizeEw);
		var x = start.X + size.X / 2;
		ImGui.GetWindowDrawList().AddLine(new Vector2(x, start.Y), new Vector2(x, start.Y + height), U32(hot ? Accent : Line), hot ? Px(2) : 1);
		if (ImGui.IsItemActive()) width += direction * ImGui.GetIO().MouseDelta.X / ImGuiHelpersScale;
		if (ImGui.IsItemDeactivated()) SaveLayout();
		ImGui.SameLine(0, 0);
	}

	private static float ImGuiHelpersScale => Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale;

	private void Content(Vector2 size)
	{
		using var content = ImRaii.Child("##content", size, false, ImGuiWindowFlags.NoScrollbar);
		if (!content) return;
		using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(Px(8)))
			.Push(ImGuiStyleVar.ItemSpacing, new Vector2(Px(6), Px(6)));
		using var body = ImRaii.Child("##body", Vector2.Zero, false, ImGuiWindowFlags.AlwaysUseWindowPadding);
		if (!body) return;
		failures.Draw();
		active.Draw();
	}

	private void Inspector(Action draw, float height)
	{
		using var background = ImRaii.PushColor(ImGuiCol.ChildBg, BarBackground);
		using var pane = ImRaii.Child("##inspector", new Vector2(Px(layout.InspectorWidth), height), false, ImGuiWindowFlags.NoScrollbar);
		if (!pane) return;
		var start = ImGui.GetCursorScreenPos();
		var header = Px(28);
		var list = ImGui.GetWindowDrawList();
		list.AddLine(start + new Vector2(0, header - 1), start + new Vector2(ImGui.GetContentRegionAvail().X, header - 1), U32(Line));
		list.AddText(start + new Vector2(Px(10), (header - ImGui.GetTextLineHeight()) / 2), U32(Text3), L.T("INSPECTOR"));
		list.AddText(start + new Vector2(Px(10) + ImGui.CalcTextSize(L.T("INSPECTOR") + "  ").X, (header - ImGui.GetTextLineHeight()) / 2), U32(Text4), L.T(active.InspectorTitle));
		ImGui.Dummy(new Vector2(0, header));
		using var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(Px(8), Px(6)))
			.Push(ImGuiStyleVar.ItemSpacing, new Vector2(Px(6), Px(4)));
		using var body = ImRaii.Child("##inspectorBody", Vector2.Zero, false, ImGuiWindowFlags.AlwaysUseWindowPadding);
		if (body) draw();
	}

	private static void StatusBar(float height)
	{
		var start = ImGui.GetCursorScreenPos();
		var width = ImGui.GetContentRegionAvail().X;
		var draw = ImGui.GetWindowDrawList();
		draw.AddRectFilled(start, start + new Vector2(width, height), U32(BarBackground), Px(Rounding + 2), ImDrawFlags.RoundCornersBottom);
		if (IsPride(ThemePart.Bars)) RainbowFill(draw, start, start + new Vector2(width, Px(2)));
		else draw.AddLine(start, start + new Vector2(width, 0), U32(Line));
		var y = start.Y + (height - ImGui.GetTextLineHeight()) / 2;
		var versionX = start.X + width - Px(10) - ImGui.CalcTextSize(Version).X;
		draw.PushClipRect(start, new Vector2(versionX - Px(10), start.Y + height), true);
		draw.AddText(new Vector2(start.X + Px(10), y), U32(Text4), "Veyn is obviously not dead... DUH... he is only missed by us... BUT don't fret! Veyn will return in AVENGERS: SECRET WARS");
		draw.PopClipRect();
		draw.AddText(new Vector2(versionX, y), U32(Text4), Version);
		ImGui.Dummy(new Vector2(width, height));
	}

	private void DrawDatabase()
	{
		if (_travelUi.DrawDatabase())
			Open(overview);
	}

	private void DrawTravelDebug()
	{
		export.Draw();
		using var tabs = ImRaii.TabBar("##TravelDebugTabs");
		if (!tabs)
			return;
		using (var settings = ImRaii.TabItem(L.T("Settings")))
			if (settings)
				_travelUi.DrawDebugSettings();
		using (var data = ImRaii.TabItem(L.T("Travel data")))
			if (data)
				_travelUi.DrawData();
	}
}
