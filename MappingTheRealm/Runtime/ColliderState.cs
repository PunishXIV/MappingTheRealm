using System.Linq;
using System.Collections.Generic;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.IO;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal readonly record struct ColliderKey(bool BgPart, ulong Id);
internal readonly record struct ColliderSnapshot(ColliderState State, Vector3 Min, Vector3 Max)
{
	private const float SmallMove = 0.1f;

	internal (Vector2 Min, Vector2 Max) Area => (new(Min.X - 1, Min.Z - 1), new(Max.X + 1, Max.Z + 1));

	internal bool BarelyMoved(ColliderState current)
	{
		if (!ColliderState.SameStatic(State with { Position = current.Position, Rotation = current.Rotation }, current))
			return false;
		var reach = Vector3.Max(Vector3.Abs(Min - State.Position), Vector3.Abs(Max - State.Position)).Length();
		var turn = MathF.Min((State.Rotation - current.Rotation).Length(), (State.Rotation + current.Rotation).Length());
		return Vector3.Distance(State.Position, current.Position) + 2 * turn * reach <= SmallMove;
	}

	internal void Write(BinaryWriter writer, ColliderKey key)
	{
		writer.Write(key.BgPart);
		writer.Write(key.Id);
		WriteVector(writer, State.Position);
		writer.Write(State.Rotation.X);
		writer.Write(State.Rotation.Y);
		writer.Write(State.Rotation.Z);
		writer.Write(State.Rotation.W);
		WriteVector(writer, State.Scale);
		writer.Write(State.Crc);
		writer.Write(State.MaterialId);
		writer.Write(State.MaterialMask);
		writer.Write(State.Type);
		WriteVector(writer, Min);
		WriteVector(writer, Max);
	}

	internal static (ColliderKey Key, ColliderSnapshot Part) Read(BinaryReader reader)
	{
		var key = new ColliderKey(reader.ReadBoolean(), reader.ReadUInt64());
		var position = ReadVector(reader);
		var rotation = new Quaternion(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
		var scale = ReadVector(reader);
		var state = new ColliderState(position, rotation, scale, reader.ReadUInt32(), reader.ReadUInt64(), reader.ReadUInt64(), reader.ReadInt32());
		return (key, new(state, ReadVector(reader), ReadVector(reader)));
	}

	private static void WriteVector(BinaryWriter writer, Vector3 value)
	{
		writer.Write(value.X);
		writer.Write(value.Y);
		writer.Write(value.Z);
	}

	private static Vector3 ReadVector(BinaryReader reader) => new(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());

	internal static List<(Vector2 Min, Vector2 Max)> JumpAreas(List<(Vector2 Min, Vector2 Max)> areas,
		IReadOnlyDictionary<ColliderKey, ColliderSnapshot> before, Dictionary<ColliderKey, ColliderSnapshot> after, ICollection<uint> arenas)
	{
		var walls = new List<(Vector2 Min, Vector2 Max)>();
		foreach (var (key, wall) in after)
			if (!key.BgPart && arenas.Contains((uint)(key.Id >> 32)) && !before.ContainsKey(key))
				walls.Add(wall.Area);
		return walls.Count == 0 ? areas : areas.Except(walls).ToList();
	}
}

internal readonly record struct ColliderState(Vector3 Position, Quaternion Rotation, Vector3 Scale, uint Crc, ulong MaterialId, ulong MaterialMask, int Type)
{
	internal static bool SameStatic(ColliderState a, ColliderState b) => Same(a, b, 0.01f, 0.001f, 0.001f);

	internal static bool OnlyMoved(ColliderState saved, ColliderState current) =>
		SameStatic(saved with { Position = current.Position, Rotation = current.Rotation }, current);

	internal static bool Same(ColliderState a, ColliderState b, float position, float rotation, float scale)
	{
		if (a.Crc != b.Crc || a.MaterialId != b.MaterialId || a.MaterialMask != b.MaterialMask || a.Type != b.Type ||
			GroundRoutes.VectorDiffers(a.Position, b.Position, position) || GroundRoutes.VectorDiffers(a.Scale, b.Scale, scale))
			return false;
		var direct = MathF.Abs(a.Rotation.X - b.Rotation.X) <= rotation && MathF.Abs(a.Rotation.Y - b.Rotation.Y) <= rotation &&
			MathF.Abs(a.Rotation.Z - b.Rotation.Z) <= rotation && MathF.Abs(a.Rotation.W - b.Rotation.W) <= rotation;
		var negated = MathF.Abs(a.Rotation.X + b.Rotation.X) <= rotation && MathF.Abs(a.Rotation.Y + b.Rotation.Y) <= rotation &&
			MathF.Abs(a.Rotation.Z + b.Rotation.Z) <= rotation && MathF.Abs(a.Rotation.W + b.Rotation.W) <= rotation;
		return direct || negated;
	}
}
