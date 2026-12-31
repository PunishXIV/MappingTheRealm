using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using MappingTheRealm.Navigation.TravelUI;
using FFXIVClientStructs.FFXIV.Client.Game;
using MappingTheRealm.Navigation.Terrain;
using MappingTheRealm.Navigation.Movement;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation.Debug;

internal sealed partial class DebugRoutePlanner : IDisposable
{
	private const uint PickColor = 0xffffffff;
	private static readonly Vector3[] CirclePoints = new Vector3[24];

	private readonly WorldOverlay _dd;
	private readonly TerritoryNavigation _manager;
	private readonly RouteFollower _follow;
	private readonly MovementQueue _move;
	private bool _picking;
	private bool _pickAndGo;
	private enum Mode { Automatic, Ground, Flight }
	private Mode _mode;
	private bool Automatic => _mode == Mode.Automatic;
	private bool _fly => _mode == Mode.Flight;
	private readonly WorldTravelUI _travel;
	internal bool HasAutomaticPreview => Automatic && _destination is { } point &&
		!_travel.IsPathing && !_move.TaskInProgress && _follow.Waypoints.Count == 0 &&
		_travel.PreviewMatches(_goalTerritory, point, Ward) && _travel.PreviewSteps.Count != 0;
	private uint _goalTerritory;
	private bool _flag;
	private int _ward;
	private int? Ward => TravelTerritories.IsHousing(_goalTerritory) ? _ward : null;
	private bool _buttonWasDown;
	private Vector3? _destination;
	internal (uint Territory, Vector3 Point)? BenchmarkGoal => _destination is { } p ? (_goalTerritory, p) : null;
	private Vector3 _destinationNormal = Vector3.UnitY;
	private string? flagError;
	private uint _territory = Svc.ClientState.TerritoryType;
	private Vector3 _previewFrom;
	private Task<PreviewResult>? _preview;
	private CancellationTokenSource? _previewCancel;
	private sealed record PreviewResult(List<Waypoint> Waypoints, GroundPreviewReport? Report, bool NeedsSprint, double FlightMs = 0)
	{
		public bool Found => Report?.Route.Found ?? Waypoints.Count > 0;
	}

	public DebugRoutePlanner(WorldOverlay dd, TerritoryNavigation manager, RouteFollower follow, MovementQueue move, WorldTravelUI travel)
	{
		_travel = travel;
		_dd = dd;
		_manager = manager;
		_follow = follow;
		_move = move;
	}

	public void Dispose() => CancelPreview();

	public void Draw(bool travelActive)
	{
		CheckTerritory();
		foreach (var mode in Enum.GetValues<Mode>())
		{
			if (mode != Mode.Automatic) ImGui.SameLine();
			if (!ImGui.RadioButton(mode.ToString(), _mode == mode) || _mode == mode) continue;
			if (Automatic) ClearAutomaticPreview();
			_mode = mode;
			flagError = null;
			if (_destination is { } selected)
			{
				if (_goalTerritory != _territory) Clear();
				else StartPreview(selected);
			}
		}
		ImGui.TextDisabled(Automatic ? L.T("Uses enabled travel options, including Aethernet, teleports, mounts and flight.")
			: _fly ? L.T("Local flight volume, including dive water and exit portals.") : L.T("Local ground mesh and enabled ground transfers."));
		var local = Svc.Objects.LocalPlayer;
		var currentTarget = Svc.Targets.Target;
		if (local != null) ImGui.TextDisabled(L.F($"Player   {local.Position:F2}"));
		if (currentTarget != null) ImGui.TextDisabled(L.F($"Target   {currentTarget.Position:F2}"));
		var flag = MapUtils.ReadMapFlag();
		if (flag is { } marker) ImGui.TextDisabled(L.F($"Flag   T{marker.Territory}    X {marker.Position.X:F2}    Z {marker.Position.Z:F2}"));
		if (ImGui.Button(_picking ? L.T("Click the destination in the world (again here to cancel)") : L.T("Pick destination")))
			_picking = !_picking;
		ImGui.SameLine();
		if (ImGui.Button(L.T("Use target")) && Svc.Targets.Target is { } target)
			SetDestination(target.Position);
		ImGui.SameLine();
		if (ImGui.Button(L.T("Use my position")) && Svc.Objects.LocalPlayer is { } player)
			SetDestination(player.Position);
		ImGui.SameLine();
		if (ImGui.Button(L.T("Use map flag")))
		{
			if (flag == null) flagError = L.T("Place a flag on the map first.");
			else if (flag.Value.Territory != _territory)
			{
				if (Automatic) SetDestination(flag.Value.Position, territory: flag.Value.Territory, flag: true);
				else flagError = L.T("Use Automatic for flags in other territories.");
			}
			else if (MapUtils.FlagToPoint(_manager) is { } floor) SetDestination(floor, flag: true);
			else flagError = L.T("No walkable floor found under the flag.");
		}
		if (flagError != null) ImGui.TextWrapped(flagError);
		if (_destination is not { } d)
		{
			if (Automatic && travelActive) _travel.DrawPlannerRoute(0, default);
			else ImGui.TextUnformatted(L.T("No destination"));
			return;
		}
		if (Automatic)
		{
			DrawAutomatic(d, travelActive);
			return;
		}
		ImGui.TextUnformatted(L.F($"Destination {d.X:F2} {d.Y:F2} {d.Z:F2}"));
		ImGui.TextUnformatted(Describe());
		ImGui.BeginDisabled(travelActive);
		if (ImGui.Button(_fly ? L.T("Fly") : L.T("Move")))
			Go(d);
		ImGui.EndDisabled();
		ImGui.SameLine();
		if (ImGui.Button(L.T("Refresh route")))
			StartPreview(d);
		ImGui.SameLine();
		if (ImGui.Button(L.T("Clear")))
			Clear();
	}

	private void DrawAutomatic(Vector3 point, bool active)
	{
		var remoteFlag = _flag && _goalTerritory != _territory;
		var location = remoteFlag ? L.F($"X {point.X:F1}, Z {point.Z:F1} (height on arrival)") : $"{point.X:F2}, {point.Y:F2}, {point.Z:F2}";
		ImGui.TextWrapped($"{TravelTerritories.TerritoryName(_goalTerritory)}    {location}");
		var housing = TravelTerritories.IsHousing(_goalTerritory);
		if (housing)
		{
			ImGui.SetNextItemWidth(140);
			var previous = _ward;
			if (ImGui.InputInt(L.T("Ward (1-30)"), ref _ward))
				_travel.ClearPlannerPreview(_goalTerritory, point, previous);
		}
		using (ImRaii.Disabled(active || _travel.PreviewPending || _move.TaskInProgress || _follow.Waypoints.Count != 0 ||
			Svc.Objects.LocalPlayer == null || housing && _ward is < 1 or > 30))
			if (ImGui.Button(L.T("Start travel")))
				Go(point);
		if (Ward is not (< 1 or > 30))
		{
			ImGui.SameLine();
			using (ImRaii.Disabled(active || _travel.PreviewPending))
				if (ImGui.Button(L.T("Refresh route"))) StartPreview(point);
		}
		ImGui.SameLine();
		if (ImGui.Button(L.T("Clear"))) { Clear(); return; }
		_travel.DrawPlannerRoute(_goalTerritory, point, ward: Ward,
			followPlayer: !active && !_move.TaskInProgress && _follow.Waypoints.Count == 0);
	}

	private void CheckTerritory()
	{
		if (Svc.ClientState.TerritoryType == _territory) return;
		_territory = Svc.ClientState.TerritoryType;
		Clear();
	}

	public void DrawWorld(bool visible)
	{
		CheckTerritory();
		if (_pickAndGo && WorldPicker.IsDown((int)Dalamud.Game.ClientState.Keys.VirtualKey.ESCAPE))
			_pickAndGo = false;
		if (_pickAndGo || visible && _picking)
			Pick();
		if (!visible)
		{
			_picking = false;
			if (_preview != null) CancelPreview();
			return;
		}
		if (_destination is not { } d)
			return;
		if (!Automatic || _goalTerritory == _territory)
		{
			var accent = ImGui.GetColorU32(WorldTravelTheme.Accent);
			_dd.DrawWorldLine(d, d + new Vector3(0, 3, 0), accent);
			DrawCircle(new(d, _destinationNormal), 0.5f, 24, accent);
		}
		if (Automatic) return;
		if (_preview is null && Svc.Objects.LocalPlayer is not null)
			StartPreview(d);
		if (_preview?.IsCompleted == true && _follow.Waypoints.Count == 0 && Svc.Objects.LocalPlayer is { } player &&
			Vector3.DistanceSquared(player.Position, _previewFrom) > 4)
			StartPreview(d);
	}

	internal IReadOnlyList<Waypoint>? PreviewRoute =>
		!Automatic && _preview is { IsCompletedSuccessfully: true, Result.Found: true } ready
			? ready.Result.Waypoints : null;

	private string Describe()
	{
		if (_preview is null)
			return L.T("No player");
		if (_preview.IsFaulted)
			return L.F($"Search failed: {L.Message(_preview.Exception?.GetBaseException().Message)}");
		if (_preview.IsCanceled)
			return L.T("Search cancelled");
		if (!_preview.IsCompleted)
			return L.T("Searching...");
		var preview = _preview.Result;
		if (preview.Report is null)
			return preview.Found
				? L.F($"Flight: {preview.Waypoints.Count} points, {Length(preview.Waypoints):F1} m, search {preview.FlightMs:F1} ms")
				: L.T("No flight path (dalamud.log has the reason)");
		var route = preview.Report.Route;
		return route.Found
			? L.F($"Route: {route.Points.Length} points, {route.Length:F1} m, search {route.Stats.Milliseconds:F1} ms, {L.Message(route.Reason)}") +
				(preview.NeedsSprint ? SprintRequirement() : "")
			: L.F($"No route: {L.Message(route.Reason)}");
	}

	private static unsafe string SprintRequirement()
	{
		var actions = ActionManager.Instance();
		if (actions == null)
			return L.T(", needs Sprint");
		var remaining = actions->GetRecastTime(ActionType.GeneralAction, 4) -
			actions->GetRecastTimeElapsed(ActionType.GeneralAction, 4);
		return float.IsFinite(remaining) && remaining > 0
			? L.F($", needs Sprint (ready in {MathF.Ceiling(remaining):F0} s)")
			: L.T(", needs Sprint");
	}

	internal void PickAndGo()
	{
		var start = !_pickAndGo;
		Clear();
		_pickAndGo = start;
		_buttonWasDown = true;
	}

	private void Go(Vector3 d)
	{
		if (Automatic) _ = _travel.TravelAsync(_goalTerritory, d, Ward, flag: _flag);
		else _move.MoveTo(d, _fly);
	}

	private void SetDestination(Vector3 d, Vector3? normal = null, uint? territory = null, bool flag = false)
	{
		if (Automatic) ClearAutomaticPreview();
		_goalTerritory = territory ?? _territory;
		_ward = _goalTerritory == _territory && TravelTerritories.IsHousing(_territory) ? MappingAddressBookUI.GetHousingWard() ?? 0 : 0;
		_flag = flag;
		flagError = null;
		_destination = d;
		_destinationNormal = normal ?? Vector3.UnitY;
		_picking = false;
		if (_pickAndGo)
		{
			_pickAndGo = false;
			CancelPreview();
			Go(d);
		}
		else StartPreview(d);
	}

	private void StartPreview(Vector3 d)
	{
		CancelPreview();
		if (Svc.Objects.LocalPlayer is not { } player)
			return;
		if (Automatic)
		{
			if (Ward is not (< 1 or > 30))
				_ = _travel.PreviewAsync(_goalTerritory, d, planner: true, flag: _flag, ward: Ward);
			return;
		}
		_previewFrom = player.Position;
		var sprintReady = GroundMovement.SprintReady();
		_previewCancel = new();
		_preview = _fly
			? QueryFlight(_previewFrom, d, _previewCancel.Token)
			: QueryPreview(_previewFrom, d, sprintReady, _previewCancel.Token);
	}

	private async Task<PreviewResult> QueryFlight(Vector3 from, Vector3 to, CancellationToken cancel)
	{
		var watch = Stopwatch.StartNew();
		var waypoints = await _manager.QueryPath(from, to, true, externalCancel: cancel);
		return new(waypoints, null, false, watch.Elapsed.TotalMilliseconds);
	}

	private static float Length(List<Waypoint> route)
	{
		var length = 0f;
		for (var i = 1; i < route.Count; i++)
			length += Vector3.Distance(route[i - 1].Position, route[i].Position);
		return length;
	}

	private async Task<PreviewResult> QueryPreview(Vector3 from, Vector3 to, bool sprintReady, CancellationToken cancel)
	{
		var report = new GroundPreviewReport();
		var waypoints = await _manager.QueryGroundRoutePreview(from, to, cancel, report, sprintReady: sprintReady);
		if (sprintReady || report.Route.Found)
			return new(waypoints, report, false);
		cancel.ThrowIfCancellationRequested();
		report = new GroundPreviewReport();
		waypoints = await _manager.QueryGroundRoutePreview(from, to, cancel, report, sprintReady: true);
		return new(waypoints, report, report.Route.Found);
	}

	private void CancelPreview()
	{
		_previewCancel?.Cancel();
		_previewCancel?.Dispose();
		_previewCancel = null;
		_preview = null;
	}

	private void ClearAutomaticPreview()
	{
		if (_destination is { } point) _travel.ClearPlannerPreview(_goalTerritory, point, Ward);
	}

	internal void Clear()
	{
		if (Automatic) ClearAutomaticPreview();
		flagError = null;
		_picking = _pickAndGo = false;
		_destination = null;
		CancelPreview();
	}

	private void Pick()
	{
		if (!WorldPicker.TryDestination(ref _buttonWasDown, !_fly, out var hit, out var clicked))
			return;
		_dd.DrawWorldLine(hit.Point, hit.Point + new Vector3(0, 2, 0), PickColor);
		DrawCircle(hit, 0.3f, 16, PickColor);
		if (clicked)
			SetDestination(hit.Point, hit.Normal);
	}

	private void DrawCircle(DestinationSurface surface, float radius, int segments, uint color)
	{
		System.Diagnostics.Debug.Assert(segments <= CirclePoints.Length);
		for (var i = 0; i < segments; i++)
		{
			var angle = i * (MathF.PI * 2 / segments);
			CirclePoints[i] = surface.RingPoint(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius);
		}
		for (var i = 0; i < segments; i++)
			_dd.DrawWorldLine(CirclePoints[i], CirclePoints[(i + 1) % segments], color);
	}
}
