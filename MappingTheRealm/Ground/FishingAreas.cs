using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using Lumina;
using Lumina.Data;
using Lumina.Excel.Sheets;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.IO;
using MappingTheRealm.Scene;
using static MappingTheRealm.IO.FishingFile;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed record FishingScene(IReadOnlyDictionary<(int X, int Z), NavTile?> Meshes, byte[] State);

internal static class FishingAreas
{
    internal const float FloorTolerance = 0.3f;
    private static readonly Vector3 Below = new(FishingCast.HorizontalReach + FloorTolerance, FishingCast.RodHeight + FloorTolerance, FishingCast.HorizontalReach + FloorTolerance);
    private static readonly Vector3 Above = Below with { Y = FishingCast.MaximumHeightAboveWater + FloorTolerance };
    internal const uint CoverageId = 0;
    internal const string Unconfirmed = "Unconfirmed fishing spot";
    internal readonly record struct PlayableBoundary(Vector2 Center, Vector2 Along, Vector2 Inward,
        float HalfLength);

    internal static PlayableBoundary[] PlayableBoundaries(IReadOnlyList<SoupInput> inputs)
    {
        var boundaries = new List<PlayableBoundary>();
        foreach (var input in inputs)
        {
            var instance = input.Instance;
            var transform = instance.Transform;
            var plane = instance.Source == InstanceSource.Collider && instance.Kind == InstanceKind.PlaneOneSided &&
                instance.Material == 0x202411 && MathF.Abs(transform.M22) > 0.99f * Vector3.TransformNormal(Vector3.UnitY, transform).Length();
            if (!plane) continue;

            var center = transform.Translation;
            var along = new Vector2(transform.M11, transform.M13);
            var halfLength = along.Length();
            if (!(halfLength > 0)) continue;

            var inward = new Vector2(-along.Y, along.X) * MathF.Sign(transform.M22);
            boundaries.Add(new(new(center.X, center.Z), along / halfLength, Vector2.Normalize(inward), halfLength));
        }
        return [.. boundaries];
    }

    internal static bool IsBeyondBoundary(PlayableBoundary[] boundaries, Vector2 position)
    {
        var nearest = float.PositiveInfinity;
        var outside = false;
        foreach (var boundary in boundaries)
        {
            var offset = position - boundary.Center;
            if (MathF.Abs(Vector2.Dot(offset, boundary.Along)) > boundary.HalfLength)
                continue;

            var distance = Vector2.Dot(offset, boundary.Inward);
            if (MathF.Abs(distance) < nearest)
            {
                nearest = MathF.Abs(distance);
                outside = distance < 0;
            }
        }
        return outside;
    }

    internal static Spot[] ReadSpots(TerritoryType territory, IEnumerable<FishingSpot> rows)
    {
        var map = territory.Map.ValueNullable;
        var scale = (map?.SizeFactor ?? 0) / 100f;
        return rows.Where(s => s.TerritoryType.RowId == territory.RowId)
            .Select(s => new Spot(s.RowId, s.PlaceName.ValueNullable?.Name.ExtractText() ?? $"Spot #{s.RowId}",
                s.Item.Where(f => f.RowId != 0).Select(f => f.RowId).Distinct().ToArray(),
                scale > 0 && s.Radius > 0 && map is { } zoneMap
                    ? new MapCircle((s.X - 1024f) / scale - zoneMap.OffsetX, (s.Z - 1024f) / scale - zoneMap.OffsetY,
                        s.Radius / (10f * scale))
                    : null))
            .ToArray();
    }

    internal static Spot[] ReadMissionSpots(GameData data, TerritoryType territory)
    {
        if (territory.Map.ValueNullable is not { SizeFactor: > 0 } map ||
            data.GetExcelSheet<WKSTerritoryInfo>(EnglishData.LanguageFor(data)) is not { } territories ||
            data.GetExcelSheet<WKSMissionUnit>(EnglishData.LanguageFor(data)) is not { } missions)
            return [];

        var planet = territories.FirstOrDefault(row => row.TerritoryType.RowId == territory.RowId);
        if (planet.RowId == 0) return [];
        var scale = map.SizeFactor / 100f;
        var spots = new Dictionary<uint, Spot>();
        var ambiguous = new HashSet<uint>();
        foreach (var mission in missions)
        {
            var missionPlanet = mission.RowId switch { 0 => -1, <= 544 => 0, <= 1039 => 1, <= 1369 => 2, _ => 3 };
            if (missionPlanet != planet.Unknown5 || !mission.ClassJobCategory.Any(job => job.ValueNullable?.FSH == true) ||
                mission.PlaceName.ValueNullable is not { } place)
                continue;
            var name = place.Name.ExtractText();
            if (string.IsNullOrWhiteSpace(name)) continue;

            foreach (var objective in mission.MissionToDo.Take(3))
            {
                if (objective.ValueNullable is not { } task || task.MapMarker.RowId == 0) continue;
                if (task.MissionType != 10 && task.MapMarker.ValueNullable is { Radius: > 0 } marker)
                {
                    var area = new MapCircle((marker.X - 1024f) / scale - map.OffsetX,
                        (marker.Y - 1024f) / scale - map.OffsetY, marker.Radius / scale);
                    if (!spots.TryAdd(marker.RowId, new(marker.RowId, name, [], area)) && spots[marker.RowId].Name != name)
                        ambiguous.Add(marker.RowId);
                }
                break;
            }
        }
        return spots.Values.Where(spot => !ambiguous.Contains(spot.Id)).OrderBy(spot => spot.Id).ToArray();
    }

    internal static Spot[] ReadTerritorySpots(TerritoryType territory) => territory.TerritoryIntendedUse.RowId == 60
        ? Svc.Data.GameData is { } data ? ReadMissionSpots(data, territory) : []
        : EnglishData.Sheet<FishingSpot>() is { } rows ? ReadSpots(territory, rows) : [];

    internal static string StandLabel(Spot spot, bool missionFishing) =>
        $"{spot.Name} ({(missionFishing ? "mission map estimate" : "map estimate")})";

    internal static bool HasMissionWater(IReadOnlyList<SoupInput> inputs) => inputs.Any(IsMissionWater);

    private static bool IsMissionWater(SoupInput input) =>
        input.Instance.Source == InstanceSource.Collider && MaterialRules.IsMissionFishingWater(input.Instance.Material);

    internal static int? Update(string groundPath, uint territory, ulong sceneHash, Spot[] spots,
        IReadOnlyList<SoupInput> inputs, CancellationToken cancel, bool force = false, FishingBuildActivity? activity = null,
        FishingScene? scene = null)
    {
        var path = groundPath + "fishing";
        using var stream = GroundTiles.OpenShared(groundPath);
        var hash = SHA256.HashData(stream);
        using var ground = ZoneFile.Open(stream);
        if (ground.Header.Territory != territory || ground.Header.SceneHash != sceneHash)
            throw new InvalidDataException($"Ground cache does not match territory {territory} and its layout: {groundPath}");
        var state = scene?.State ?? [];
        if (!force && IsCurrent(path, territory, hash, spots, state))
            return null;

        var coverage = new Spot(CoverageId, Unconfirmed, [], null);
        if (spots.Length > 0 || HasMissionWater(inputs))
            Build(ground, scene, coverage, inputs, activity, cancel);
        activity?.Stage("Saving fishing areas");

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            cancel.ThrowIfCancellationRequested();
            using (var output = File.Create(temporary))
                FishingFile.Write(output, territory, hash, [.. spots, coverage], state);
            using var current = GroundTiles.OpenShared(groundPath);
            if (!SHA256.HashData(current).AsSpan().SequenceEqual(hash))
                throw new IOException($"Ground cache changed while building {Path.GetFileName(path)}.");
            using var guard = new MeshFileLock(groundPath, cancel);
            GroundTiles.Publish(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
        return coverage.Areas.Sum(t => t.Polygons.Length);
    }

    private static bool IsCurrent(string path, uint territory, byte[] hash, Spot[] spots, byte[] state)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = GroundTiles.OpenShared(path);
            var saved = FishingFile.Read(stream, territory, hash, out var savedState);
            return savedState.AsSpan().SequenceEqual(state) && saved.Length == spots.Length + 1 && saved[^1].Id == CoverageId && !spots.Where((spot, i) =>
                spot.Id != saved[i].Id || spot.Name != saved[i].Name || spot.Circle != saved[i].Circle ||
                !spot.FishItemIds.AsSpan().SequenceEqual(saved[i].FishItemIds)).Any();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return false;
        }
    }

    internal static IReadOnlyList<(int X, int Z)> Tiles(ZoneFileReader ground, FishingScene? scene) =>
        scene == null ? ground.Tiles : [.. scene.Meshes.Keys.OrderBy(tile => tile.Z).ThenBy(tile => tile.X)];

    internal static NavTile? Read(ZoneFileReader ground, FishingScene? scene, int x, int z)
    {
        if (scene != null) return scene.Meshes.GetValueOrDefault((x, z));
        return ground.TryRead(x, z, out var tile) ? tile : throw new InvalidDataException($"Cannot read fishing ground tile ({x}, {z}).");
    }

    private static void Build(ZoneFileReader ground, FishingScene? scene, Spot coverage, IReadOnlyList<SoupInput> inputs,
        FishingBuildActivity? activity, CancellationToken cancel)
    {
        var water = GroundSoupAdapter.Water(inputs, new(new(-1e9f), new(1e9f)), GroundTiles.Body, cancel);
        if (water.Count == 0) return;
        var waterBvh = new CollisionBvh(water);
        var waterBounds = new Aabb(water.Bounds.Min - Below, water.Bounds.Max + Above);
        var tiles = Tiles(ground, scene);
        activity?.Stage("Finding fishing areas", tiles.Count);
        foreach (var (x, z) in tiles)
        {
            cancel.ThrowIfCancellationRequested();
            if (Read(ground, scene, x, z) is { PolyCount: > 0 } tile)
                BuildTile(x, z, tile, coverage, waterBounds, water, waterBvh, inputs);
            activity?.Advance();
        }
    }

    private static void BuildTile(int x, int z, NavTile tile, Spot coverage, Aabb waterBounds,
        CollisionSoup water, CollisionBvh waterBvh, IReadOnlyList<SoupInput> inputs)
    {
        var bounds = new Aabb(tile.BoundsMin, tile.BoundsMax);
        if (!waterBounds.Intersects(bounds)) return;
        CollisionSoup? ground = null;
        CollisionBvh? groundBvh = null;
        List<int>? polygons = null;
        for (var p = 0; p < tile.PolyCount; p++)
        {
            var land = PolygonBounds(tile, p);
            var visitor = new WaterInRange(water, land);
            waterBvh.Overlap(new(land.Min - Above, land.Max + Below), ref visitor);
            if (!visitor.Found) continue;

            ground ??= GroundSoupAdapter.Build(inputs, bounds.Expand(FloorTolerance), GroundTiles.Body).Body;
            groundBvh ??= new(ground);
            var support = new DrySupport(ground);
            groundBvh.Overlap(land.Expand(FloorTolerance), ref support);
            if (support.Found)
                (polygons ??= []).Add(p);
        }
        if (polygons is not null)
            coverage.Areas.Add(new(x, z, [.. polygons]));
    }

    private struct WaterInRange(CollisionSoup water, Aabb land) : ITriangleVisitor
    {
        public bool Found;

        public bool Visit(int triangle)
        {
            var bounds = water.TriangleBounds[triangle];
            var x = MathF.Max(0, MathF.Max(land.Min.X - bounds.Max.X, bounds.Min.X - land.Max.X));
            var z = MathF.Max(0, MathF.Max(land.Min.Z - bounds.Max.Z, bounds.Min.Z - land.Max.Z));
            var reach = FishingCast.HorizontalReachAtHeight(land.Max.Y + FloorTolerance - bounds.Min.Y);
            Found = x * x + z * z <= reach * reach;
            return !Found;
        }
    }

    private struct DrySupport(CollisionSoup collision) : ITriangleVisitor
    {
        public bool Found;

        public bool Visit(int triangle)
        {
            var material = collision.Material[triangle];
            Found = MaterialRules.InBodySoup(material) && CanStandOn(material) &&
                (collision.Flags[triangle] & TriangleFlags.Walkable) != 0;
            return !Found;
        }
    }

    internal static bool CanStandOn(ulong material) => !MaterialRules.Swims(material) && !MaterialRules.InWaterSoup(material);

    internal static bool TryDryFloor(BodyQueries ground, ref Vector3 feet, out TriangleFlags flags)
    {
        flags = TriangleFlags.None;
        if (!ground.NearestSupport(feet, FloorTolerance, out var height)) return false;
        feet.Y = height;
        if (!ground.StandingTriangle(feet, 0.002f, out var face) || !CanStandOn(ground.Soup.Material[face])) return false;
        flags = ground.Soup.Flags[face];
        return true;
    }

    internal static bool TryHeading(BodyQueries collision, BodyQueries water, Vector3 feet, float basis,
        int headingCount, out float yaw, out int face, out Vector3 hit, Func<int, Vector3, bool>? accept = null)
    {
        for (var i = 0; i < headingCount; i++)
        {
            yaw = basis + (i % 2 == 0 ? -(i / 2) : (i + 1) / 2) * MathF.Tau / headingCount;
            var (sin, cos) = MathF.SinCos(yaw);
            if (FishingCast.TryHit(collision, water, feet, new(sin, 0, cos), out hit, out face) &&
                (accept is null || accept(face, hit)))
                return true;
        }
        yaw = default;
        face = -1;
        hit = default;
        return false;
    }

    internal static Aabb PolygonBounds(NavTile tile, int p)
    {
        var bounds = Aabb.Empty;
        for (var i = 0; i < tile.EdgeCount(p); i++)
            bounds = bounds.Encapsulate(Vertex(tile, p, i));
        return new(bounds.Min with { Y = tile.PolyMinY[p] }, bounds.Max with { Y = tile.PolyMaxY[p] });
    }

    internal static Vector3 Vertex(NavTile tile, int p, int i)
    {
        var v = tile.VertexOf(p, i);
        return new(tile.X[v], tile.Y[v], tile.Z[v]);
    }
}
