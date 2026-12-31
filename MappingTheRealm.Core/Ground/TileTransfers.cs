using System.Numerics;

namespace MappingTheRealm.Ground;

public enum TransferKind : byte { Drop, Jump, WalkJump, StandingJump, SprintJump = 4, Link = 5 }

public sealed class TileTransfers
{
    public int[] PolyStart { get; }
    public Vector3[] Takeoff { get; }
    public Vector3[] Landing { get; }
    public int[] LandingTile { get; }
    public int[] LandingPoly { get; }
    public Vector2[] Direction { get; }
    public TransferKind[] Kind { get; }
    public float[] Cost { get; }
    public float[] Rest { get; }

    public int Count => Takeoff.Length;

    public TileTransfers(int[] polyStart, Vector3[] takeoff, Vector3[] landing, int[] landingTile, int[] landingPoly, Vector2[] direction,
        TransferKind[] kind, float[] cost, float[] rest)
    {
        if (polyStart.Length < 1 || polyStart[0] != 0 || polyStart[^1] != takeoff.Length)
            throw new ArgumentException("PolyStart must start at 0 and end at the transfer count");
        if (landing.Length != takeoff.Length || landingTile.Length != takeoff.Length || landingPoly.Length != takeoff.Length || direction.Length != takeoff.Length
            || kind.Length != takeoff.Length || cost.Length != takeoff.Length || rest.Length != takeoff.Length)
            throw new ArgumentException("transfer arrays differ in length");
        (PolyStart, Takeoff, Landing, LandingTile, LandingPoly, Direction, Kind, Cost, Rest) = (polyStart, takeoff, landing, landingTile, landingPoly, direction, kind, cost, rest);
    }

    internal bool SameAs(TileTransfers other) => ReferenceEquals(this, other) ||
        PolyStart.AsSpan().SequenceEqual(other.PolyStart) && Takeoff.AsSpan().SequenceEqual(other.Takeoff) &&
        Landing.AsSpan().SequenceEqual(other.Landing) && LandingTile.AsSpan().SequenceEqual(other.LandingTile) &&
        LandingPoly.AsSpan().SequenceEqual(other.LandingPoly) && Kind.AsSpan().SequenceEqual(other.Kind);

    public static TileTransfers Empty(int polyCount) => new(new int[polyCount + 1], [], [], [], [], [], [], [], []);

    public static TileTransfers Group(int polyCount, IReadOnlyList<(int Poly, Vector3 Takeoff, Vector3 Landing, int LandingTile, int LandingPoly,
        Vector2 Direction, TransferKind Kind, float Cost, float FromRest)> items)
    {
        var start = new int[polyCount + 1];
        for (var i = 0; i < items.Count; i++)
            start[items[i].Poly + 1]++;
        for (var p = 0; p < polyCount; p++)
            start[p + 1] += start[p];
        var next = (int[])start.Clone();
        var takeoff = new Vector3[items.Count];
        var landing = new Vector3[items.Count];
        var landingTile = new int[items.Count];
        var landingPoly = new int[items.Count];
        var direction = new Vector2[items.Count];
        var kind = new TransferKind[items.Count];
        var cost = new float[items.Count];
        var rest = new float[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var t = items[i];
            var at = next[t.Poly]++;
            takeoff[at] = t.Takeoff;
            landing[at] = t.Landing;
            landingTile[at] = t.LandingTile;
            landingPoly[at] = t.LandingPoly;
            direction[at] = t.Direction;
            kind[at] = t.Kind;
            cost[at] = t.Cost;
            rest[at] = t.FromRest;
        }
        return new(start, takeoff, landing, landingTile, landingPoly, direction, kind, cost, rest);
    }
}
