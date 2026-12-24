using System;
using System.Collections.Generic;
using System.Numerics;
using MappingTheRealm.Runtime;

namespace MappingTheRealm.Navigation.Terrain;

public sealed class GroundSteering
{
	private readonly Steering _steering = new(new SteeringSettings());
	private int _index;
	private int _routeOffset;

	public void Reset(Vector3 anchor, IReadOnlyList<Vector3> remaining, Vector3 position, double now)
	{
		var route = new Vector3[remaining.Count + 1];
		route[0] = anchor;
		for (var i = 0; i < remaining.Count; ++i)
			route[i + 1] = remaining[i];
		ResetAnchored(route, position, now);
	}

	internal void ResetAnchored(Vector3[] route, Vector3 position, double now)
	{
		_steering.AdoptRoute(route, 0, position, now);
		_index = 1;
		_routeOffset = 0;
	}

	internal void ResumeAt(int targetIndex, Vector3 position, double now)
	{
		_steering.RestartLeg(targetIndex, position, now);
		_index = targetIndex;
	}

	public (int Passed, Vector3 Aim) Update(Vector3 position, double now)
	{
		var output = _steering.Update(position, now);
		if (output.State != SteerState.Moving && _steering.Route.Count > 0)
		{
			if (output.Index == 0)
			{
				_steering.AdoptRoute([position, output.Target], _steering.ArrivalTolerance, position, now);
				_routeOffset = -1;
			}
			else
				_steering.RestartLeg(output.Index, position, now);
			output = _steering.Update(position, now);
		}
		var index = _routeOffset + output.Index;
		var passed = Math.Max(0, index - _index);
		_index = index;
		var aim = output.State == SteerState.Moving && output.Direction != Vector2.Zero
			? new Vector3(position.X + output.Direction.X, output.Target.Y, position.Z + output.Direction.Y)
			: output.Target;
		return (passed, aim);
	}
}
