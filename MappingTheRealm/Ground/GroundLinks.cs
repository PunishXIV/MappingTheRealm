using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using MappingTheRealm.Ground;

namespace MappingTheRealm.Navigation.Terrain;

public readonly record struct GroundLink(Vector3 Start, Vector3 End, int Area, Quaternion BoxRotation = default, Vector3 BoxHalf = default);

public sealed class GroundLinker
{
    public const int Warp = 0x01, ClientPath = 0x02, Shortcut = 0x04, Endpoint = 0x10, Default = 0x3F;
    private const float PointReach = 5;

    private readonly record struct Entry(int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly, Vector2 Direction,
        float Cost, int Area);

    private sealed record LinkedTile(NavTile Source, Entry[] Entries, NavTile Tile, int[] Indices);
    private readonly Dictionary<int, LinkedTile> linked = [];
    private NavWorld? lastInput;
    private IReadOnlyList<GroundLink>? lastLinks;
    private (NavWorld World, IReadOnlyDictionary<(int Tile, int Index), int>? Areas) last;

    public static float Cost(Vector3 start, Vector3 end, int area)
    {
        var length = Vector3.Distance(start, end);
        var planar = Vector2.Distance(new(start.X, start.Z), new(end.X, end.Z));
        return area switch
        {
            Warp => 0.1f * length,
            ClientPath => 0.3f * length,
            Shortcut => MathF.Max(planar, 0.8f * length),
            _ => MathF.Max(planar, length),
        };
    }

    public (NavWorld World, IReadOnlyDictionary<(int Tile, int Index), int>? Areas) Apply(NavWorld world, PointLocator locator,
        IReadOnlyList<GroundLink>? links)
    {
        if (ReferenceEquals(world, lastInput) && ReferenceEquals(links, lastLinks))
            return last;
        (lastInput, lastLinks) = (world, links);
        var byTile = new SortedDictionary<int, List<Entry>>();
        int located = 0;
        foreach (var link in links ?? [])
        {
            if (!Locate(locator, link.Start, link.BoxRotation, link.BoxHalf, out var from, out var takeoff) ||
                !Locate(locator, link.End, default, default, out var to, out var landing))
                continue;
            var direction = new Vector2(landing.X - takeoff.X, landing.Z - takeoff.Z);
            direction = direction.LengthSquared() > 1e-8f ? Vector2.Normalize(direction) : Vector2.Zero;
            var tile = PolyRef.Tile(from);
            if (!byTile.TryGetValue(tile, out var list))
                byTile.Add(tile, list = []);
            located++;
            list.Add(new(PolyRef.Poly(from), takeoff, landing, world.Tiles[PolyRef.Tile(to)].Id, PolyRef.Poly(to), direction,
                Cost(takeoff, landing, link.Area), link.Area));
        }
        if (byTile.Count == 0)
        {
            linked.Clear();
            return last = (world, null);
        }

        var tiles = new NavTile[world.Tiles.Count];
        for (var t = 0; t < tiles.Length; t++)
            tiles[t] = world.Tiles[t];
        var areas = new Dictionary<(int Tile, int Index), int>(located);
        var stale = new List<int>();
        foreach (var t in linked.Keys)
            if (!byTile.ContainsKey(t))
                stale.Add(t);
        foreach (var t in stale)
            linked.Remove(t);
        foreach (var (t, list) in byTile)
        {
            if (!linked.TryGetValue(t, out var cached) || cached.Source != tiles[t] ||
                !cached.Entries.AsSpan().SequenceEqual(CollectionsMarshal.AsSpan(list)))
                linked[t] = cached = Append(tiles[t], list.ToArray());
            tiles[t] = cached.Tile;
            for (var i = 0; i < cached.Entries.Length; ++i)
                areas[(t, cached.Indices[i])] = cached.Entries[i].Area;
        }
        var seams = new SeamPieces[tiles.Length];
        for (var t = 0; t < seams.Length; t++)
            seams[t] = world.Seams[t];
        return last = (NavWorld.WithSeams(tiles, seams, last.World ?? world), areas);
    }

    private static LinkedTile Append(NavTile tile, Entry[] entries)
    {
        var own = tile.Transfers;
        var count = own.Count + entries.Length;
        var start = new int[tile.PolyCount + 1];
        foreach (var entry in entries)
            start[entry.Poly + 1]++;
        var takeoff = new Vector3[count];
        var landing = new Vector3[count];
        var landingTile = new int[count];
        var landingPoly = new int[count];
        var direction = new Vector2[count];
        var kind = new TransferKind[count];
        var cost = new float[count];
        var rest = new float[count];
        var preceding = 0;
        for (var p = 0; p < tile.PolyCount; ++p)
        {
            var extra = start[p + 1];
            var end = own.PolyStart[p + 1];
            for (var i = own.PolyStart[p]; i < end; ++i)
            {
                var at = i + preceding;
                (takeoff[at], landing[at], landingTile[at], landingPoly[at], direction[at], kind[at], cost[at], rest[at]) =
                    (own.Takeoff[i], own.Landing[i], own.LandingTile[i], own.LandingPoly[i], own.Direction[i],
                        own.Kind[i], own.Cost[i], own.Rest[i]);
            }
            start[p + 1] = end + preceding;
            preceding += extra;
        }

        var indices = new int[entries.Length];
        for (var i = 0; i < entries.Length; ++i)
        {
            ref readonly var entry = ref entries[i];
            var at = start[entry.Poly + 1]++;
            indices[i] = at;
            (takeoff[at], landing[at], landingTile[at], landingPoly[at], direction[at], kind[at], cost[at], rest[at]) =
                (entry.Takeoff, entry.Landing, entry.LandingTile, entry.LandingPoly, entry.Direction, TransferKind.Link, entry.Cost, 0);
        }
        var transfers = new TileTransfers(start, takeoff, landing, landingTile, landingPoly, direction, kind, cost, rest);
        return new(tile, entries, tile.WithTransfers(transfers), indices);
    }

    private static bool Locate(PointLocator locator, Vector3 p, Quaternion rotation, Vector3 half, out long poly, out Vector3 point)
    {
        if (half == Vector3.Zero)
            return locator.Nearest(p, new(PointReach, PointReach), PointReach, out poly, out point);
        var r = Matrix4x4.CreateFromQuaternion(rotation);
        var extent = new Vector3(
            MathF.Abs(r.M11) * half.X + MathF.Abs(r.M21) * half.Y + MathF.Abs(r.M31) * half.Z,
            MathF.Abs(r.M12) * half.X + MathF.Abs(r.M22) * half.Y + MathF.Abs(r.M32) * half.Z,
            MathF.Abs(r.M13) * half.X + MathF.Abs(r.M23) * half.Y + MathF.Abs(r.M33) * half.Z);
        if (!locator.Nearest(p, new(extent.X, extent.Z), extent.Y, out poly, out point))
            return false;
        var local = Vector3.Transform(point - p, Quaternion.Conjugate(rotation));
        return MathF.Abs(local.X) <= half.X && MathF.Abs(local.Y) <= half.Y && MathF.Abs(local.Z) <= half.Z;
    }
}
