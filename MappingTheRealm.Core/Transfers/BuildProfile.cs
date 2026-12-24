using System.Diagnostics;
using System.Numerics;
using MappingTheRealm.Ground;

namespace MappingTheRealm.Transfers;

public sealed class BuildProfile
{
    public readonly record struct NoLandingSample(int Call, int Frames, float Seconds, bool Air, bool EverAir,
        float EndHeight, float MinHeight, float Horizontal, float LastTenMove, int Bumps, bool Early, long Ticks);

    public struct ReplayBucket
    {
        public long Count { get; set; }
        public long Ticks { get; set; }
    }

    public sealed class JumpToDetail
    {
        public int CallIndex { get; set; }
        public int TargetPiece { get; set; }
        public Vector3 Target { get; set; }
        public PointLocator Locator { get; set; } = null!;
        public int[][] Components { get; set; } = null!;
        public Dictionary<int, ReplayBucket> Outcomes { get; } = [];
        public bool AreaThisReplay { get; set; }
        public bool AnyArea { get; set; }
        public bool AnyTargetLanding { get; set; }
        public Vector3 SpotTakeoff { get; set; }
        public Vector3 LastFeet { get; set; }

        public void Observe(Vector3 from, Vector3 to)
        {
            if (AreaThisReplay || from.Y < Target.Y && to.Y < Target.Y) return;
            var min = 0f; var max = 1f;
            if (from.Y < Target.Y) min = (Target.Y - from.Y) / (to.Y - from.Y);
            if (to.Y < Target.Y) max = (Target.Y - from.Y) / (to.Y - from.Y);
            var dx = to.X - from.X; var dz = to.Z - from.Z;
            var length = dx * dx + dz * dz;
            var at = length > 0 ? Math.Clamp(((Target.X - from.X) * dx + (Target.Z - from.Z) * dz) / length, min, max) : min;
            var x = from.X + at * dx - Target.X; var z = from.Z + at * dz - Target.Z;
            AreaThisReplay = x * x + z * z <= 1f;
        }
    }

    public struct JumpToCall
    {
        public int Wave { get; set; }
        public int SpotsGenerated { get; set; }
        public int SpotsTried { get; set; }
        public int SuccessRank { get; set; }
        public long Replays { get; set; }
        public long ReplayTicks { get; set; }
        public long Ticks8 { get; set; }
        public long Ticks16 { get; set; }
        public long Ticks32 { get; set; }
        public long Ticks64 { get; set; }
        public long Ticks128 { get; set; }
        public float LandingDistance { get; set; }
        public float NearestDistance { get; set; }
        public float Rise { get; set; }
        public float Rest { get; set; }
        public TransferKind Kind { get; set; }
        public bool Kept { get; set; }
        public Vector3 Target { get; set; }
        public Vector3 Takeoff { get; set; }
        public Vector3 Landing { get; set; }
    }

    public enum Stage { NormalSetup, Edge, Peak, Overhang, NormalPrune, NormalGap, NormalFinalPrune,
        ExtendedSetup, ExtendedGap, Sprint, ExtendedPrune, Count }

    [ThreadStatic] private static BuildProfile? current;
    public static BuildProfile? Current { get => current; set => current = value; }
    public long[] Ticks { get; } = new long[(int)Stage.Count];
    public long[] Replays { get; } = new long[(int)Stage.Count];
    public long[] Frames { get; } = new long[(int)Stage.Count];
    public long[] ReplayTicks { get; } = new long[(int)Stage.Count];
    public long[] HoldsReplays { get; } = new long[(int)Stage.Count];
    public long[] ReplayBvhQueries { get; } = new long[(int)Stage.Count];
    public double[] SearchMs { get; } = new double[(int)Stage.Count];
    public long[] JumpKindCalls { get; } = new long[5];
    public long[] JumpByStage { get; } = new long[(int)Stage.Count];
    public long[] DropByStage { get; } = new long[(int)Stage.Count];
    public long[] Calls { get; } = new long[(int)Stage.Count];
    public long[] Kept { get; } = new long[(int)Stage.Count];
    public long[] Pairs { get; } = new long[(int)Stage.Count];
    public long[] Holds { get; } = new long[(int)Stage.Count];
    public long[] Searches { get; } = new long[(int)Stage.Count];
    public long[] Nodes { get; } = new long[(int)Stage.Count];
    public long[] PieceReplayTicks { get; }
    public double[] MeshMs { get; } = new double[6];
    public int SourcePoly { get; set; } = -1;
    public Stage Phase { get; set; }
    public long EdgePoints { get; set; }
    public long JumpCalls { get; set; }
    public long DropCalls { get; set; }
    public long BoundaryEdges { get; set; }
    public bool InHolds { get; set; }
    public bool InReplay { get; set; }
    public int Wave { get; set; } = -1;
    public List<JumpToCall> JumpToCalls { get; } = [];
    public List<JumpToDetail> JumpToDetails { get; } = [];
    public List<NoLandingSample> NoLandings { get; } = [];
    public JumpToDetail? CurrentJumpTo { get; set; }
    public Vector3? NormalGapTarget { get; set; }

    public void RecordJumpToReplay(ReplayResult result, long ticks)
    {
        var call = CurrentJumpTo!;
        var onPiece = false;
        var close = false;
        var overshot = false;
        if (result.Outcome == ReplayOutcome.Landed)
        {
            var poly = call.Locator.Locate(result.Landing, 2);
            onPiece = poly != PolyRef.None && call.Components[PolyRef.Tile(poly)][PolyRef.Poly(poly)] == call.TargetPiece;
            close = Vector3.Distance(result.Landing, call.Target) <= 1f;
            var travelled = Vector2.Distance(new(call.SpotTakeoff.X, call.SpotTakeoff.Z), new(result.Landing.X, result.Landing.Z));
            var aimed = Vector2.Distance(new(call.SpotTakeoff.X, call.SpotTakeoff.Z), new(call.Target.X, call.Target.Z));
            overshot = travelled >= aimed;
            call.AnyTargetLanding |= onPiece;
        }
        call.Observe(call.LastFeet, result.Landing);
        call.AnyArea |= call.AreaThisReplay;
        var key = (int)result.Outcome | (result.Bumps > 0 ? 4 : 0) | (result.NearMisses > 0 ? 8 : 0)
            | (onPiece ? 16 : 0) | (close ? 32 : 0) | (overshot ? 64 : 0) | (call.AreaThisReplay ? 128 : 0);
        call.Outcomes.TryGetValue(key, out var bucket);
        bucket.Count++;
        bucket.Ticks += ticks;
        call.Outcomes[key] = bucket;
    }

    public BuildProfile(int polygons) => PieceReplayTicks = new long[polygons];
    public void Lap(ref long start, Stage next)
    {
        var now = Stopwatch.GetTimestamp();
        Ticks[(int)Phase] += now - start;
        Phase = next;
        start = now;
    }
    public static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;
}
