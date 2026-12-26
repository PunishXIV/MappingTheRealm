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
		List<ColliderKey> Changed) Poll(SceneDefinition scene, Dictionary<ColliderKey, ColliderSnapshot> applied)
	{
		var live = Capture(scene, _spare);
		var previous = _latest;
		_spare = previous;
		_latest = live;
		var changed = new List<ColliderKey>();
		if (previous != null)
		{
			var cosmic = scene.IsCosmicExploration;
			foreach (var (key, state) in live)
				if (!IsRuntimeFurnishing(key.Id, cosmic) && (!applied.TryGetValue(key, out var appliedState) || !ColliderState.SameStatic(appliedState.State, state)) &&
					previous.TryGetValue(key, out var prior) && ColliderState.SameStatic(prior, state))
					changed.Add(key);
			foreach (var key in applied.Keys)
				if (!IsRuntimeFurnishing(key.Id, cosmic) && !live.ContainsKey(key) && !previous.ContainsKey(key))
					changed.Add(key);
		}
		return (live, previous, changed);
	}

	internal static void KeepMovingPartsAtBaseline(SceneDefinition scene, IReadOnlyDictionary<ColliderKey, ColliderSnapshot> baseline,
		Dictionary<ColliderKey, ColliderState> previous, Dictionary<ColliderKey, ColliderState> live)
	{
		for (int i = 0; i < scene.BgParts.Count; ++i)
		{
			var part = scene.BgParts[i];
			var transform = part.Transform;
			if (Hold(new(true, part.Key), ref transform))
				scene.BgParts[i] = part with { Transform = transform };
		}
		for (int i = 0; i < scene.Colliders.Count; ++i)
		{
			var collider = scene.Colliders[i];
			var transform = collider.Transform;
			if (Hold(new(false, collider.Key), ref transform))
				scene.Colliders[i] = collider with { Transform = transform };
		}

		bool Hold(ColliderKey key, ref Transform transform)
		{
			if (!previous.TryGetValue(key, out var prior) || !live.TryGetValue(key, out var current) ||
				!baseline.TryGetValue(key, out var saved) || !ColliderState.OnlyMoving(saved.State, prior, current))
				return false;
			transform.Translation = saved.State.Position;
			transform.Rotation = saved.State.Rotation;
			transform.Scale = saved.State.Scale;
			return true;
		}
	}

	internal readonly record struct AnimatedPart(ColliderState Anchor, bool Rotates)
	{
		internal bool Contains(ColliderState current) => NearAnchor(current, Anchor, Rotates);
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
	}

	internal static void Stabilize(SceneDefinition scene, Dictionary<ulong, AnimatedPart> animations)
	{
		if (animations.Count == 0) return;
		for (int i = 0; i < scene.BgParts.Count; ++i)
		{
			var part = scene.BgParts[i];
			if (!animations.TryGetValue(part.Key, out var motion)) continue;
			var current = Background(scene, part);
			var anchor = motion.Anchor;
			if (!motion.Contains(current))
			{
				animations.Remove(part.Key);
				continue;
			}
			var transform = part.Transform;
			transform.Translation = anchor.Position;
			transform.Rotation = anchor.Rotation;
			transform.Scale = anchor.Scale;
			scene.BgParts[i] = part with { Transform = transform };
		}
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
				result[new(false, coll.Key)] = State(coll.Transform, coll.Crc, coll.Material, coll.Mask, (int)coll.Type);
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
			result[key] = new(State(coll.Transform, coll.Crc, coll.Material, coll.Mask, (int)coll.Type),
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

	private static ColliderState State(Transform transform, uint crc, ulong materialId, ulong materialMask, int type)
		=> new(transform.Translation, transform.Rotation, transform.Scale, crc, materialId, materialMask, type);
}
