using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal sealed class ColliderSurvey
{
	internal static bool IsRuntimeFurnishing(ulong id, bool cosmic) =>
		id >= 0xFE00_0000_0000_0000UL && !(cosmic && IsProgressGroup(id));

	internal static bool IsProgressGroup(ulong id) => TileReuse.IsCosmicProgressGroup(id);

	private Dictionary<ColliderKey, ColliderState>? _latest;
	private Dictionary<ColliderKey, ColliderState>? _spare;
	private readonly Dictionary<ulong, (ColliderState Origin, float Excursion)> _verticalMotion = [];

	private SceneDefinition? _unused;

	internal void Reset()
	{
		_latest = _spare = null;
		_verticalMotion.Clear();
		_unused = null;
	}

	internal SceneDefinition TakeScene()
	{
		var scene = _unused;
		_unused = null;
		return scene ?? new();
	}

	internal void Recycle(SceneDefinition scene)
	{
		scene.ClearCapture();
		_unused = scene;
	}

	internal (Dictionary<ColliderKey, ColliderState> Live, Dictionary<ColliderKey, ColliderState>? Previous,
		List<ColliderKey> Changed, HashSet<ColliderKey> Unsettled) Poll(SceneDefinition scene,
		Dictionary<ColliderKey, ColliderSnapshot> applied, double? seconds)
	{
		var live = Capture(scene, _spare);
		var previous = _latest;
		_spare = previous;
		_latest = live;
		var changed = new List<ColliderKey>();
		var unsettled = new HashSet<ColliderKey>();
		if (previous != null)
		{
			var cosmic = scene.IsCosmicExploration;
			foreach (var (key, state) in live)
			{
				var known = applied.TryGetValue(key, out var appliedState);
				if (IsRuntimeFurnishing(key.Id, cosmic) || known && ColliderState.SameStatic(appliedState.State, state))
					continue;
				if (!known && !key.BgPart || previous.TryGetValue(key, out var prior) && Rests(prior, state, seconds))
					changed.Add(key);
				else
					unsettled.Add(key);
			}
			foreach (var key in applied.Keys)
				if (!IsRuntimeFurnishing(key.Id, cosmic) && !live.ContainsKey(key))
					changed.Add(key);
		}
		return (live, previous, changed, unsettled);
	}

	private static bool Rests(ColliderState prior, ColliderState current, double? seconds) => seconds is { } gap
		? gap is >= 0.09 and <= 3 && !Moving(prior, current)
		: ColliderState.SameStatic(prior, current);

	internal static void KeepMovingPartsAtBaseline(SceneDefinition scene, IReadOnlyDictionary<ColliderKey, ColliderSnapshot> baseline,
		HashSet<ColliderKey> unsettled) =>
		Hold(scene, baseline, (key, saved, current) => unsettled.Contains(key) && ColliderState.OnlyMoved(saved.State, current));

	internal static void HoldSmallMoves(SceneDefinition scene, IReadOnlyDictionary<ColliderKey, ColliderSnapshot> known)
	{
		var cosmic = scene.IsCosmicExploration;
		Hold(scene, known, (key, saved, current) =>
			saved.State != current && !IsRuntimeFurnishing(key.Id, cosmic) && saved.BarelyMoved(current));
	}

	private static void Hold(SceneDefinition scene,
		IReadOnlyDictionary<ColliderKey, ColliderSnapshot> known, Func<ColliderKey, ColliderSnapshot, ColliderState, bool> hold)
	{
		for (int i = 0; i < scene.BgParts.Count; ++i)
		{
			var part = scene.BgParts[i];
			var transform = part.Transform;
			if (Held(new(true, part.Key), Background(scene, part), ref transform))
				scene.BgParts[i] = part with { Transform = transform };
		}
		for (int i = 0; i < scene.Colliders.Count; ++i)
		{
			var collider = scene.Colliders[i];
			var transform = collider.Transform;
			if (collider.Included && Held(new(false, collider.Key), State(collider), ref transform))
				scene.Colliders[i] = collider with { Transform = transform };
		}

		bool Held(ColliderKey key, ColliderState current, ref Transform transform)
		{
			if (!known.TryGetValue(key, out var saved) || !hold(key, saved, current))
				return false;
			transform.Translation = saved.State.Position;
			transform.Rotation = saved.State.Rotation;
			transform.Scale = saved.State.Scale;
			return true;
		}
	}

	internal readonly record struct AnimatedPart(ColliderState Anchor, bool Rotates, bool Endless = false)
	{
		internal bool Contains(ColliderState current) => Endless || NearAnchor(current, Anchor, Rotates);

		internal Transform Place(Transform transform)
		{
			transform.Translation = Anchor.Position;
			transform.Rotation = Anchor.Rotation;
			transform.Scale = Anchor.Scale;
			return transform;
		}
	}

	internal static Dictionary<ulong, AnimatedPart> EndlessParts(SceneDefinition file, Dictionary<ColliderKey, ColliderSnapshot>? saved)
	{
		var result = new Dictionary<ulong, AnimatedPart>();
		foreach (var part in file.BgParts)
			if (part.Moving) Add(new(true, part.Key), Background(file, part));
		foreach (var box in file.Colliders)
			if (box.Moving) Add(new(false, box.Key), State(box));
		return result;

		void Add(ColliderKey key, ColliderState pose) =>
			result[key.Id] = new(saved != null && saved.TryGetValue(key, out var prior) ? prior.State : pose, false, true);
	}

	internal static bool PartsMoved(SceneDefinition scene, Dictionary<ColliderKey, ColliderSnapshot> saved)
	{
		foreach (var part in scene.BgParts)
			if (!part.Analytic && part.Key < 0xFE00_0000_0000_0000UL &&
				saved.TryGetValue(new(true, part.Key), out var prior) && !ColliderState.SameStatic(Background(scene, part), prior.State))
				return true;
		return false;
	}

	internal static Dictionary<ulong, AnimatedPart> AnimatedParts(SceneDefinition first, SceneDefinition middle,
		SceneDefinition last, Dictionary<ColliderKey, ColliderSnapshot>? saved)
	{
		var start = Capture(first);
		var mid = Capture(middle);
		var result = new Dictionary<ulong, AnimatedPart>();
		foreach (var part in last.BgParts)
		{
			var key = new ColliderKey(true, part.Key);
			if (part.Analytic || part.Key >= 0xFE00_0000_0000_0000UL ||
				!start.TryGetValue(key, out var a) || !mid.TryGetValue(key, out var b)) continue;
			var c = Background(last, part);
			var rotates = Rotated(a, b) && Rotated(b, c);
			if (!NearAnchor(a, b, rotates) || !NearAnchor(b, c, rotates) || !Moving(a, b) || !Moving(b, c)) continue;
			var anchor = saved != null && saved.TryGetValue(key, out var prior) && NearAnchor(c, prior.State, rotates)
				? prior.State : c;
			result[part.Key] = new(anchor, rotates);
		}
		return result;

		static bool Rotated(ColliderState a, ColliderState b) => !ColliderState.SameStatic(a with { Rotation = b.Rotation }, a);
	}

	private static bool Moving(ColliderState a, ColliderState b) => !ColliderState.Same(a, b, 0.0001f, 0.0001f, 0.00001f);

	private static bool NearAnchor(ColliderState a, ColliderState b, bool rotates) =>
		MathF.Abs(a.Position.Y - b.Position.Y) <= 1.01f &&
		ColliderState.Same(a with { Position = a.Position with { Y = b.Position.Y }, Rotation = rotates ? b.Rotation : a.Rotation },
			b, 0.01f, 0.001f, 0.05f);

	internal static bool ReturnedToPose(ColliderState origin, float excursion, ColliderState current) =>
		excursion > 0.1f && NearAnchor(current, origin, false) &&
		MathF.Abs(current.Position.Y - origin.Position.Y) <= 0.05f;

	internal void StabilizePolledScene(SceneDefinition scene, Dictionary<ulong, AnimatedPart> animations,
		IReadOnlyDictionary<ColliderKey, ColliderSnapshot> applied)
	{
		if (_latest != null)
			foreach (var part in scene.BgParts)
			{
				var key = new ColliderKey(true, part.Key);
				if (part.Analytic || part.Key >= 0xFE00_0000_0000_0000UL || animations.ContainsKey(part.Key) || scene.RaisedDoorLeaves.ContainsKey(part.Key) ||
					!_latest.TryGetValue(key, out var prior) ||
					MathF.Abs(prior.Position.Y - part.Transform.Translation.Y) < 0.01f)
					continue;
				var current = Background(scene, part);
				if (!NearAnchor(current, prior, false))
				{
					_verticalMotion.Remove(part.Key);
					continue;
				}
				if (!_verticalMotion.TryGetValue(part.Key, out var motion) || !NearAnchor(current, motion.Origin, false))
				{
					motion = (applied.TryGetValue(key, out var saved) &&
						NearAnchor(prior, saved.State, false) && NearAnchor(current, saved.State, false) ? saved.State : prior, 0);
				}
				var excursion = MathF.Max(motion.Excursion,
					MathF.Max(MathF.Abs(prior.Position.Y - motion.Origin.Position.Y),
						MathF.Abs(current.Position.Y - motion.Origin.Position.Y)));
				if (ReturnedToPose(motion.Origin, excursion, current))
				{
					animations.Add(part.Key, new(motion.Origin, false));
					_verticalMotion.Remove(part.Key);
				}
				else
					_verticalMotion[part.Key] = (motion.Origin, excursion);
			}
		Stabilize(scene, animations);
		HoldSmallMoves(scene, applied);
	}

	internal static void Stabilize(SceneDefinition scene, Dictionary<ulong, AnimatedPart> animations)
	{
		if (animations.Count == 0) return;
		for (int i = 0; i < scene.BgParts.Count; ++i)
		{
			var part = scene.BgParts[i];
			if (!animations.TryGetValue(part.Key, out var motion)) continue;
			if (!motion.Contains(Background(scene, part)))
			{
				animations.Remove(part.Key);
				continue;
			}
			scene.BgParts[i] = part with { Transform = motion.Place(part.Transform), Moving = true };
		}
		for (int i = 0; i < scene.Colliders.Count; ++i)
			if (animations.TryGetValue(scene.Colliders[i].Key, out var motion) && motion.Endless)
				scene.Colliders[i] = scene.Colliders[i] with { Transform = motion.Place(scene.Colliders[i].Transform), Moving = true };
	}

	internal static Dictionary<ColliderKey, ColliderState> Capture(SceneDefinition scene,
		Dictionary<ColliderKey, ColliderState>? buffer = null)
	{
		var result = buffer ?? new Dictionary<ColliderKey, ColliderState>(scene.BgParts.Count + scene.Colliders.Count);
		result.Clear();
		foreach (var part in scene.BgParts)
			result[new(true, part.Key)] = Background(scene, part);
		foreach (var coll in scene.Colliders)
			if (coll.Included)
				result[new(false, coll.Key)] = State(coll);
		return result;
	}

	internal static ColliderState Background(SceneDefinition scene, in BackgroundPart part)
	{
		var crc = part.Analytic && scene.AnalyticShapes.TryGetValue(part.Crc, out var shape)
			? AnalyticShapeHash(shape.Transform, shape.Min, shape.Max) : part.Crc;
		return State(part.Transform, crc, part.Material, part.Mask, part.Analytic ? 1 : 0);
	}

	internal static Dictionary<ColliderKey, ColliderSnapshot> Snapshot(SceneDefinition scene, SceneExtractor extractor)
	{
		var result = new Dictionary<ColliderKey, ColliderSnapshot>(scene.BgParts.Count + scene.Colliders.Count);
		foreach (var part in scene.BgParts)
		{
			var key = new ColliderKey(true, part.Key);
			var info = extractor.ExtractBgPartInfo(scene, part.Key, part.Transform, part.Crc, part.Analytic);
			result[key] = new(Background(scene, part),
				info.path.Length > 0 ? info.bounds.Min : part.Transform.Translation,
				info.path.Length > 0 ? info.bounds.Max : part.Transform.Translation);
		}
		foreach (var coll in scene.Colliders)
		{
			if (!coll.Included)
				continue;
			var key = new ColliderKey(false, coll.Key);
			var info = extractor.ExtractColliderInfo(scene, coll.Key, coll.Transform, coll.Crc, coll.Type);
			result[key] = new(State(coll),
				info.path.Length > 0 ? info.bounds.Min : coll.Transform.Translation,
				info.path.Length > 0 ? info.bounds.Max : coll.Transform.Translation);
		}
		return result;
	}

	internal static bool SameFurnishing(ColliderState a, ColliderState b) => ColliderState.Same(a, b, 0.05f, 0.002f, 0.001f);

	private static uint AnalyticShapeHash(Transform transform, Vector3 bbMin, Vector3 bbMax)
	{
		var hash = 2166136261u;
		hash = HashFloat(hash, transform.Translation.X);
		hash = HashFloat(hash, transform.Translation.Y);
		hash = HashFloat(hash, transform.Translation.Z);
		hash = HashFloat(hash, transform.Rotation.X);
		hash = HashFloat(hash, transform.Rotation.Y);
		hash = HashFloat(hash, transform.Rotation.Z);
		hash = HashFloat(hash, transform.Rotation.W);
		hash = HashFloat(hash, transform.Scale.X);
		hash = HashFloat(hash, transform.Scale.Y);
		hash = HashFloat(hash, transform.Scale.Z);
		hash = HashFloat(hash, bbMin.X);
		hash = HashFloat(hash, bbMin.Y);
		hash = HashFloat(hash, bbMin.Z);
		hash = HashFloat(hash, bbMax.X);
		hash = HashFloat(hash, bbMax.Y);
		return HashFloat(hash, bbMax.Z);
	}

	private static uint HashFloat(uint hash, float value)
	{
		var bits = BitConverter.SingleToUInt32Bits(value);
		hash = unchecked((hash ^ (byte)bits) * 16777619u);
		hash = unchecked((hash ^ (byte)(bits >> 8)) * 16777619u);
		hash = unchecked((hash ^ (byte)(bits >> 16)) * 16777619u);
		return unchecked((hash ^ (byte)(bits >> 24)) * 16777619u);
	}

	private static ColliderState State(in LayoutCollider collider) =>
		State(collider.Transform, collider.Crc, collider.Material, collider.Mask, (int)collider.Type);

	private static ColliderState State(Transform transform, uint crc, ulong materialId, ulong materialMask, int type)
		=> new(transform.Translation, transform.Rotation, transform.Scale, crc, materialId, materialMask, type);
}
