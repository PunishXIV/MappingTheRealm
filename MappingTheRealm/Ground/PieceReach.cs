using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using MappingTheRealm.Ground;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed class PieceReach
{
    private static readonly ConditionalWeakTable<NavWorld, PieceReach> Cache = new();
    [ThreadStatic] private static Scratch? scratch;

    private readonly int[][] piece;
    private readonly int[] start;
    private readonly int[] tile;
    private readonly int[] index;
    private readonly int[] to;
    private readonly int[] walkStart;
    private readonly int[] walkTo;

    internal int PieceCount => start.Length - 1;
    internal int PieceOf(long poly) => piece[PolyRef.Tile(poly)][PolyRef.Poly(poly)];
    internal long IndexBytes { get; }

    internal static PieceReach Get(NavWorld world) => Cache.GetValue(world, static key => new PieceReach(key));

    private PieceReach(NavWorld world)
    {
        var components = world.WalkingComponents;
        piece = components.Pieces;
        var count = components.Count;
        var polygons = 0;
        foreach (var tilePieces in piece)
            polygons += tilePieces.Length;

        start = new int[count + 1];
        int[]? offsets = null;
        for (var t = 0; t < piece.Length; t++)
        {
            var links = world.Tiles[t].Transfers;
            for (var p = 0; p < piece[t].Length; p++)
                for (var i = links.PolyStart[p]; i < links.PolyStart[p + 1]; i++)
                {
                    int landing = world.LandingTile[t][i];
                    if (landing < 0) continue;
                    int source = piece[t][p];
                    if (source == piece[landing][links.LandingPoly[i]]) continue;
                    start[source + 1]++;
                    if (links.Kind[i] == TransferKind.Link)
                        (offsets ??= new int[count + 1])[source + 1]++;
                }
        }
        for (var i = 0; i < count; i++) start[i + 1] += start[i];
        walkStart = offsets ?? [];
        for (var i = 1; i < walkStart.Length; i++) walkStart[i] += walkStart[i - 1];
        walkTo = offsets == null ? [] : new int[offsets[count]];
        var walkNext = offsets == null ? null : (int[])offsets.Clone();
        tile = new int[start[count]];
        index = new int[tile.Length];
        to = new int[tile.Length];
        var next = (int[])start.Clone();
        for (var t = 0; t < piece.Length; t++)
        {
            var links = world.Tiles[t].Transfers;
            for (var p = 0; p < piece[t].Length; p++)
                for (var i = links.PolyStart[p]; i < links.PolyStart[p + 1]; i++)
                {
                    var landingTile = world.LandingTile[t][i];
                    if (landingTile < 0) continue;
                    int source = piece[t][p];
                    int destination = piece[landingTile][links.LandingPoly[i]];
                    if (source == destination) continue;
                    if (links.Kind[i] == TransferKind.Link)
                        walkTo[walkNext![source]++] = destination;
                    var at = next[source]++;
                    tile[at] = t;
                    index[at] = i;
                    to[at] = destination;
                }
        }
        IndexBytes = 4L * (polygons + start.Length + tile.Length + index.Length + to.Length)
            + 8L * piece.Length + 24L * (piece.Length + 5)
            + (offsets == null ? 0 : 48L + 4L * (walkStart.Length + walkTo.Length));
    }

    internal bool[] Reached(IReadOnlyList<long> from, Func<int, int, bool> allows, CancellationToken cancel = default)
        => Flood(from, start, to, allows, cancel);

    internal bool[] WalkingFrom(IReadOnlyList<long> from, CancellationToken cancel = default)
        => Flood(from, walkStart, walkTo, null, cancel);

    private bool[] Flood(IReadOnlyList<long> from, int[] offsets, int[] destinations, Func<int, int, bool>? allows, CancellationToken cancel)
    {
        var reached = new bool[PieceCount];
        var queue = new Queue<int>();
        foreach (var poly in from)
        {
            int source = PieceOf(poly);
            if (reached[source]) continue;
            reached[source] = true;
            queue.Enqueue(source);
        }
        while (queue.TryDequeue(out var current))
        {
            cancel.ThrowIfCancellationRequested();
            if (offsets.Length == 0) continue;
            for (var i = offsets[current]; i < offsets[current + 1]; i++)
            {
                int destination = destinations[i];
                if (reached[destination] || allows != null && !allows(tile[i], index[i])) continue;
                reached[destination] = true;
                queue.Enqueue(destination);
            }
        }
        return reached;
    }

    internal bool CanReach(long from, long goal, Func<int, int, bool> allows, CancellationToken cancel = default)
        => Search(PieceOf(from), PieceOf(goal), start, to, allows, cancel);

    internal int? IsolatedWalkOrigin(long from)
    {
        int source = PieceOf(from);
        return walkStart.Length == 0 || walkStart[source] == walkStart[source + 1] ? source : null;
    }

    internal bool CanWalk(long from, long goal, CancellationToken cancel = default)
        => Search(PieceOf(from), PieceOf(goal), walkStart, walkTo, null, cancel);

    private bool Search(int source, int target, int[] offsets, int[] destinations, Func<int, int, bool>? allows, CancellationToken cancel)
    {
        if (source == target) return true;
        if (offsets.Length == 0 || offsets[source] == offsets[source + 1])
        {
            cancel.ThrowIfCancellationRequested();
            return false;
        }
        var work = scratch ??= new Scratch();
        work.Grow(PieceCount);
        var mark = work.NextMark();
        var head = 0;
        var tail = 0;
        work.Seen[source] = mark;
        work.Queue[tail++] = source;
        while (head < tail)
        {
            cancel.ThrowIfCancellationRequested();
            var current = work.Queue[head++];
            for (var i = offsets[current]; i < offsets[current + 1]; i++)
            {
                var destination = destinations[i];
                if (work.Seen[destination] == mark || allows != null && !allows(tile[i], index[i])) continue;
                if (destination == target) return true;
                work.Seen[destination] = mark;
                work.Queue[tail++] = destination;
            }
        }
        return false;
    }

    private sealed class Scratch
    {
        internal int[] Seen = [];
        internal int[] Queue = [];
        private int generation;

        internal void Grow(int count)
        {
            if (Seen.Length >= count) return;
            Seen = new int[count];
            Queue = new int[count];
            generation = 0;
        }

        internal int NextMark()
        {
            if (generation == int.MaxValue)
            {
                Array.Clear(Seen);
                generation = 0;
            }
            return ++generation;
        }
    }
}
