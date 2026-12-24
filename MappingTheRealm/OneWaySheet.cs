using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using System;
using System.Numerics;

namespace MappingTheRealm.Navigation;

public readonly struct OneWaySheet
{
	public readonly Matrix4x3 Transform;
	public readonly Vector3 Center;
	public readonly Vector3 Normal;
	public readonly AABB Bounds;
	private const float CeilingClearance = FlightMapSettings.DefaultAgentHeight + 0.02f;
	private bool IsCeiling => Normal == -Vector3.UnitY;

	public OneWaySheet(Matrix4x3 transform)
	{
		Transform = transform;
		Center = transform.Row3;
		var a = transform.TransformCoordinate(new(-1, +1, 0));
		var b = transform.TransformCoordinate(new(-1, -1, 0));
		var c = transform.TransformCoordinate(new(+1, -1, 0));
		var n = Vector3.Cross(b - a, c - a);
		Normal = n.LengthSquared() > 0 ? Vector3.Normalize(n) : default;
		if (Vector3.DistanceSquared(Normal, -Vector3.UnitY) < 1e-12f)
			Normal = -Vector3.UnitY;
		var extent = Vector3.Abs(transform.Row0) + Vector3.Abs(transform.Row1);
		Bounds = new() { Min = Center - extent, Max = Center + extent };
		if (IsCeiling)
			Bounds.Min.Y -= CeilingClearance;
	}

	public bool Blocks(Vector3 a, Vector3 b)
	{
		var d = b - a;
		if (Vector3.Dot(d, Normal) >= 0)
			return false;
		var sa = Vector3.Dot(a - Center, Normal);
		var sb = Vector3.Dot(b - Center, Normal);
		if (IsCeiling && sa >= 0)
		{
			sa = MathF.Max(0, sa - CeilingClearance);
			sb -= CeilingClearance;
		}
		if (sa < 0 || sb >= 0)
			return false;
		var min = Vector3.Min(a, b);
		var max = Vector3.Max(a, b);
		if (max.X < Bounds.Min.X || max.Y < Bounds.Min.Y || max.Z < Bounds.Min.Z || min.X > Bounds.Max.X || min.Y > Bounds.Max.Y || min.Z > Bounds.Max.Z)
			return false;
		var p = a + d * (sa / (sa - sb)) - Center;
		return MathF.Abs(Vector3.Dot(p, Transform.Row0)) <= Transform.Row0.LengthSquared() &&
			MathF.Abs(Vector3.Dot(p, Transform.Row1)) <= Transform.Row1.LengthSquared();
	}
}
