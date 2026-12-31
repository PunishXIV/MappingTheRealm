using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace MappingTheRealm.Navigation;

public readonly struct ExitBox
{
	public readonly uint Id;
	public readonly Matrix4x3 Transform;
	public readonly AABB Bounds;
	public readonly Vector3 Center;
	public readonly Vector3? Pop;
	private readonly Matrix4x4 _toLocal;
	private readonly bool _valid;

	public ExitBox(uint id, Matrix4x3 transform, Vector3? pop)
	{
		Id = id;
		Transform = transform;
		Bounds = CollisionBounds.Corners(transform, false);
		Center = transform.Row3;
		Pop = pop;
		var world = new Matrix4x4(
			transform.Row0.X, transform.Row0.Y, transform.Row0.Z, 0,
			transform.Row1.X, transform.Row1.Y, transform.Row1.Z, 0,
			transform.Row2.X, transform.Row2.Y, transform.Row2.Z, 0,
			transform.Row3.X, transform.Row3.Y, transform.Row3.Z, 1);
		_valid = Matrix4x4.Invert(world, out _toLocal);
	}

	public bool Contains(Vector3 p)
	{
		if (!_valid || p.X < Bounds.Min.X || p.Y < Bounds.Min.Y || p.Z < Bounds.Min.Z || p.X > Bounds.Max.X || p.Y > Bounds.Max.Y || p.Z > Bounds.Max.Z)
			return false;
		var l = Vector3.Transform(p, _toLocal);
		return MathF.Abs(l.X) <= 1 && MathF.Abs(l.Y) <= 1 && MathF.Abs(l.Z) <= 1;
	}

	internal bool NearBounds(Vector3 point, float tolerance) =>
		point.X >= Bounds.Min.X - tolerance && point.X <= Bounds.Max.X + tolerance &&
		point.Y >= Bounds.Min.Y - tolerance && point.Y <= Bounds.Max.Y + tolerance &&
		point.Z >= Bounds.Min.Z - tolerance && point.Z <= Bounds.Max.Z + tolerance;

	internal static int DestinationIndex(IReadOnlyList<ExitBox> exits, Vector3 destination)
	{
		var best = -1;
		var distance = float.PositiveInfinity;
		for (var i = 0; i < exits.Count; i++)
		{
			var box = exits[i];
			if (!box.NearBounds(destination, 10)) continue;
			var candidate = Vector3.DistanceSquared(destination, box.Center);
			if (candidate >= distance) continue;
			best = i;
			distance = candidate;
		}
		return best;
	}

	internal static ExitBox? UnwantedRide(IReadOnlyList<ExitBox> rides, IReadOnlyList<(Vector3 Position, bool Boards)> path, Vector3 destination,
		Func<Vector3, float?>? floor = null)
	{
		ExitBox? found = null;
		var target = destination;
		for (var i = path.Count - 1; i >= 0; --i)
		{
			if (path[i].Boards)
				target = path[i].Position;
			else if (i + 1 < path.Count)
				foreach (var box in rides)
					if (!box.NearBounds(target, 0.1f) && box.Enters(path[i].Position, path[i + 1].Position, floor))
						found = box;
		}
		return found;
	}

	public Vector3 ClosestPoint(Vector3 p, out float distance, float inset = 0)
	{
		if (!_valid)
		{
			distance = float.MaxValue;
			return Center;
		}
		var limit = Vector3.Max(Vector3.Zero, Vector3.One - new Vector3(inset / Transform.Row0.Length(), inset / Transform.Row1.Length(), inset / Transform.Row2.Length()));
		var l = Vector3.Clamp(Vector3.Transform(p, _toLocal), -limit, limit);
		var q = Center + l.X * Transform.Row0 + l.Y * Transform.Row1 + l.Z * Transform.Row2;
		distance = Vector3.Distance(p, q);
		return q;
	}

	internal static Vector3? Entrance(IReadOnlyList<ExitBox> exits, uint id, Vector3 arrival, Func<Vector3, Vector3?> floor)
	{
		foreach (var box in exits)
			if (box.Id == id)
				return floor(box.ClosestPoint(arrival, out _, 1)) is { } spot && box.Contains(spot) &&
					exits[DestinationIndex(exits, spot)].Id == id ? spot : null;
		return null;
	}

	public Vector2[] Footprint(float margin)
	{
		var corners = new Vector2[8];
		for (var i = 0; i < 8; ++i)
		{
			var c = Center + ((i & 1) != 0 ? 1 : -1) * Transform.Row0 + ((i & 2) != 0 ? 1 : -1) * Transform.Row1 + ((i & 4) != 0 ? 1 : -1) * Transform.Row2;
			corners[i] = new(c.X, c.Z);
		}
		Array.Sort(corners, static (a, b) => a.X != b.X ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y));
		var hull = new Vector2[16];
		var n = 0;
		for (var pass = 0; pass < 2; ++pass)
		{
			var floor = n;
			for (var k = 0; k < 8; ++k)
			{
				var p = corners[pass == 0 ? k : 7 - k];
				while (n >= floor + 2 && Cross(hull[n - 2], hull[n - 1], p) <= 1e-6f)
					--n;
				hull[n++] = p;
			}
			--n;
		}
		var ring = new Vector2[n];
		var centre = new Vector2(Center.X, Center.Z);
		for (var k = 0; k < n; ++k)
		{
			var away = hull[k] - centre;
			ring[k] = hull[k] + (away.LengthSquared() > 1e-12f ? Vector2.Normalize(away) * margin : Vector2.Zero);
		}
		return ring;

		static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
	}

	internal bool Enters(Vector3 a, Vector3 b, out float t0, out float t1) =>
		Intersects(a, b, out t0, out t1) && !Contains(a);

	internal bool Enters(Vector3 a, Vector3 b, Func<Vector3, float?>? floor)
	{
		if (Enters(a, b, out _, out _)) return true;
		if (floor == null || Contains(a) || MathF.Max(a.X, b.X) < Bounds.Min.X || MathF.Min(a.X, b.X) > Bounds.Max.X ||
			MathF.Max(a.Z, b.Z) < Bounds.Min.Z || MathF.Min(a.Z, b.Z) > Bounds.Max.Z)
			return false;
		var steps = (int)MathF.Ceiling(Vector2.Distance(new(a.X, a.Z), new(b.X, b.Z)) / 0.1f);
		var last = a;
		for (var i = 1; i < steps; ++i)
		{
			var p = Vector3.Lerp(a, b, (float)i / steps) with { Y = last.Y };
			if (floor(p) is { } height) p.Y = height;
			if (Intersects(last, p, out _, out _)) return true;
			last = p;
		}
		return false;
	}

	public bool Intersects(Vector3 a, Vector3 b, out float t0, out float t1)
	{
		t0 = 0;
		t1 = 1;
		if (!_valid)
			return false;
		var min = Vector3.Min(a, b);
		var max = Vector3.Max(a, b);
		if (max.X < Bounds.Min.X || max.Y < Bounds.Min.Y || max.Z < Bounds.Min.Z || min.X > Bounds.Max.X || min.Y > Bounds.Max.Y || min.Z > Bounds.Max.Z)
			return false;
		var la = Vector3.Transform(a, _toLocal);
		var d = Vector3.Transform(b, _toLocal) - la;
		for (var axis = 0; axis < 3; ++axis)
		{
			var o = la[axis];
			var v = d[axis];
			if (MathF.Abs(v) < 1e-9f)
			{
				if (MathF.Abs(o) > 1)
					return false;
				continue;
			}
			var first = (-1 - o) / v;
			var last = (1 - o) / v;
			if (first > last)
				(first, last) = (last, first);
			t0 = MathF.Max(t0, first);
			t1 = MathF.Min(t1, last);
			if (t0 > t1)
				return false;
		}
		return true;
	}
}
