using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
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

	private void ResetColliderTracking()
	{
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
		using var writer = new BinaryWriter(ColliderFile(cache).Open(FileMode.Create, FileAccess.Write, FileShare.None));
		writer.Write(ColliderMagic);
		writer.Write(cache.Length);
		writer.Write(cache.LastWriteTimeUtc.Ticks);
		writer.Write(colliders.Count);
		foreach (var (key, snapshot) in colliders)
			WriteSnapshot(writer, key, snapshot);
	}

	internal static void ValidateColliderFile(string path) => ReadColliderBaseline(new FileInfo(path));

	private static Dictionary<ColliderKey, ColliderSnapshot> ReadColliderBaseline(FileInfo cache)
	{
		var file = ColliderFile(cache);
		if (!file.Exists)
			throw new InvalidDataException("Collider baseline missing");
		var colliders = new Dictionary<ColliderKey, ColliderSnapshot>();
		using (var reader = new BinaryReader(file.OpenRead()))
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
				var (key, snapshot) = ReadSnapshot(reader);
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

	private static void WriteVector(BinaryWriter writer, Vector3 value)
	{
		writer.Write(value.X);
		writer.Write(value.Y);
		writer.Write(value.Z);
	}

	private static Vector3 ReadVector(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

	private static void WriteSnapshot(BinaryWriter writer, ColliderKey key, ColliderSnapshot snapshot)
	{
		writer.Write(key.BgPart);
		writer.Write(key.Id);
		WriteVector(writer, snapshot.State.Position);
		writer.Write(snapshot.State.Rotation.X);
		writer.Write(snapshot.State.Rotation.Y);
		writer.Write(snapshot.State.Rotation.Z);
		writer.Write(snapshot.State.Rotation.W);
		WriteVector(writer, snapshot.State.Scale);
		writer.Write(snapshot.State.Crc);
		writer.Write(snapshot.State.MaterialId);
		writer.Write(snapshot.State.MaterialMask);
		writer.Write(snapshot.State.Type);
		WriteVector(writer, snapshot.Min);
		WriteVector(writer, snapshot.Max);
	}

	private static (ColliderKey, ColliderSnapshot) ReadSnapshot(BinaryReader reader)
	{
		var key = new ColliderKey(reader.ReadBoolean(), reader.ReadUInt64());
		var position = ReadVector(reader);
		var rotation = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
		var scale = ReadVector(reader);
		var state = new ColliderState(position, rotation, scale, reader.ReadUInt32(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadInt32());
		return (key, new(state, ReadVector(reader), ReadVector(reader)));
	}

	private static HashSet<(int X, int Z)> ChangedTiles(Dictionary<ColliderKey, ColliderSnapshot> old, Dictionary<ColliderKey, ColliderSnapshot> current, Vector3 origin, float tileWidth, float tileHeight, int numTiles, float border)
	{
		var tiles = new HashSet<(int X, int Z)>();
		void add(ColliderSnapshot snapshot)
		{
			var x0 = Math.Max(0, (int)MathF.Floor((snapshot.Min.X - border - origin.X) / tileWidth));
			var x1 = Math.Min(numTiles - 1, (int)MathF.Floor((snapshot.Max.X + border - origin.X) / tileWidth));
			var z0 = Math.Max(0, (int)MathF.Floor((snapshot.Min.Z - border - origin.Z) / tileHeight));
			var z1 = Math.Min(numTiles - 1, (int)MathF.Floor((snapshot.Max.Z + border - origin.Z) / tileHeight));
			for (var x = x0; x <= x1; ++x)
				for (var z = z0; z <= z1; ++z)
					tiles.Add((x, z));
		}
		foreach (var key in old.Keys.Concat(current.Keys).Distinct())
		{
			var had = old.TryGetValue(key, out var before);
			var has = current.TryGetValue(key, out var after);
			if (had && has && ColliderState.SameStatic(before.State, after.State))
				continue;
			if (had)
				add(before);
			if (has)
				add(after);
		}
		return tiles;
	}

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
		if (_colliderBaseline == null || _appliedColliders == null || _colliderCache == null || Map == null || _active is not { } active || active.Progress >= 0 ||
			(_colliderRebuildRunning && !TravelTerritories.IsHousing(_colliderTerritory)) ||
			DateTime.Now < _nextColliderCheck)
			return;
		var waiting = DateTime.Now < _gateCheckUntil;
		var duty = InDuty;
		_nextColliderCheck = DateTime.Now.AddSeconds(waiting || duty ? 0.5 : 2);

		var checkAllocated = GC.GetAllocatedBytesForCurrentThread();
		var scene = _survey.TakeScene();
		scene.FillFromActiveLayout();
		if (InCutscene || scene.TerritoryID != _colliderTerritory || scene.BgParts.Count + scene.Colliders.Count == 0 && _colliderBaseline.Count > 0)
		{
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
		ApplyLayoutStates(scene);
		_survey.StabilizePolledScene(scene, animations, _appliedColliders);
		var applied = _appliedColliders;
		var (live, previous, changed) = _survey.Poll(scene, applied);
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
			if (MarkKnownFurnishing(state) || previous == null || !previous.TryGetValue(key, out var prior) || !ColliderSurvey.SameFurnishing(prior, state))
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
			if (MarkKnownFurnishing(state) || previous == null || !previous.TryGetValue(key, out var prior) || !ColliderSurvey.SameFurnishing(prior, state))
				continue;
			scene.MeshPaths.TryGetValue(coll.Crc, out var path);
			newFurnishings.Add(new(state, null, coll, null, path));
		}
		var despawned = duty && FindDespawned(applied);
		++_colliderCheckCount;
		_colliderCheckBytes += GC.GetAllocatedBytesForCurrentThread() - checkAllocated;
		var changedScene = changed.Count != 0 || newFurnishings.Count != 0 || despawned;
		var newBaseline = baseline != null && !ReferenceEquals(_guardColliderBaseline, baseline);
		if (changedScene || newBaseline)
			_groundFailures = 0;
		var reconcile = previous != null && baseline != null &&
			(newBaseline || _groundRetry && _groundFailures < 3 && Ground is { AcceptsChanges: true });
		var gateChanged = (waiting || HasDutyGates) && changed.Exists(key => !key.BgPart &&
			MappingTheRealm.Scene.MaterialRules.Conditional(live.TryGetValue(key, out var state)
				? state.MaterialId : applied[key].State.MaterialId));
		if (DateTime.Now < _nextColliderRebuild && !gateChanged && !duty || !changedScene && !reconcile)
		{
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
		if (previous != null && baseline != null)
			ColliderSurvey.KeepMovingPartsAtBaseline(scene, baseline, previous, live);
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
		var mesh = Map;
		var changeCount = changed.Count;
		var flightKey = mesh?.Volume != null && changeCount > 0 ? Path.GetFileNameWithoutExtension(_colliderCache!.Name) : null;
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
					var tiles = ChangedTiles(applied, current, origin, tileSize, tileSize, numTiles, border);
					var flight = flightKey != null && tiles.Count > 0 ? PrepareMap(scene.WithoutFurnishings(), flightKey, true, active) : null;
					return (current, tiles, guardBaseline, guardAreas, significant, bobbing, flight,
						GC.GetAllocatedBytesForCurrentThread() - workerAllocated, Stopwatch.GetElapsedTime(workerStart).TotalMilliseconds);
				}, cancel);
				if (Map != mesh || _active != active)
					return;
				if (flight != null)
				{
					Map = flight.Map;
					Query = flight.Query;
					Dive = flight.Dive;
					FlightHash = flight.Hash;
					_colliderBaseline = flight.Baseline;
				}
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
