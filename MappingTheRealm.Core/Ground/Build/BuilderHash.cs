using System.Buffers.Binary;
using MappingTheRealm.Geometry;
using MappingTheRealm.Transfers;

namespace MappingTheRealm.Ground.Build;

public static class BuilderHash
{
    public const int Version = 1;

    public static ulong Compute(BuilderSettings settings, BodyParams body)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(body);
        var hash = 14695981039346656037UL;
        void Add(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
                hash = (hash ^ b) * 1099511628211UL;
        }
        void AddInt(int v) { Span<byte> s = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(s, v); Add(s); }
        void AddFloat(float v) => AddInt(BitConverter.SingleToInt32Bits(v));
        void AddDouble(double v) { Span<byte> s = stackalloc byte[8]; BinaryPrimitives.WriteInt64LittleEndian(s, BitConverter.DoubleToInt64Bits(v)); Add(s); }

        AddInt(Version);
        AddFloat(settings.TileSize);
        AddFloat(settings.Spacing);
        AddFloat(settings.RefineTolerance);
        AddFloat(settings.SimplifyTolerance);
        AddFloat(settings.WallInset);
        AddFloat(settings.MaxRise);
        AddFloat(settings.SeamHeightTolerance);
        AddFloat(settings.SeamHeightError);
        Add([settings.DropInsideSolids ? (byte)1 : (byte)0]);
        AddFloat(settings.InsideSolidReach);
        Add([settings.Transfers ? (byte)1 : (byte)0]);
        if (settings.Transfers)
        {
            var physics = new JumpPhysics();
            AddFloat(physics.Gravity);
            AddFloat(physics.JumpSpeed);
            AddFloat(physics.WindUp);
            AddFloat(physics.AirDeceleration);
            AddFloat(physics.RunAcceleration);
            AddFloat(physics.BlockedSpeedScale);
            AddFloat(physics.WalkOffSpeedScale);
            AddFloat(physics.RunSpeed);
            AddFloat(physics.MaxFallSpeed);
            AddFloat(JumpPhysics.SprintSpeed);
            AddFloat(Replay.NearMiss);
        }
        AddFloat(body.Radius);
        AddFloat(body.CenterHeight);
        AddFloat(body.StepHeight);
        AddDouble(body.MaxSlope);
        return hash;
    }
}
