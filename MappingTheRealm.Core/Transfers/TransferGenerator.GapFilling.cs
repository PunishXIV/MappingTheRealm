using System.Numerics;
using System.Diagnostics;
using MappingTheRealm.Ground;

namespace MappingTheRealm.Transfers;

public sealed partial class TransferGenerator
{
    public TileTransfers GenerateExtended(NavTile tile, IReadOnlyList<NavTile> neighbours, double seamHeightTolerance,
        GapFillState state, CancellationToken cancel = default) => GenerateExtended(tile, neighbours, seamHeightTolerance, state, null, cancel);

    public TileTransfers GenerateExtended(NavTile tile, IReadOnlyList<NavTile> neighbours, double seamHeightTolerance,
        GapFillState state, bool[]? takeoffMask, CancellationToken cancel = default)
    {
        if (takeoffMask is not null && takeoffMask.Length != tile.PolyCount)
            throw new ArgumentException("Takeoff mask length must match the tile's polygon count", nameof(takeoffMask));
        var profile = BuildProfile.Current;
        var lap = profile is null ? 0 : Stopwatch.GetTimestamp();
        if (profile is not null) profile.Phase = BuildProfile.Stage.ExtendedSetup;
        ArgumentNullException.ThrowIfNull(state);
        NavTile[] tiles = [tile, .. neighbours];
        var world = cachedWorld ?? (neighbours.Count == 0 ? NavWorld.Unlinked(tile) : NavWorld.WithSeams(tiles, TileLinker.Link(tiles, seamHeightTolerance)));
        var locator = cachedLocator ?? new PointLocator(world);
        var edges = new List<Edge>();
        var bounds = new Bounds[tiles.Length][];
        var extendedTargets = new List<long>();
        var extendedReach = SprintReach(-JumpDownLimit);
        for (var t = 0; t < tiles.Length; t++)
        {
            var mesh = tiles[t];
            bounds[t] = new Bounds[mesh.PolyCount];
            for (var p = 0; p < mesh.PolyCount; p++)
            {
                float minX = float.MaxValue, maxX = float.MinValue, minZ = float.MaxValue, maxZ = float.MinValue;
                var centre = Vector2.Zero;
                var n = mesh.EdgeCount(p);
                for (var e = 0; e < n; e++)
                {
                    var kind = mesh.EdgeKinds[mesh.PolyStart[p] + e];
                    int va = mesh.VertexOf(p, e), vb = mesh.VertexOf(p, e + 1);
                    var (a, b) = (new Vector3(mesh.X[va], mesh.Y[va], mesh.Z[va]), new Vector3(mesh.X[vb], mesh.Y[vb], mesh.Z[vb]));
                    (minX, maxX, minZ, maxZ) = (MathF.Min(minX, a.X), MathF.Max(maxX, a.X), MathF.Min(minZ, a.Z), MathF.Max(maxZ, a.Z));
                    centre += new Vector2(a.X, a.Z) / n;
                    var along = new Vector2(b.X - a.X, b.Z - a.Z);
                    if (t == 0 && (takeoffMask is null || takeoffMask[p]) && kind is EdgeKind.Ledge or EdgeKind.StepUp or EdgeKind.Wall && along.Length() >= 1e-3f)
                        edges.Add(new(p, kind, a, b, new Vector2(along.Y, -along.X) / along.Length()));
                }
                var box = bounds[t][p] = new(minX, maxX, minZ, maxZ, mesh.PolyMinY[p], mesh.PolyMaxY[p], centre);
                if (t == 0 || (box.MaxX > tile.BoundsMin.X - extendedReach && box.MinX < tile.BoundsMax.X + extendedReach
                    && box.MaxZ > tile.BoundsMin.Z - extendedReach && box.MinZ < tile.BoundsMax.Z + extendedReach))
                    extendedTargets.Add(PolyRef.Make(t, p));
            }
        }
        return CompleteExtended(world, locator, edges, extendedTargets, bounds, extendedReach,
            state, takeoffMask is not null, lap, cancel);
    }

    private TileTransfers CompleteExtended(NavWorld world, PointLocator locator, List<Edge> edges, List<long> extendedTargets,
        Bounds[][] bounds, float extendedReach, GapFillState state, bool retryFailedNormal, long lap, CancellationToken cancel,
        TileTransfers? initialPrune = null)
    {
        var profile = BuildProfile.Current;
        var component = world.PolygonComponents.Pieces;
        var combined = initialPrune != null;
        if (combined)
        {
            foreach (var key in stallChecks) held.Remove(key);
        }
        else
            held.Clear();
        stallChecks.Clear();
        extendedHeld.Clear();
        extendedGapFill.Clear();
        GapFillBudgetHit = state.NormalBudgetHit;
        GapFillAdded = state.GapFillAdded;
        GapFillAlreadyConnected = 0;
        var items = combined ? state.Items : [.. state.Items];
        var linked = combined ? state.Linked : [.. state.Linked];
        var attempted = combined ? state.Attempted : [.. state.Attempted];
        var graph = new PieceGraph(component, linked);
        profile?.Lap(ref lap, BuildProfile.Stage.ExtendedGap);
        var (extendedCalls, extendedPairs, beyond, connected) = GapFillPass(world, locator, edges, extendedTargets, bounds, component, items,
            linked, state.NormalPairs, attempted, Reach(-JumpDownLimit), true, ExtendedGapFillBudget, cancel, graph,
            retryFailedNormal: retryFailedNormal);
        GapFillAlreadyConnected = connected;
        var beforeSprint = GapFillAdded;
        if (profile is not null) { profile.Calls[(int)BuildProfile.Stage.ExtendedGap] += extendedCalls; profile.Pairs[(int)BuildProfile.Stage.ExtendedGap] += extendedPairs; profile.Kept[(int)BuildProfile.Stage.ExtendedGap] += beforeSprint - state.GapFillAdded; profile.Lap(ref lap, BuildProfile.Stage.Sprint); }
        var (sprintCalls, sprintPairs, _, _) = GapFillPass(world, locator, edges, extendedTargets, bounds, component, items,
            linked, state.NormalPairs, attempted, extendedReach, true, SprintGapFillBudget, cancel, graph, sprintOnly: true);
        if (profile is not null) { profile.Calls[(int)BuildProfile.Stage.Sprint] += sprintCalls; profile.Pairs[(int)BuildProfile.Stage.Sprint] += sprintPairs; profile.Kept[(int)BuildProfile.Stage.Sprint] += GapFillAdded - beforeSprint; profile.Lap(ref lap, BuildProfile.Stage.ExtendedPrune); }
        if (extendedCalls > 0 || sprintPairs > 0)
            Console.WriteLine($"gap-fill tile {world.Tiles[0].Id}: normal {state.NormalCalls}/{GapFillBudget} calls, {state.GapFillAdded} added; " +
                $"extended {extendedCalls}/{ExtendedGapFillBudget} calls of {extendedPairs} pairs " +
                $"({beyond} beyond the cap, {extendedPairs - beyond} untried, {connected} already connected), {beforeSprint - state.GapFillAdded} added; " +
                $"sprint {sprintCalls}/{SprintGapFillBudget} calls of {sprintPairs} pairs, {GapFillAdded - beforeSprint} added");
        var result = initialPrune != null && GapFillAdded == 0 ? initialPrune : Prune(world, locator, items, cancel);
        profile?.Lap(ref lap, BuildProfile.Stage.Count);
        return result;
    }

    private (int Calls, int Pairs, int Beyond, int Connected) GapFillPass(NavWorld world, PointLocator locator, List<Edge> edges, List<long> targets, Bounds[][] bounds,
        int[][] component, List<(int, Vector3, Vector3, long, Vector2, TransferKind, float, float)> items,
        HashSet<(int, int)> linked, Dictionary<(int, int), GapPair> normalPairs, HashSet<(int, int)> attempted,
        float maxReach, bool useExtended, int budget, CancellationToken cancel, PieceGraph? graph = null, bool sprintOnly = false,
        bool retryFailedNormal = false)
    {
        var pairs = new Dictionary<(int, int), GapPair>();
        var withinCap = useExtended && !sprintOnly ? new HashSet<(int, int)>() : null;
        for (var edgeIndex = 0; edgeIndex < edges.Count; edgeIndex++)
        {
            var edge = edges[edgeIndex];
            var source = component[0][edge.Poly];
            var a = new Vector2(edge.A.X, edge.A.Z);
            var b = new Vector2(edge.B.X, edge.B.Z);
            var low = MathF.Min(edge.A.Y, edge.B.Y);
            var high = MathF.Max(edge.A.Y, edge.B.Y);
            foreach (var target in targets)
            {
                var t = PolyRef.Tile(target);
                var q = PolyRef.Poly(target);
                var dest = component[t][q];
                if (source == dest)
                    continue;
                ref readonly var box = ref bounds[t][q];
                if (box.MaxY < low - JumpDownLimit || box.MinY > high + JumpUpLimit + HeightSlack)
                    continue;
                if (MathF.Min(a.X, b.X) > box.MaxX + maxReach || MathF.Max(a.X, b.X) < box.MinX - maxReach ||
                    MathF.Min(a.Y, b.Y) > box.MaxZ + maxReach || MathF.Max(a.Y, b.Y) < box.MinZ - maxReach)
                    continue;
                if (linked.Contains((source, dest)))
                    continue;
                var (near, height, sourceY, distance) = NearestBoundary(edge.A, edge.B, world.Tiles[t], q);
                var rise = height - sourceY;
                if (rise > JumpUpLimit + HeightSlack || sprintOnly && rise < -JumpDownLimit)
                    continue;
                var key = (source, dest);
                if (useExtended && !sprintOnly && distance <= MaxReach)
                {
                    withinCap!.Add(key);
                    continue;
                }
                if (distance > maxReach || distance > (sprintOnly ? SprintReach(rise) : Reach(rise)))
                    continue;
                var aim = near + (box.Centre - near) * MathF.Min(1, AimInset / MathF.Max(Vector2.Distance(box.Centre, near), 1e-3f));
                var point = new Vector3(aim.X, locator.HeightAt(target, aim.X, aim.Y), aim.Y);
                if (!pairs.TryGetValue(key, out var pair))
                    pairs.Add(key, pair = new GapPair(source, dest));
                var candidates = pair.Candidates;
                var slot = candidates.Count;
                for (var i = 0; i < candidates.Count; i++)
                    if (candidates[i].TargetPoly == target)
                    {
                        slot = i;
                        break;
                    }
                if (slot < candidates.Count && candidates[slot].Distance <= distance)
                    continue;
                if (slot < candidates.Count)
                    candidates.RemoveAt(slot);
                if (candidates.Count == MaxTargets && candidates[^1].Distance <= distance)
                    continue;
                var insert = 0;
                while (insert < candidates.Count && candidates[insert].Distance <= distance)
                    insert++;
                var along = b - a;
                var edgeU = Math.Clamp(Vector2.Dot(near - a, along) / MathF.Max(along.LengthSquared(), 1e-12f), 0, 1);
                candidates.Insert(insert, new GapCandidate(edge.Poly, target, point, distance, height - sourceY,
                    edgeIndex, Vector3.Lerp(edge.A, edge.B, edgeU)));
                if (candidates.Count > MaxTargets)
                    candidates.RemoveAt(MaxTargets);
            }
        }
        List<GapPair> ordered;
        var beyond = 0;
        var connected = 0;
        if (sprintOnly)
        {
            ordered = [];
            foreach (var pair in pairs.Values)
            {
                if (graph!.Reaches(pair.Source, pair.Target))
                    continue;
                pair.ReachMargin = float.MinValue;
                foreach (var candidate in pair.Candidates)
                    pair.ReachMargin = MathF.Max(pair.ReachMargin, SprintReach(candidate.Rise) - candidate.Distance);
                ordered.Add(pair);
            }
            ordered.Sort(GapMarginOrder);
        }
        else if (useExtended)
        {
            ordered = [];
            foreach (var (key, pair) in pairs)
                if (!withinCap!.Contains(key))
                {
                    pair.ReachMargin = Reach(pair.Candidates[0].Rise) - pair.Candidates[0].Distance;
                    ordered.Add(pair);
                }
            beyond = ordered.Count;
            ordered.Sort(GapMarginOrder);
            foreach (var (key, pair) in normalPairs)
            {
                if (linked.Contains(key) || !retryFailedNormal && attempted.Contains(key))
                    continue;
                if (graph!.Reaches(pair.Source, pair.Target))
                {
                    connected++;
                    continue;
                }
                pair.ReachMargin = Reach(pair.Candidates[0].Rise) - pair.Candidates[0].Distance;
                ordered.Add(pair);
            }
            ordered.Sort(beyond, ordered.Count - beyond, GapMarginOrder);
        }
        else
        {
            ordered = new List<GapPair>(pairs.Values);
            ordered.Sort(static (a, b) =>
            {
                var upA = a.Candidates[0].Rise > 0;
                var upB = b.Candidates[0].Rise > 0;
                if (upA != upB)
                    return upA ? -1 : 1;
                var rise = b.Candidates[0].Rise.CompareTo(a.Candidates[0].Rise);
                return rise != 0 ? rise : a.Candidates[0].Distance.CompareTo(b.Candidates[0].Distance);
            });
            foreach (var pair in ordered)
                normalPairs.Add((pair.Source, pair.Target), pair);
        }
        var calls = 0;
        var retries = 0;
        var connectedLater = useExtended ? new bool[ordered.Count] : [];
        var connectedLaterCount = 0;
        for (var targetIndex = 0; targetIndex < MaxTargets; targetIndex++)
        for (var pairIndex = 0; pairIndex < ordered.Count; pairIndex++)
        {
            var pair = ordered[pairIndex];
            if (targetIndex >= pair.Candidates.Count || linked.Contains((pair.Source, pair.Target)))
                continue;
            if (useExtended && pairIndex >= beyond && graph!.Reaches(pair.Source, pair.Target))
            {
                if (!connectedLater[pairIndex])
                {
                    connectedLater[pairIndex] = true;
                    connectedLaterCount++;
                    connected++;
                }
                continue;
            }
            if (calls == budget)
            {
                GapFillBudgetHit = true;
                Console.WriteLine($"gap-fill {(useExtended ? "extended" : "normal")} budget hit tile {world.Tiles[0].Id}");
                return (calls, ordered.Count - connectedLaterCount, beyond, connected);
            }
            cancel.ThrowIfCancellationRequested();
            calls++;
            if (!useExtended)
                attempted.Add((pair.Source, pair.Target));
            var candidate = pair.Candidates[targetIndex];
            if (BuildProfile.Current is { } gapProfile)
            {
                gapProfile.SourcePoly = candidate.SourcePoly;
                if (!useExtended) gapProfile.Calls[(int)BuildProfile.Stage.NormalGap]++;
            }
            extended = useExtended;
            try
            {
                (int, Vector3, Vector3, long, Vector2, TransferKind, float, float)? kept = null;
                if (sprintOnly && targetIndex == 0 && retries < GapFillBudget
                    && normalPairs.TryGetValue((pair.Source, pair.Target), out var platforms) && platforms.SmallPlatforms)
                {
                    foreach (var option in platforms.Candidates)
                    {
                        if (kept is not null || retries == GapFillBudget) break;
                        if (option.Rise <= bodyParams.StepHeight) continue;
                        var target = option.TargetPoly;
                        var tile = world.Tiles[PolyRef.Tile(target)];
                        var p = PolyRef.Poly(target);
                        var box = bounds[PolyRef.Tile(target)][p];
                        for (var k = 0; k < tile.EdgeCount(p) && kept is null && retries < GapFillBudget; k++)
                        {
                            var v = tile.VertexOf(p, k);
                            var aim = Vector2.Lerp(new(tile.X[v], tile.Z[v]), box.Centre, 0.5f);
                            retries++;
                            kept = TryPoint(new(aim.X, locator.HeightAt(target, aim.X, aim.Y), aim.Y));
                        }
                    }
                }
                if (kept is null && useExtended && pairIndex >= beyond)
                {
                    var edge = edges[candidate.EdgeIndex];
                    var takeoff = Inside(candidate.EdgePoint, edge.Outward);
                    if (takeoff is null)
                    {
                        var box = bounds[0][edge.Poly];
                        var height = RollingSpot(candidate.EdgePoint.X, candidate.EdgePoint.Z, box.MinY, box.MaxY);
                        if (!float.IsNaN(height))
                        {
                            var rolling = candidate.EdgePoint with { Y = height };
                            if (body.Clear(rolling))
                                takeoff = rolling;
                        }
                    }
                    if (takeoff is { } from)
                    {
                        var delta = new Vector2(candidate.Target.X - from.X, candidate.Target.Z - from.Z);
                        var distance = delta.Length();
                        if (distance >= 0.3f)
                        {
                            var direction = delta / distance;
                            var triedRun = false;
                            if (sprintOnly)
                            {
                                if (Jump(ActiveReplay, locator, edge.Poly, from, direction, edge.Kind, TransferKind.SprintJump, 0, 0, true) is { } aimed
                                    && component[PolyRef.Tile(aimed.Item4)][PolyRef.Poly(aimed.Item4)] == pair.Target && Holds(aimed))
                                    kept = aimed;
                            }
                            else
                            {
                                if (edge.Kind == EdgeKind.Ledge && candidate.Target.Y - from.Y <= -MinDrop
                                    && Vector2.Dot(direction, edge.Outward) >= 0.3f
                                    && Drop(ActiveReplay, locator, edge.Poly, from, direction, aimed: true) is { } dropped
                                    && component[PolyRef.Tile(dropped.Item4)][PolyRef.Poly(dropped.Item4)] == pair.Target && Holds(dropped))
                                    kept = dropped;
                                var (replayed, last) = (0, -1f);
                                foreach (var (jumpKind, rest) in SpeedsFor(distance, candidate.Target.Y - from.Y))
                                {
                                    if (kept is not null)
                                        break;
                                    var speed = LaunchSpeed(jumpKind, rest);
                                    if (speed != last && replayed == MaxSpeeds)
                                        break;
                                    var ran = false;
                                    foreach (var back in Backs(jumpKind, edge.Kind, true))
                                    {
                                        trace.Reset();
                                        triedRun |= jumpKind == TransferKind.Jump;
                                        if (Jump(ActiveReplay, locator, edge.Poly, from, direction, edge.Kind, jumpKind, rest, back, true) is { } aimed
                                            && component[PolyRef.Tile(aimed.Item4)][PolyRef.Poly(aimed.Item4)] == pair.Target && Holds(aimed))
                                        {
                                            kept = aimed;
                                            break;
                                        }
                                        ran |= trace.HasFrames;
                                    }
                                    if (ran && speed != last)
                                        (replayed, last) = (replayed + 1, speed);
                                }
                            }
                            if (kept is null && edge.Kind == EdgeKind.Ledge && (sprintOnly || triedRun) && calls < budget)
                            {
                                var currentInset = Vector2.Dot(new(from.X - candidate.EdgePoint.X, from.Z - candidate.EdgePoint.Z), -edge.Outward);
                                foreach (var inset in Insets)
                                {
                                    if (inset >= currentInset - 1e-3f)
                                        break;
                                    var fringe = new Vector3(candidate.EdgePoint.X - edge.Outward.X * inset, candidate.EdgePoint.Y,
                                        candidate.EdgePoint.Z - edge.Outward.Y * inset);
                                    if (!body.HeldPastEdge(fringe, scratch, out var height) || !body.Clear(fringe with { Y = height }))
                                        continue;
                                    fringe.Y = height;
                                    var toward = new Vector2(candidate.Target.X - fringe.X, candidate.Target.Z - fringe.Z);
                                    if (toward.LengthSquared() >= 0.09f)
                                    {
                                        calls++;
                                        var kind = sprintOnly ? TransferKind.SprintJump : TransferKind.Jump;
                                        if (Jump(ActiveReplay, locator, edge.Poly, fringe, toward / toward.Length(), edge.Kind, kind, 0, 0, true) is { } aimed
                                            && component[PolyRef.Tile(aimed.Item4)][PolyRef.Poly(aimed.Item4)] == pair.Target && Holds(aimed))
                                            kept = aimed;
                                    }
                                    break;
                                }
                            }
                        }
                    }
                }
                else if (kept is null)
                {
                    if (BuildProfile.Current is { } measuredTarget) measuredTarget.NormalGapTarget = candidate.Target;
                    var callIndex = !useExtended && BuildProfile.Current is { } measured ? measured.JumpToCalls.Count : -1;
                    if (callIndex >= 0 && BuildProfile.Current is { } measuredCall)
                        measuredCall.CurrentJumpTo = new BuildProfile.JumpToDetail
                        {
                            CallIndex = callIndex, Target = candidate.Target, TargetPiece = pair.Target,
                            Locator = locator, Components = component
                        };
                    kept = TryPoint(candidate.Target);
                    if (callIndex >= 0 && BuildProfile.Current is { } measuredDone)
                    {
                        measuredDone.JumpToDetails.Add(measuredDone.CurrentJumpTo!);
                        measuredDone.CurrentJumpTo = null;
                    }

                    if (kept is not null && callIndex >= 0 && BuildProfile.Current is { } measuredKept)
                    {
                        var row = measuredKept.JumpToCalls[callIndex];
                        row.Kept = true;
                        row.Takeoff = kept.Value.Item2;
                        row.Landing = kept.Value.Item3;
                        measuredKept.JumpToCalls[callIndex] = row;
                    }
                    if (BuildProfile.Current is { } measuredEnd) measuredEnd.NormalGapTarget = null;
                }
                if (kept is not { } transfer)
                    continue;
                items.Add(transfer);
                if (useExtended)
                    extendedGapFill.Add((transfer.Item2, transfer.Item3, transfer.Item5, transfer.Item6, transfer.Item8));
                linked.Add((pair.Source, pair.Target));
                graph?.Add(pair.Source, pair.Target);
                GapFillAdded++;

                (int, Vector3, Vector3, long, Vector2, TransferKind, float, float)? TryPoint(Vector3 point)
                {
                    var found = JumpAcrossGap(world.Tiles[0], bounds[0], component[0], candidate.SourcePoly,
                        point, !useExtended, cancel);
                    if (found is { } jump && Simulate(ActiveReplay, jump.Plan.Kind, jump.Takeoff,
                            jump.Plan.Direction, Dt, rest: jump.Plan.Rest) is { Outcome: ReplayOutcome.Landed } replay
                        && Keep(locator, PolyRef.Poly(jump.Poly), jump.Takeoff, replay.Landing, jump.Plan.Direction, jump.Plan.Kind,
                            jump.Plan.Kind == TransferKind.WalkJump ? WalkJumpPenalty : jump.Plan.Kind == TransferKind.StandingJump
                                ? StandingJumpPenalty : JumpPenalty, jump.Plan.Rest) is { } foundKept
                        && component[PolyRef.Tile(foundKept.Item4)][PolyRef.Poly(foundKept.Item4)] == pair.Target && Holds(foundKept))
                        return foundKept;
                    return null;
                }
            }
            finally { extended = false; }
        }
        return (calls, ordered.Count - connectedLaterCount, beyond, connected);
    }
}
