using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.Terrain;

namespace MappingTheRealm.Navigation;

public sealed partial class TerritoryNavigation
{
	private readonly record struct Furnishing(ColliderState State,
		BackgroundPart? BgPart,
		LayoutCollider? Collider,
		LayoutShape? Shape, string? Path);
	private const uint ColliderMagic = 0x4252544D;
	private Dictionary<ColliderKey, ColliderSnapshot>? _colliderBaseline;
	private Dictionary<ColliderKey, ColliderSnapshot>? _appliedColliders;
	private readonly ColliderSurvey _survey = new();
	private FileInfo? _colliderCache;
	private uint _colliderTerritory;
	private DateTime _nextColliderCheck;
	private DateTime _nextColliderRebuild;
	private DateTime _gateCheckUntil;
	private readonly ColliderChecks _checks = new();
	private readonly ColliderSwitches _switches = new();
	private int _collisionUpdates;
	private int _waitingRoutes;
	internal bool RouteRunning { get; set; }
	internal bool HasDutyGates { get; private set; }

	internal void ExpediteGateCheck()
	{
		var now = DateTime.Now;
		if (now > _gateCheckUntil)
		{
			_nextColliderCheck = now;
			NavigationRecording.Active?.Record("Empty duty route", "Waiting for a collision update");
		}
		_gateCheckUntil = now.AddSeconds(1);
	}
	private readonly List<Furnishing> _knownFurnishings = new();
	private readonly List<Furnishing> _newFurnishings = new();
	private readonly Dictionary<(uint Crc, int Type), List<int>> _furnishingsByContent = new();
	private bool[] _seenFurnishings = [];
	private readonly HashSet<int> _missingFurnishings = [];
	private readonly HashSet<int> _goneFurnishings = [];
	private bool _colliderRebuildRunning;
	private bool _gateChanged;
	internal bool UpdatingGate => _gateChanged && (_colliderRebuildRunning || Ground is { JumpsPending: true });
	private bool _groundRetry;
	private int _groundFailures;
	private long _colliderCheckCount;
	private long _colliderCheckBytes;

	private bool TracksColliders => _colliderBaseline != null && _appliedColliders != null && _colliderCache != null && Map != null &&
		_active is { Progress: < 0 };

	private bool GroundOutdated => Ground is { } ground && ground.ColliderBaseline(CurrentKey) is { } baseline &&
		(!ReferenceEquals(_guardColliderBaseline, baseline) || _groundRetry && _groundFailures < 3 && ground.AcceptsChanges);

	internal Task<int> RefreshCollision(string reason, CancellationToken token)
	{
		if (!TracksColliders || LayoutDeferred) return Task.FromResult(_collisionUpdates);
		if (!Svc.Framework.IsInFrameworkUpdateThread) return Svc.Framework.Run(() => RefreshCollision(reason, token), token);
		_checks.Request(reason, DateTime.Now, _switches.Pending);
		CheckColliderChanges();
		return Updating() ? Updated() : Task.FromResult(_collisionUpdates);

		bool Updating() => TracksColliders && !LayoutDeferred && (_colliderRebuildRunning || _checks.Pending(DateTime.Now));

		async Task<int> Updated()
		{
			var start = Stopwatch.GetTimestamp();
			while (Updating() && Stopwatch.GetElapsedTime(start).TotalSeconds < 3)
				await Svc.Framework.DelayTicks(1, token);
			return _collisionUpdates;
		}
	}

	internal Task<List<Waypoint>> PlanOnFreshCollision(Func<Task<List<Waypoint>>> plan, CancellationToken token)
	{
		var update = RefreshCollision("route start", token);
		if (update.IsCompletedSuccessfully) return plan();
		Interlocked.Increment(ref _waitingRoutes);
		return Svc.Framework.Run(async () =>
		{
			try
			{
				await update;
				token.ThrowIfCancellationRequested();
				return await plan();
			}
			finally
			{
				Interlocked.Decrement(ref _waitingRoutes);
			}
		});
	}

	private void ResetColliderTracking()
	{
		_checks.Reset();
		_switches.Clear();
		Plots = null;
		_furnitureStates = null;
		_furniturePending = false;
		Ground?.SetFurniture(null);
		_groundRetry = false;
		_groundFailures = 0;
		HasDutyGates = false;
		_gateCheckUntil = default;
		_colliderBaseline = null;
		_appliedColliders = null;
		_survey.Reset();
		_colliderCache = null;
		_colliderTerritory = 0;
		_nextColliderCheck = DateTime.MinValue;
		_nextColliderRebuild = DateTime.MinValue;
		_knownFurnishings.Clear();
		_newFurnishings.Clear();
		_furnishingsByContent.Clear();
		_seenFurnishings = [];
		_missingFurnishings.Clear();
		_goneFurnishings.Clear();
		_colliderRebuildRunning = false;
		_colliderCheckCount = 0;
		_colliderCheckBytes = 0;
	}

	private static FileInfo ColliderFile(FileInfo cache) => new(Path.ChangeExtension(cache.FullName, ".colliders"));

	private static Dictionary<ColliderKey, ColliderSnapshot> SaveColliderBaseline(FileInfo cache, SceneDefinition scene, SceneExtractor extractor)
	{
		var colliders = ColliderSurvey.Snapshot(scene, extractor);
		try
		{
			WriteColliderBaseline(cache, colliders);
		}
		catch (Exception ex)
		{
			Log($"Failed to write collider list: {ex}");
		}
		return colliders;
	}

	internal static void WriteColliderBaseline(FileInfo cache, Dictionary<ColliderKey, ColliderSnapshot> colliders)
	{
		cache.Refresh();
		var file = ColliderFile(cache).FullName;
		var temp = file + ".tmp";
		using (var writer = new BinaryWriter(File.Create(temp)))
		{
			writer.Write(ColliderMagic);
			writer.Write(cache.Length);
			writer.Write(cache.LastWriteTimeUtc.Ticks);
			writer.Write(colliders.Count);
			foreach (var (key, snapshot) in colliders)
				snapshot.Write(writer, key);
		}
		GroundTiles.Publish(temp, file);
	}

	internal static void ValidateColliderFile(string path) => ReadColliderBaseline(new FileInfo(path));

	internal static Dictionary<ColliderKey, ColliderSnapshot> ReadColliderBaseline(FileInfo cache)
	{
		var file = ColliderFile(cache);
		if (!file.Exists)
			throw new InvalidDataException("Collider baseline missing");
		var colliders = new Dictionary<ColliderKey, ColliderSnapshot>();
		using (var reader = new BinaryReader(GroundTiles.OpenShared(file.FullName)))
		{
			if (reader.ReadUInt32() != ColliderMagic)
				throw new InvalidDataException("Collider baseline format changed");
			cache.Refresh();
			if (reader.ReadInt64() != cache.Length || reader.ReadInt64() != cache.LastWriteTimeUtc.Ticks)
				throw new InvalidDataException("Collider baseline does not match navmesh cache");
			var count = reader.ReadInt32();
			if (count is < 0 or > 1000000)
				throw new InvalidDataException("Invalid collider baseline count");
			for (var i = 0; i < count; ++i)
			{
				var (key, snapshot) = ColliderSnapshot.Read(reader);
				colliders.Add(key, snapshot);
			}
		}
		foreach (var key in colliders.Keys)
			if (ColliderSurvey.IsRuntimeFurnishing(key.Id, cosmic: true))
				throw new InvalidDataException("Collider baseline contains housing furnishings");
		return colliders;
	}

	private static Dictionary<ColliderKey, ColliderSnapshot> LoadColliderBaseline(FileInfo cache, SceneDefinition scene)
	{
		var colliders = ReadColliderBaseline(cache);
		if (scene.IsCosmicExploration)
		{
			var live = ColliderSurvey.Capture(scene);
			if (live.Any(pair => ColliderSurvey.IsProgressGroup(pair.Key.Id) &&
				(!colliders.TryGetValue(pair.Key, out var saved) || !ColliderState.SameStatic(pair.Value, saved.State))) ||
				colliders.Keys.Any(key => ColliderSurvey.IsProgressGroup(key.Id) && !live.ContainsKey(key)))
				throw new InvalidDataException("Collider cache does not match the live Cosmic Exploration progress groups.");
		}
		return colliders;
	}

	private static HashSet<(int X, int Z)> ChangedTiles(Dictionary<ColliderKey, ColliderSnapshot> old, Dictionary<ColliderKey, ColliderSnapshot> current, Vector3 origin, float tileSize, int numTiles, float border) =>
		[.. NavVolume.FlightVariants.Changes(old, current, origin, tileSize, numTiles, border).Keys];

	private static (List<(Vector2 Min, Vector2 Max)> Areas, int Significant, int Bobbing) SignificantColliderAreas(
		IReadOnlyDictionary<ColliderKey, ColliderSnapshot> applied, Dictionary<ColliderKey, ColliderSnapshot> current,
		IReadOnlyDictionary<ulong, Transform>? settledFilePoses)
	{
		var areas = new List<(Vector2 Min, Vector2 Max)>();
		var significant = 0;
		var bobbing = 0;
		foreach (var (key, before) in applied)
		{
			var hasCurrent = current.TryGetValue(key, out var after);
			var withinFilePose = false;
			var wasWithinFilePose = false;
			if (hasCurrent && key.BgPart && settledFilePoses != null && settledFilePoses.TryGetValue(key.Id, out var filePose))
			{
				withinFilePose = GroundRoutes.WithinFilePose(after.State.Position, after.State.Rotation, after.State.Scale,
					filePose.Translation, filePose.Rotation, filePose.Scale);
				if (withinFilePose)
					wasWithinFilePose = GroundRoutes.WithinFilePose(before.State.Position, before.State.Rotation, before.State.Scale,
						filePose.Translation, filePose.Rotation, filePose.Scale);
				if (withinFilePose) bobbing++;
			}
			if (hasCurrent && !SignificantColliderChange(before, after, withinFilePose && wasWithinFilePose))
				continue;
			significant++;
			AddColliderArea(areas, before);
			if (hasCurrent)
				AddColliderArea(areas, after);
		}
		foreach (var (key, after) in current)
			if (!applied.ContainsKey(key))
			{
				significant++;
				AddColliderArea(areas, after);
			}
		return (areas, significant, bobbing);
	}

	internal static bool SignificantColliderChange(ColliderSnapshot before, ColliderSnapshot after, bool bothWithinFilePose) =>
		before.State.Crc != after.State.Crc || before.State.MaterialId != after.State.MaterialId ||
		before.State.MaterialMask != after.State.MaterialMask || before.State.Type != after.State.Type ||
		(!bothWithinFilePose && (
			GroundRoutes.PoseDiffers(before.State.Position, before.State.Rotation, before.State.Scale,
				after.State.Position, after.State.Rotation, after.State.Scale) ||
			GroundRoutes.VectorDiffers(before.Min, after.Min, 1e-3f) || GroundRoutes.VectorDiffers(before.Max, after.Max, 1e-3f)));

	private static void AddColliderArea(List<(Vector2 Min, Vector2 Max)> areas, ColliderSnapshot snapshot) =>
		areas.Add(snapshot.Area);

	private bool MarkKnownFurnishing(ColliderState state)
	{
		if (!_furnishingsByContent.TryGetValue((state.Crc, state.Type), out var indices))
			return false;
		foreach (var index in indices)
			if (!_seenFurnishings[index] && ColliderSurvey.SameFurnishing(_knownFurnishings[index].State, state))
			{
				_seenFurnishings[index] = true;
				return true;
			}
		return false;
	}

	private static ulong FurnishingKey(int index) => 0xFE00_0000_0000_0000UL | (uint)index;

	private bool FindDespawned(Dictionary<ColliderKey, ColliderSnapshot> applied)
	{
		var changed = false;
		for (var i = 0; i < _knownFurnishings.Count; ++i)
		{
			if (_seenFurnishings[i])
			{
				_missingFurnishings.Remove(i);
				_goneFurnishings.Remove(i);
			}
			else if (!_missingFurnishings.Add(i))
				_goneFurnishings.Add(i);
			changed |= _goneFurnishings.Contains(i) == applied.ContainsKey(new(_knownFurnishings[i].BgPart != null, FurnishingKey(i)));
		}
		return changed;
	}

	private Dictionary<ColliderKey, ColliderState>? _furnitureStates;
	private bool _furniturePending;

	internal HousingLayout? Plots { get; private set; }

	private static FurnitureCollision? BuildFurniture(SceneDefinition scene, HousingLayout? plots)
	{
		if (scene.BgParts.Count + scene.Colliders.Count == 0) return null;
		var inputs = SceneSoup.From(new SceneExtractor(scene), FurnitureCollision.Region);
		return FurnitureCollision.Create(inputs, plots == null ? null : inputs.FindAll(i => plots.IsExterior(i.Instance.Key)));
	}

	private void UpdateFurniture(TerritoryLoad active, SceneDefinition furniture)
	{
		if (_furniturePending || Ground is not { } ground) return;
		var states = ColliderSurvey.Capture(furniture);
		if (_furnitureStates is { } old && old.Count == states.Count &&
			states.All(pair => old.TryGetValue(pair.Key, out var prior) && (prior == pair.Value ||
				Plots?.IsExterior(pair.Key.Id) == true && ColliderState.SameStatic(prior, pair.Value))))
			return;

		var plots = Plots;
		_furniturePending = true;
		_work.Post(async cancel =>
		{
			try
			{
				var collision = await Task.Run(() => BuildFurniture(furniture, plots), cancel);
				if (_active != active || Ground != ground) return;
				_furnitureStates = states;
				ground.SetFurniture(collision);
				Log($"Housing furniture updated: {states.Count} instances, {collision?.Inputs.Count ?? 0} collision inputs");
			}
			finally
			{
				if (_active == active) _furniturePending = false;
			}
		}, active.Token);
	}

	private void CheckColliderChanges()
	{
		if (!TracksColliders || _active is not { } active || _appliedColliders is not { } applied || _colliderBaseline is not { } flightBaseline ||
			_colliderRebuildRunning && !TravelTerritories.IsHousing(_colliderTerritory))
			return;
		var now = DateTime.Now;
		var duty = InDuty;
		var timer = RouteRunning || TravelTerritories.IsHousing(_colliderTerritory) ? _nextColliderCheck : DateTime.MaxValue;
		if (_checks.Due(now, (RouteRunning || duty) && _switches.Pending, GroundOutdated, timer) is not { } trigger ||
			_colliderRebuildRunning && trigger != ColliderChecks.Timer)
			return;
		var waiting = now < _gateCheckUntil;
		_nextColliderCheck = now.AddSeconds(waiting || duty ? 0.5 : 2);

		var started = Stopwatch.GetTimestamp();
		var checkAllocated = GC.GetAllocatedBytesForCurrentThread();
		_switches.Attach();
		_switches.Read();
		var scene = _survey.TakeScene();
		scene.FillFromActiveLayout();
		if (InCutscene || scene.TerritoryID != _colliderTerritory || scene.BgParts.Count + scene.Colliders.Count == 0 && flightBaseline.Count > 0)
		{
			_checks.Hold(_nextColliderCheck, trigger);
			_survey.Recycle(scene);
			++_colliderCheckCount;
			_colliderCheckBytes += GC.GetAllocatedBytesForCurrentThread() - checkAllocated;
			return;
		}
		if (TravelTerritories.IsHousing(scene.TerritoryID))
		{
			UpdateFurniture(active, scene.TakeOutdoorFurniture(Plots));
			if (_colliderRebuildRunning)
			{
				_survey.Recycle(scene);
				return;
			}
		}
		var gap = _checks.Begin(now, trigger);
		ApplyLayoutStates(scene);
		_survey.StabilizePolledScene(scene, animations, applied);
		var (live, previous, changed, unsettled) = _survey.Poll(scene, applied, gap);
		var spawning = false;
		bool Spawned(ColliderKey key, ColliderState state)
		{
			if (MarkKnownFurnishing(state)) return false;
			var rests = gap is null or >= 0.4 and <= 3 && previous != null && previous.TryGetValue(key, out var prior) &&
				ColliderSurvey.SameFurnishing(prior, state);
			spawning |= !rests;
			return rests;
		}
		var baseline = Ground?.ColliderBaseline(CurrentKey);
		if (NavigationRecording.Active is { } recording)
		{
			foreach (var box in scene.Colliders)
				if (box.ConditionalBody)
					recording.Record("Gate sample", $"{box.Key:X} {box.Transform.Translation} active={box.Active} included={box.Included} ground={baseline?.ContainsKey(new(false, box.Key))}");
			foreach (var key in changed)
				recording.Record("Collider change", $"{key} present={live.ContainsKey(key)}");
		}
		var cosmic = scene.IsCosmicExploration;
		if (_seenFurnishings.Length < _knownFurnishings.Count)
			Array.Resize(ref _seenFurnishings, _knownFurnishings.Count);
		Array.Clear(_seenFurnishings, 0, _knownFurnishings.Count);
		var newFurnishings = _newFurnishings;
		newFurnishings.Clear();
		foreach (var part in scene.BgParts)
		{
			if (!ColliderSurvey.IsRuntimeFurnishing(part.Key, cosmic))
				continue;
			var key = new ColliderKey(true, part.Key);
			var state = live[key];
			if (!Spawned(key, state))
				continue;
			LayoutShape? shape = null;
			string? path = null;
			if (part.Analytic)
			{
				if (scene.AnalyticShapes.TryGetValue(part.Crc, out var foundShape))
					shape = foundShape;
			}
			else
				scene.MeshPaths.TryGetValue(part.Crc, out path);
			newFurnishings.Add(new(state, part, null, shape, path));
		}
		foreach (var coll in scene.Colliders)
		{
			if (!ColliderSurvey.IsRuntimeFurnishing(coll.Key, cosmic) || !coll.Included)
				continue;
			var key = new ColliderKey(false, coll.Key);
			var state = live[key];
			if (!Spawned(key, state))
				continue;
			scene.MeshPaths.TryGetValue(coll.Crc, out var path);
			newFurnishings.Add(new(state, null, coll, null, path));
		}
		var despawned = duty && FindDespawned(applied);
		++_colliderCheckCount;
		_colliderCheckBytes += GC.GetAllocatedBytesForCurrentThread() - checkAllocated;
		var forced = _checks.Requested && changed.Exists(key => live.ContainsKey(key) != applied.ContainsKey(key));
		_checks.Finish(now, trigger, previous == null || unsettled.Count > 0 || spawning ||
			duty && _missingFurnishings.Count > _goneFurnishings.Count);
		var changedScene = changed.Count != 0 || newFurnishings.Count != 0 || despawned;
		var newBaseline = baseline != null && !ReferenceEquals(_guardColliderBaseline, baseline);
		if (changedScene || newBaseline)
			_groundFailures = 0;
		var reconcile = previous != null && baseline != null &&
			(newBaseline || _groundRetry && _groundFailures < 3 && Ground is { AcceptsChanges: true });
		var gateChanged = (waiting || HasDutyGates) && changed.Exists(key => !key.BgPart &&
			MappingTheRealm.Scene.MaterialRules.Conditional(live.TryGetValue(key, out var state)
				? state.MaterialId : applied[key].State.MaterialId));
		var limited = now < _nextColliderRebuild && !gateChanged && !duty && !forced;
		if (limited || !changedScene && !reconcile)
		{
			if (limited && (changedScene || reconcile)) _checks.Hold(_nextColliderRebuild, trigger);
			_survey.Recycle(scene);
			return;
		}
		if (!changedScene && baseline != null &&
			SignificantColliderAreas(baseline, applied, Ground?.SettledFilePoses(CurrentKey, baseline)).Areas.Count == 0)
		{
			lock (_rebuiltTilesGate)
			{
				_guardColliderBaseline = baseline;
				_rebuiltTiles.Clear();
			}
			_groundRetry = false;
			_survey.Recycle(scene);
			return;
		}
		if (baseline != null)
			ColliderSurvey.KeepMovingPartsAtBaseline(scene, baseline, unsettled);
		if (changedScene)
		{
			var switched = changed.FindAll(key => live.ContainsKey(key) != applied.ContainsKey(key));
			var signals = _switches.Signals;
			LogInfo(string.Create(CultureInfo.InvariantCulture, $"Collision change found by {trigger}: {switched.Count} switched ({_switches.Unsignalled(switched)} without a signal), {changed.Count - switched.Count} moved, {newFurnishings.Count} spawned, route {(RouteRunning ? "running" : "idle")}, {signals} signals, read in {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms"));
		}
		_gateChanged = gateChanged;
		QueueColliderRebuild(active, scene, live, applied, changed);
	}

	private void QueueColliderRebuild(TerritoryLoad active, SceneDefinition scene,
		Dictionary<ColliderKey, ColliderState> live, Dictionary<ColliderKey, ColliderSnapshot> applied,
		List<ColliderKey> changed)
	{
		if (changed.Count > 0 || _newFurnishings.Count > 0 || _groundRetry)
			_nextColliderRebuild = DateTime.Now.AddSeconds(10);
		var newFurnishings = _newFurnishings;
		foreach (var furnishing in newFurnishings)
		{
			var index = _knownFurnishings.Count;
			_knownFurnishings.Add(furnishing);
			if (!_furnishingsByContent.TryGetValue((furnishing.State.Crc, furnishing.State.Type), out var indices))
			{
				indices = new List<int>();
				_furnishingsByContent.Add((furnishing.State.Crc, furnishing.State.Type), indices);
			}
			indices.Add(index);
		}
		if (_seenFurnishings.Length < _knownFurnishings.Count)
			Array.Resize(ref _seenFurnishings, _knownFurnishings.Count);
		for (var i = _knownFurnishings.Count - newFurnishings.Count; i < _knownFurnishings.Count; ++i)
			_seenFurnishings[i] = true;
		var kept = 0;
		var cosmic = scene.IsCosmicExploration;
		scene.RemoveRuntimeFurnishings(cosmic);
		for (var i = 0; i < _knownFurnishings.Count; ++i)
		{
			if (_goneFurnishings.Contains(i))
				continue;
			if (!_seenFurnishings[i])
				++kept;
			var furnishing = _knownFurnishings[i];
			var key = FurnishingKey(i);
			if (furnishing.BgPart is { } part)
				scene.BgParts.Add(part with { Key = key });
			else if (furnishing.Collider is { } coll)
				scene.Colliders.Add(coll with { Key = key });
			if (furnishing.Shape is { } shape)
				scene.AnalyticShapes.TryAdd(furnishing.BgPart!.Value.Crc, shape);
			if (furnishing.Path != null)
				scene.MeshPaths.TryAdd(furnishing.BgPart?.Crc ?? furnishing.Collider!.Value.Crc, furnishing.Path);
		}

		var settings = new FlightMapSettings();
		var numTiles = settings.NumTiles[0];
		var tileSize = 2048f / numTiles;
		var border = (3 + (int)MathF.Ceiling(settings.VolumeAgentRadius / settings.CellSize)) * settings.CellSize;
		var origin = new Vector3(-1024);
		var switched = new List<Vector3>(changed.Count + newFurnishings.Count);
		foreach (var key in changed)
			switched.Add(live.TryGetValue(key, out var state) ? state.Position : applied[key].State.Position);
		foreach (var furnishing in newFurnishings)
			switched.Add(furnishing.State.Position);
		var differences = new StringBuilder();
		for (var i = 0; i < Math.Min(3, changed.Count); ++i)
		{
			var key = changed[i];
			differences.Append($"; {key}: ");
			if (!applied.TryGetValue(key, out var old))
			{
				differences.Append("applied missing");
				continue;
			}
			if (!live.TryGetValue(key, out var next))
			{
				differences.Append("live missing");
				continue;
			}
			var before = old.State;
			var separator = "";
			if (before.Position != next.Position)
			{
				differences.Append(string.Create(CultureInfo.InvariantCulture, $"Position {before.Position.ToString("F4", CultureInfo.InvariantCulture)} -> {next.Position.ToString("F4", CultureInfo.InvariantCulture)}"));
				separator = ", ";
			}
			if (before.Rotation != next.Rotation)
			{
				differences.Append(separator).Append(string.Create(CultureInfo.InvariantCulture,
					$"Rotation ({before.Rotation.X:F4}, {before.Rotation.Y:F4}, {before.Rotation.Z:F4}, {before.Rotation.W:F4}) -> ({next.Rotation.X:F4}, {next.Rotation.Y:F4}, {next.Rotation.Z:F4}, {next.Rotation.W:F4})"));
				separator = ", ";
			}
			if (before.Scale != next.Scale)
			{
				differences.Append(separator).Append(string.Create(CultureInfo.InvariantCulture, $"Scale {before.Scale.ToString("F4", CultureInfo.InvariantCulture)} -> {next.Scale.ToString("F4", CultureInfo.InvariantCulture)}"));
				separator = ", ";
			}
			if (before.Crc != next.Crc)
			{
				differences.Append(separator).Append(string.Create(CultureInfo.InvariantCulture, $"Crc {before.Crc} -> {next.Crc}"));
				separator = ", ";
			}
			if (before.MaterialId != next.MaterialId)
			{
				differences.Append(separator).Append(string.Create(CultureInfo.InvariantCulture, $"MaterialId {before.MaterialId} -> {next.MaterialId}"));
				separator = ", ";
			}
			if (before.MaterialMask != next.MaterialMask)
			{
				differences.Append(separator).Append(string.Create(CultureInfo.InvariantCulture, $"MaterialMask {before.MaterialMask} -> {next.MaterialMask}"));
				separator = ", ";
			}
			if (before.Type != next.Type)
				differences.Append(separator).Append(string.Create(CultureInfo.InvariantCulture, $"Type {before.Type} -> {next.Type}"));
		}
		Log($"Collision switched for {changed.Count} instance(s), {newFurnishings.Count} new furnishings ({kept} kept out of view, {_knownFurnishings.Count} known) near {string.Join(", ", switched.GetRange(0, Math.Min(3, switched.Count)))}; {_colliderCheckCount} checks since the last rebuild allocated {_colliderCheckBytes / 1048576.0:F1} MB{differences}");
		_colliderCheckCount = 0;
		_colliderCheckBytes = 0;
		_colliderRebuildRunning = true;
		_collisionUpdates++;
		var mesh = Map;
		var changeCount = changed.Count;
		var volume = changeCount > 0 ? mesh?.Volume : null;
		var flightBaseline = _colliderBaseline!;
		var processAllocated = GC.GetTotalAllocatedBytes(false);
		_work.Post(async cancel =>
		{
			var rebuilding = false;
			try
			{
				var (current, tiles, guardBaseline, guardAreas, significant, bobbing, flight, workerBytes, workerMs) = await Task.Run(() =>
				{
					var workerStart = Stopwatch.GetTimestamp();
					var workerAllocated = GC.GetAllocatedBytesForCurrentThread();
					var extractor = new SceneExtractor(scene);
					var current = ColliderSurvey.Snapshot(scene, extractor);
					var guardBaseline = Ground?.ColliderBaseline(CurrentKey);
					var (guardAreas, significant, bobbing) = guardBaseline != null
						? SignificantColliderAreas(guardBaseline, current, Ground?.SettledFilePoses(CurrentKey, guardBaseline))
						: (new List<(Vector2 Min, Vector2 Max)>(), 0, 0);
					var tiles = ChangedTiles(applied, current, origin, tileSize, numTiles, border);
					var flight = volume != null && tiles.Count > 0
						? RefreshFlight(scene.WithoutFurnishings(), volume, flightBaseline, active.Token)
						: ((TerritoryMap Map, FlightQuery Query, MappingTheRealm.Scene.DiveRanges Dive, Dictionary<ColliderKey, ColliderSnapshot> Baseline)?)null;
					return (current, tiles, guardBaseline, guardAreas, significant, bobbing, flight,
						GC.GetAllocatedBytesForCurrentThread() - workerAllocated, Stopwatch.GetElapsedTime(workerStart).TotalMilliseconds);
				}, cancel);
				if (Map != mesh || _active != active)
					return;
				if (flight is { } updated)
					(Map, Query, Dive, _colliderBaseline) = updated;
				_appliedColliders = current;
				_groundRetry = guardAreas.Count > 0;
				var rectangles = tiles.Select(t => (new Vector2(origin.X + t.X * tileSize, origin.Z + t.Z * tileSize),
					new Vector2(origin.X + (t.X + 1) * tileSize, origin.Z + (t.Z + 1) * tileSize))).ToList();
				if (guardBaseline != null)
					lock (_rebuiltTilesGate)
					{
						_guardColliderBaseline = guardBaseline;
						_rebuiltTiles.Clear();
						_rebuiltTiles.AddRange(guardAreas);
					}
				Log($"Collider guard: {changeCount} switched, {significant} differ from the ground scene, {guardAreas.Count} areas recorded, {bobbing} bobbing parts within 0.5 m of their file pose; {tiles.Count} tiles notified, {workerBytes / 1048576.0:F1} MB on the worker in {workerMs:F0} ms, {(GC.GetTotalAllocatedBytes(false) - processAllocated) / 1048576.0:F1} MB process-wide");
				OnTilesRebuilt?.Invoke(rectangles, switched);
				if (_groundRetry && Ground is { AcceptsChanges: true } ground &&
					ReferenceEquals(guardBaseline, ground.ColliderBaseline(CurrentKey)))
				{
					rebuilding = true;
					_ = FinishGroundAsync(ground, current, guardAreas,
						ColliderSnapshot.JumpAreas(guardAreas, guardBaseline!, current, encounterArenas.Keys));
				}
			}
			catch
			{
				if (_active == active)
				{
					_nextColliderCheck = DateTime.Now.AddSeconds(10);
					_checks.Hold(_nextColliderCheck, "failed update");
					if (_groundRetry) _groundFailures++;
				}
				throw;
			}
			finally
			{
				if (!rebuilding && _active == active)
					_colliderRebuildRunning = false;
			}
		}, active.Token);

		async Task FinishGroundAsync(GroundMeshManager ground, Dictionary<ColliderKey, ColliderSnapshot> current,
			List<(Vector2 Min, Vector2 Max)> guardAreas, List<(Vector2 Min, Vector2 Max)> jumpAreas)
		{
			try
			{
				var rebuilt = await ground.RebuildChanged(CurrentKey, guardAreas, jumpAreas, current, scene);
				NavigationRecording.Active?.Record("Ground rebuild", $"{guardAreas.Count} areas, published={rebuilt}");
				if (_active != active || active.Token.IsCancellationRequested || Ground != ground)
					return;
				if (!rebuilt)
				{
					_groundFailures++;
					return;
				}
				if (!ReferenceEquals(ground.ColliderBaseline(CurrentKey), current))
					return;
				_groundRetry = false;
				_groundFailures = 0;
				lock (_rebuiltTilesGate)
				{
					_guardColliderBaseline = current;
					_rebuiltTiles.Clear();
				}
				OnTilesRebuilt?.Invoke(guardAreas, switched);
				var (min, max) = GroundTiles.ChangedBounds(guardAreas);
				GroundChanged?.Invoke(scene.TerritoryID, min, max);
			}
			catch (Exception ex)
			{
				if (_active == active) _groundFailures++;
				Svc.Log.Error(ex, "Ground collider update failed");
				NavigationRecording.Active?.Record("Ground rebuild failed", ex.GetType().Name);
			}
			finally
			{
				if (_active == active) _colliderRebuildRunning = false;
			}
		}
	}
}
