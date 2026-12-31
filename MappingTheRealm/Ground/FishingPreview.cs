using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Threading;
using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.IO;
using MappingTheRealm.Scene;
using static MappingTheRealm.Navigation.Terrain.FishingAreas;
using static MappingTheRealm.IO.FishingFile;

namespace MappingTheRealm.Navigation.Terrain;

internal static class FishingPreview
{
    private const float Spacing = 2;
    private const float UnconfirmedSpacing = 6;
    private const int Headings = 24;
    private const int ChunkShift = 2;
    private const int TilesPerChunk = 1 << ChunkShift;

    private readonly record struct Cell(int X, int Y, int Z, float Spacing);

    internal static Stand[] LoadOrBuild(string groundPath, uint territory, IReadOnlyList<SoupInput> inputs,
        MeshSnapshot? snapshot, CancellationToken cancel, out bool built, bool missionFishing = false,
        bool allowBuild = true, FishingBuildActivity? activity = null, FishingScene? scene = null)
    {
        var path = groundPath + "fishing";
        if (!File.Exists(path) && !allowBuild) { built = false; return []; }
        if (!File.Exists(path)) throw new InvalidOperationException("No ground fishing cache for this zone.");
        using var stream = GroundTiles.OpenShared(groundPath);
        var hash = SHA256.HashData(stream);
        using var ground = ZoneFile.Open(stream);
        if (ground.Header.Territory != territory)
            throw new InvalidDataException("The ground cache belongs to another territory.");
        using var index = GroundTiles.OpenShared(path);
        var areaHash = SHA256.HashData(index);
        index.Position = 0;
        var spots = FishingFile.Read(index, territory, hash, out var state);
        if (scene != null && !state.AsSpan().SequenceEqual(scene.State))
            throw new InvalidDataException("The fishing areas belong to another state of this zone.");
        built = false;
        var standPath = path + "stands";
        if (File.Exists(standPath))
        {
            try
            {
                using var saved = GroundTiles.OpenShared(standPath);
                return ReadStands(saved, areaHash);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
            }
        }

        if (!allowBuild) return [];
        var stands = Build(ground, scene, spots, inputs, snapshot, missionFishing, activity, cancel);
        activity?.Stage("Saving fishing stands");
        var temporary = standPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            cancel.ThrowIfCancellationRequested();
            using (var output = File.Create(temporary))
                WriteStands(output, areaHash, stands);
            using var current = GroundTiles.OpenShared(path);
            if (!SHA256.HashData(current).AsSpan().SequenceEqual(areaHash))
                throw new IOException("Fishing areas changed while preparing stands.");
            using var guard = new MeshFileLock(groundPath, cancel);
            GroundTiles.Publish(temporary, standPath);
        }
        finally
        {
            File.Delete(temporary);
        }
        built = true;
        return stands;
    }

    private static Stand[] Build(ZoneFileReader ground, FishingScene? scene, Spot[] spots, IReadOnlyList<SoupInput> inputs, MeshSnapshot? snapshot,
        bool missionFishing, FishingBuildActivity? activity, CancellationToken cancel)
    {
        var entries = spots.Where(spot => spot.Id != CoverageId).ToArray();
        var coverage = spots.Single(spot => spot.Id == CoverageId);
        if (coverage.Areas.Count == 0) return [];
        if (StandAccess(ground, scene, snapshot, cancel) is not { } canApproach) return [];

        var estimates = entries.Select(spot => spot with { Name = StandLabel(spot, missionFishing) }).ToArray();
        var world = new Aabb(new(-1e9f), new(1e9f));
        var namingWater = missionFishing ? null : GroundSoupAdapter.Water(inputs, world, GroundTiles.Body, cancel);
        var surfaceNames = new FishingSurfaces(namingWater, estimates, cancel);
        var chunks = coverage.Areas.GroupBy(area => (X: area.X >> ChunkShift, Z: area.Z >> ChunkShift));
        var stands = new List<Stand>();
        var verified = new HashSet<Cell>();
        var fallbackCells = new HashSet<Cell>();
        var boundaries = PlayableBoundaries(inputs);
        var densityAreas = missionFishing ? [] : entries;
        activity?.Stage("Checking fishing casts", coverage.Areas.Count);
        foreach (var chunk in chunks)
        {
            cancel.ThrowIfCancellationRequested();
            var size = GroundTiles.TileSize * TilesPerChunk;
            var reach = FishingCast.HorizontalReach + GroundTiles.Body.Radius;
            var region = new Aabb(new(chunk.Key.X * size - reach, -1e9f, chunk.Key.Z * size - reach),
                new((chunk.Key.X + 1) * size + reach, 1e9f, (chunk.Key.Z + 1) * size + reach));
            var (castSoup, waterSoup) = GroundSoupAdapter.Build(inputs, region, GroundTiles.Body, allMaterials: true);
            if (waterSoup.Count == 0)
            {
                activity?.Advance(chunk.Count());
                continue;
            }
            var floor = new CollisionSoup.Builder();
            for (var i = 0; i < castSoup.Count; i++)
                if (MaterialRules.InBodySoup(castSoup.Material[i]))
                    floor.Add(castSoup.A[i], castSoup.B[i], castSoup.C[i], castSoup.Material[i], castSoup.Instance[i], castSoup.Flags[i]);
            var support = Queries(floor.Build(GroundTiles.Body));
            var casts = Queries(castSoup);
            var water = Queries(waterSoup);
            foreach (var area in chunk)
            {
                if (FishingAreas.Read(ground, scene, area.X, area.Z) is not { } tile)
                    throw new InvalidDataException("Fishing areas refer to a missing ground tile.");
                foreach (var polygon in area.Polygons)
                {
                    cancel.ThrowIfCancellationRequested();
                    if ((uint)polygon >= tile.PolyCount)
                        throw new InvalidDataException("Fishing areas refer to a missing ground polygon.");
                    Sample(tile, polygon, densityAreas, boundaries, surfaceNames, canApproach, support, casts, water, stands, verified, fallbackCells);
                }
                activity?.Advance();
            }
        }
        return [.. stands];
    }

    private static Func<BodyQueries, Vector3, TriangleFlags, bool>? StandAccess(ZoneFileReader ground, FishingScene? scene, MeshSnapshot? snapshot, CancellationToken cancel)
    {
        var seeds = GroundMeshManager.ReadSeeds(GroundMeshManager.EmbeddedSeeds, ground.Header.Territory).Select(seed => seed.Position).ToArray();
        if (seeds.Length == 0) return null;

        var world = snapshot?.World;
        var locator = snapshot?.Locator;
        if (world == null || locator == null)
        {
            var tiles = new List<((int X, int Z) Tile, NavTile Mesh)>();
            foreach (var (x, z) in FishingAreas.Tiles(ground, scene))
            {
                cancel.ThrowIfCancellationRequested();
                if (FishingAreas.Read(ground, scene, x, z) is { PolyCount: > 0 } tile) tiles.Add(((x, z), tile));
            }
            var builder = new WorldBuilder(GroundTiles.Settings.SeamHeightTolerance);
            builder.Add(tiles);
            world = builder.World;
            locator = builder.Locator;
        }

        if (world == null || locator == null || GroundRoutes.Reachable(world, locator, seeds, jumps: false) is not { } reachable)
            return null;
        return CanApproach;

        bool CanApproach(BodyQueries body, Vector3 feet, TriangleFlags floorFlags)
        {
            if (locator.Locate(feet, FloorTolerance, reachable) != PolyRef.None) return true;

            if ((floorFlags & TriangleFlags.Unlandable) != 0 ||
                !locator.Nearest(feet, new(12), 8, reachable, out _, out var takeoff) ||
                !TryDryFloor(body, ref takeoff, out _) || !body.Clear(takeoff))
                return false;

            var hoverHeight = MathF.Max(takeoff.Y, feet.Y) + 2;
            var departure = takeoff with { Y = hoverHeight };
            var arrival = feet with { Y = hoverHeight };
            return body.SweepClear(takeoff, departure) && body.SweepClear(departure, arrival) && body.SweepClear(arrival, feet);
        }
    }

    private static void Sample(NavTile tile, int polygon, Spot[] entries, PlayableBoundary[] boundaries, FishingSurfaces surfaceNames,
        Func<BodyQueries, Vector3, TriangleFlags, bool> canApproach,
        BodyQueries support, BodyQueries casts, BodyQueries water, List<Stand> stands,
        HashSet<Cell> verified, HashSet<Cell> fallbackCells)
    {
        var bounds = PolygonBounds(tile, polygon);
        var nearLogArea = entries.Length == 0 || NearLogArea(entries, bounds);
        var spacing = nearLogArea ? Spacing : UnconfirmedSpacing;
        var headings = nearLogArea ? Headings : Headings / 2;
        var before = stands.Count;
        for (var x = MathF.Ceiling((bounds.Min.X - spacing * 0.5f) / spacing) * spacing + spacing * 0.5f;
            x < bounds.Max.X; x += spacing)
            for (var z = MathF.Ceiling((bounds.Min.Z - spacing * 0.5f) / spacing) * spacing + spacing * 0.5f;
                z < bounds.Max.Z; z += spacing)
                if (PointLocator.Contains(tile, polygon, x, z))
                    Check(x, z, false);
        if (stands.Count == before)
        {
            var centre = Vector3.Zero;
            for (var i = 0; i < tile.EdgeCount(polygon); i++) centre += Vertex(tile, polygon, i);
            centre /= tile.EdgeCount(polygon);
            Check(centre.X, centre.Z, true);
        }

        void Check(float x, float z, bool fallback)
        {
            if (IsBeyondBoundary(boundaries, new(x, z))) return;
            var feet = new Vector3(x, PointLocator.Height(tile, polygon, x, z), z);
            var cell = CellOf(feet, spacing);
            if (verified.Contains(cell) || fallback && !nearLogArea && !fallbackCells.Add(cell)) return;
            if (TryDryFloor(support, ref feet, out var flags) && support.Clear(feet) &&
                TryHeading(casts, water, feet, 0, headings, out var yaw, out var face, out var hit) &&
                canApproach(support, feet, flags))
            {
                verified.Add(cell);
                var spot = surfaceNames.Match(casts.Soup, face, hit);
                stands.Add(new(feet, yaw, spot?.Name ?? Unconfirmed, spot?.Id ?? CoverageId));
            }
        }
    }

    private static bool NearLogArea(Spot[] entries, Aabb bounds)
    {
        if (entries.Length == 1) return true;
        foreach (var spot in entries)
        {
            if (spot.Circle is not { } circle) continue;
            var dx = circle.X - Math.Clamp(circle.X, bounds.Min.X, bounds.Max.X);
            var dz = circle.Z - Math.Clamp(circle.Z, bounds.Min.Z, bounds.Max.Z);
            var reach = circle.Radius + FishingCast.HorizontalReach;
            if (dx * dx + dz * dz <= reach * reach) return true;
        }
        return false;
    }

    private static Cell CellOf(Vector3 feet, float spacing) => new((int)MathF.Floor(feet.X / spacing),
        (int)MathF.Floor(feet.Y), (int)MathF.Floor(feet.Z / spacing), spacing);

    private static BodyQueries Queries(CollisionSoup soup) => new(soup, new CollisionBvh(soup), GroundTiles.Body);
}
