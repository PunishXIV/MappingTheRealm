using Dalamud.Plugin.Services;
﻿using MappingTheRealm.Navigation.Movement;
using MappingTheRealm.Navigation.NavVolume;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;

namespace MappingTheRealm.Navigation;

public class FlightQuery
{
	public VoxelPathfind? VolumeQuery;
	private readonly IReadOnlyList<ExitBox> _exitRanges;
	private readonly IReadOnlyList<ExitBox> _rideRanges;

	private readonly IPluginLog log;

	public FlightQuery(TerritoryMap navmesh) : this(navmesh, Svc.Log) { }

	internal FlightQuery(TerritoryMap navmesh, IPluginLog log)
	{
		this.log = log;
		if (navmesh.Volume != null)
			VolumeQuery = new(navmesh.Volume, navmesh.VolumeLinks, navmesh.ExitRanges, navmesh.Sheets, log);
		_exitRanges = navmesh.ExitRanges;
		_rideRanges = navmesh.RideRanges;
	}

	internal bool NeedsGroundMesh(Vector3 to) => VolumeQuery is { } query && !query.Volume.FindLeafVoxel(to).empty;

	public List<Waypoint> PathfindVolume(Vector3 from, Vector3 to, bool useRaycast, CancellationToken cancel, Vector3? avoidCenter = null, float avoidRadius = 0,
		Func<Vector3, (bool Known, Vector3? Point)>? groundLanding = null, Func<Vector3, List<Vector3>, bool, int>? bodySweep = null, AvoidanceArea[]? hardAreas = null, bool airborneStart = false)
	{
		if (VolumeQuery == null)
		{
			log.Error($"Nav volume was not built");
			return [];
		}

		var startVoxel = FindNearestVolumeVoxel(from);
		var endVoxel = FindNearestVolumeVoxel(to);
		log.Debug($"[pathfind] voxel {startVoxel:X} -> {endVoxel:X}");
		if (startVoxel == VoxelMap.InvalidVoxel || endVoxel == VoxelMap.InvalidVoxel)
		{
			log.Debug($"[pathfind] [FAILED] Flight from {from} ({startVoxel:X}) to {to} ({endVoxel:X}): no empty voxel");
			return [];
		}

		var escapeFrom = from;
		if (airborneStart && bodySweep != null && !VolumeQuery.Volume.FindLeafVoxel(from).empty)
		{
			if (VolumeQuery.EscapeStart(from, startVoxel, bodySweep) is not { } reachable)
				return [];
			from = reachable;
			startVoxel = VolumeQuery.Volume.FindLeafVoxel(from).voxel;
		}
		if (bodySweep is not null && VolumeQuery.ReachableNodes(startVoxel, PocketNodes) is { Count: < PocketNodes } pocket)
		{
			var outside = VolumeQuery.FreePoints(from, pocket);
			var pick = bodySweep(escapeFrom, outside, true);
			if (pick < 0)
			{
				log.Debug($"[pathfind] [FAILED] Flight from {from}: closed pocket ({pocket.Count} nodes), no clear exit to any of {outside.Count} free points within 5 m");
				return [];
			}
			from = outside[pick];
			startVoxel = VolumeQuery.Volume.FindLeafVoxel(from).voxel;
			log.Information($"Flight start {escapeFrom} lies in a closed pocket of the flight volume ({pocket.Count} nodes); leaving it for {from}");
		}

		var landingGoal = to;
		var occupiedGoal = VolumeQuery.Volume.FindLeafVoxel(to);
		if (!occupiedGoal.empty)
		{
			var floor = groundLanding?.Invoke(to) is { Known: true } ground ? ground.Point : null;
			log.Debug($"[pathfind] ground mesh under {to}: {(floor is { } landing ? landing.ToString() : "no landing")}");
			var approach = VoxelSearch.FindClosestVoxelPoint(VolumeQuery.Volume, endVoxel, to);
			var refusal = occupiedGoal.voxel == VoxelMap.InvalidVoxel || !VolumeQuery.Volume.FindLeafVoxel(approach).empty ? "no free volume near it"
				: floor is null ? "no landable ground mesh under it"
				: Vector3.Distance(floor.Value, to) > 0.5f ? $"ground mesh at {floor.Value} is over 0.5 m away"
				: null;
			if (refusal is null && bodySweep is null)
			{
				if (approach.Y <= to.Y || approach.Y - to.Y > 1.5f || Vector2.Distance(new(approach.X, approach.Z), new(to.X, to.Z)) > 0.25f)
					refusal = $"approach {approach} is not straight above";
			}
			else if (refusal is null)
			{
				var candidates = VolumeQuery.FreePoints(floor!.Value);
				var pick = bodySweep!(floor.Value, candidates, false);
				if (pick < 0)
					refusal = $"the flight body reaches the floor from none of {candidates.Count} free volume points within 3 m";
				else
				{
					approach = candidates[pick];
					endVoxel = VolumeQuery.Volume.FindLeafVoxel(approach).voxel;
				}
			}
			if (refusal is not null)
			{
				log.Debug($"[pathfind] [FAILED] Landing at {to}: {refusal}");
				return [];
			}
			to = approach;
			log.Debug($"[pathfind] flight landing: clear approach {to} -> ground {landingGoal}");
		}

		if (VolumeQuery.IsolatedGoal(startVoxel, endVoxel) is { } enclosed)
		{
			log.Debug($"[pathfind] [FAILED] Skipping flight goal {landingGoal} in a disconnected pocket ({enclosed.Count} nodes)");
			return [];
		}

		var started = System.Diagnostics.Stopwatch.GetTimestamp();
		var voxelPath = VolumeQuery.FindPath(startVoxel, endVoxel, from, to, useRaycast, false, cancel, avoidCenter, avoidRadius, hardAreas);
		if (landingGoal != to)
			VolumeQuery.EaseDescent(voxelPath, to, landingGoal);
		if (!VolumeQuery.HasClearFlightLegs(voxelPath, endVoxel, to, cancel, out var failure))
		{
			log.Debug($"[pathfind] [FAILED] Flight from {from} ({startVoxel:X}) to {to} ({endVoxel:X}): {failure}");
			return [];
		}
		log.Information($"Flight path in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds:f3}s: {string.Join(", ", voxelPath.Select(r => r.area == WaypointKind.None ? $"{r.p}" : $"{r.area} {r.p}"))}");

		var res = FlightWaypoints.Assemble(voxelPath, escapeFrom, from, to, landingGoal, avoidCenter == null);
		if (PathCrossesExitRange(res, landingGoal))
		{
			log.Debug($"[pathfind] [FAILED] Flight path from {from} to {to} crosses an unrelated zone exit range");
			return [];
		}

		return res;
	}

	private const int PocketNodes = 256;

	public static Func<Vector3, List<Vector3>, bool, int> BodySweep(Func<MappingTheRealm.Geometry.Aabb, MappingTheRealm.Geometry.BodyQueries?> collision) =>
		(anchor, points, outward) =>
		{
			if (points.Count == 0)
				return -1;
			var (min, max) = (anchor, anchor);
			foreach (var p in points)
				(min, max) = (Vector3.Min(min, p), Vector3.Max(max, p));
			if (collision(new(min - new Vector3(1, 1, 1), max + new Vector3(1, 2.5f, 1))) is not { } body)
				return -1;
			for (var i = 0; i < points.Count; i++)
				if (outward ? body.SweepClear(anchor, points[i]) : body.SweepClear(points[i], anchor))
					return i;
			return -1;
		};

	public List<Waypoint> PathfindVolumeToExitRange(Vector3 from, Vector3 expectedCenter, uint exitId, bool useRaycast, CancellationToken cancel)
	{
		if (VolumeQuery is null || !_exitRanges.Any(exit => exit.Id == exitId))
			return [];
		var exit = _exitRanges.Where(range => range.Id == exitId).MinBy(range =>
			Vector3.DistanceSquared(range.Transform.Row3, expectedCenter));
		var startVoxel = FindNearestVolumeVoxel(from);
		if (startVoxel == VoxelMap.InvalidVoxel)
			return [];

		var goals = new List<(ulong Voxel, Vector3 Position)>();
		ReadOnlySpan<float> axis = [0f, 0.35f, -0.35f, 0.7f, -0.7f];
		ReadOnlySpan<float> heights = [0.85f, 0.6f, 0.3f, 0f, -0.3f, -0.6f, -0.85f];
		var lowerY = MathF.Min(from.Y, exit.Bounds.Min.Y) - 25f;
		foreach (var y in heights)
		foreach (var x in axis)
		foreach (var z in axis)
		{
			var point = exit.Transform.Row3 + exit.Transform.Row0 * x +
				exit.Transform.Row1 * y + exit.Transform.Row2 * z;
			if (point.Y < lowerY)
				continue;
			var voxel = VolumeQuery.Volume.FindLeafVoxel(point);
			if (voxel.empty)
				goals.Add((voxel.voxel, point));
		}
		var dryArrival = exit.Pop is { } arrival && !VolumeQuery.Volume.FindLeafVoxel(arrival).empty;
		if (dryArrival)
			goals.AddRange(FlightExits.OpenPointsBeside(VolumeQuery.Volume, exit, lowerY));
		if (goals.Count == 0)
			return [];
		goals.Sort((a, b) => Vector3.DistanceSquared(from, a.Position).CompareTo(
			Vector3.DistanceSquared(from, b.Position)));

		var route = RouteInto(goals);
		if (route.Count == 0 || !dryArrival)
			return route;
		var nearest = goals.Min(goal => Vector3.Distance(goal.Position, exit.Center));
		for (var band = FlightExits.EntryDepth; ; band *= 2)
		{
			var central = goals.FindAll(goal => Vector3.Distance(goal.Position, exit.Center) <= nearest + band);
			if (central.Count == goals.Count)
				return route;
			if (RouteInto(central) is { Count: > 0 } middle)
				return middle;
		}

		List<Waypoint> RouteInto(List<(ulong Voxel, Vector3 Position)> targets)
		{
			var path = VolumeQuery.FindPathToAny(startVoxel, from, targets, lowerY, useRaycast, cancel);
			if (path.Count == 0)
				return [];
			var goal = path[^1];
			var inside = exit.Contains(goal.p);
			if (!inside && !dryArrival)
				return [];
			if (!VolumeQuery.HasClearFlightLegs(path, goal.voxel, goal.p, cancel, out var failure))
			{
				log.Debug($"[pathfind] [FAILED] Flight path into zone gate {exitId} is not clear: {failure}");
				return [];
			}
			var result = path.Select(point => new Waypoint(point.p, point.area)).ToList();
			if (!inside)
				result.Add(new(exit.ClosestPoint(goal.p, out _, FlightExits.EntryDepth)));
			if (PathCrossesExitRange(result, goal.p, exitId))
			{
				log.Debug($"[pathfind] [FAILED] Flight path into zone gate {exitId} crosses another zone exit");
				return [];
			}
			log.Debug($"Flight path into zone gate {exitId}: {result.Count} points to {result[^1].Position}");
			return result;
		}
	}

	internal bool PathCrossesExitRange(IReadOnlyList<Waypoint> path, Vector3 destination, uint allowedExitId = 0) =>
		CrossedExitRange(path, destination, allowedExitId) is not null;

	internal ExitBox? CrossedExitRange(IReadOnlyList<Waypoint> path, Vector3 destination, uint allowedExitId = 0)
	{
		if (_exitRanges.Count == 0 || path.Count < 2)
			return null;

		var floor = (path as GroundRoute)?.Floor;
		var destinationRange = allowedExitId == 0 ? ExitBox.DestinationIndex(_exitRanges, destination) : -1;
		for (var i = 0; i + 1 < path.Count; ++i)
		{
			if (path[i].Type == WaypointKind.ClientPath)
				continue;
			for (var j = 0; j < _exitRanges.Count; ++j)
			{
				var box = _exitRanges[j];
				if ((allowedExitId != 0 ? box.Id == allowedExitId : j == destinationRange) ||
					path[i + 1].Type == WaypointKind.ClientPath && box.Pop != null && box.NearBounds(path[i + 1].Position, 5))
					continue;
				if (box.Enters(path[i].Position, path[i + 1].Position, floor))
					return box;
			}
		}
		return null;
	}

	internal ExitBox? UnwantedRide(IReadOnlyList<Waypoint> path, Vector3 destination) => _rideRanges.Count == 0 ? null :
		ExitBox.UnwantedRide(_rideRanges, [.. path.Select(static w => (w.Position, w.Type == WaypointKind.ClientPath))], destination,
			(path as GroundRoute)?.Floor);

	public ulong FindNearestVolumeVoxel(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5) => VolumeQuery != null ? VoxelSearch.FindNearestEmptyVoxel(VolumeQuery.Volume, p, new(halfExtentXZ, halfExtentY, halfExtentXZ)) : VoxelMap.InvalidVoxel;
}
