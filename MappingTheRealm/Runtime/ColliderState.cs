using MappingTheRealm.Navigation.Terrain;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation;

internal readonly record struct ColliderKey(bool BgPart, ulong Id);
internal readonly record struct ColliderSnapshot(ColliderState State, Vector3 Min, Vector3 Max);

internal readonly record struct ColliderState(Vector3 Position, Quaternion Rotation, Vector3 Scale, uint Crc, ulong MaterialId, ulong MaterialMask, int Type)
{
	internal static bool SameStatic(ColliderState a, ColliderState b) => Same(a, b, 0.01f, 0.001f, 0.001f);

	internal static bool OnlyMoving(ColliderState saved, ColliderState prior, ColliderState current) => !SameStatic(prior, current) &&
		SameStatic(prior with { Position = current.Position, Rotation = current.Rotation }, current) &&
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
