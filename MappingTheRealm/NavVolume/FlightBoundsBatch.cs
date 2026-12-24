using System.Numerics;
using System.Runtime.Intrinsics;

namespace MappingTheRealm.Navigation.NavVolume;

internal struct FlightBoundsBatch
{
    internal const int Width = 8;
    private Vector256<float> minX, minY, minZ, maxX, maxY, maxZ;
    private uint occupied;

    internal struct Matches(FlightBoundsBatch[] batches, Vector3 min, Vector3 max)
    {
        private int next;
        private uint pending;
        public int Current { get; private set; }
        public readonly Matches GetEnumerator() => this;

        public bool MoveNext()
        {
            while (pending == 0)
            {
                if (next == batches.Length) return false;
                pending = batches[next++].Candidates(min, max);
            }
            Current = (next - 1) * Width + BitOperations.TrailingZeroCount(pending);
            pending &= pending - 1;
            return true;
        }
    }

    internal void Set(int lane, Vector3 min, Vector3 max)
    {
        minX = minX.WithElement(lane, min.X);
        minY = minY.WithElement(lane, min.Y);
        minZ = minZ.WithElement(lane, min.Z);
        maxX = maxX.WithElement(lane, max.X);
        maxY = maxY.WithElement(lane, max.Y);
        maxZ = maxZ.WithElement(lane, max.Z);
        occupied |= 1u << lane;
    }

    internal readonly uint Candidates(Vector3 min, Vector3 max)
    {
        var outside = Vector256.GreaterThan(minX, Vector256.Create(max.X))
            | Vector256.GreaterThan(minY, Vector256.Create(max.Y))
            | Vector256.GreaterThan(minZ, Vector256.Create(max.Z))
            | Vector256.LessThan(maxX, Vector256.Create(min.X))
            | Vector256.LessThan(maxY, Vector256.Create(min.Y))
            | Vector256.LessThan(maxZ, Vector256.Create(min.Z));
        return occupied & ~outside.ExtractMostSignificantBits();
    }
}
