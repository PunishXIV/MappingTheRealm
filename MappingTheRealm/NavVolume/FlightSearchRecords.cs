using System.Numerics;

namespace MappingTheRealm.Navigation.NavVolume;

public partial class VoxelPathfind
{
#pragma warning disable CA1051
    public struct Node
    {
        public float GScore;
        public float HScore;
        public ulong Voxel;
        public ulong Leaf;
        public int ParentIndex;
        public int OpenHeapIndex;
        public Vector3 Position;
        public bool EnteredViaLink;
        public Vector3 LinkStart;
        public WaypointKind Area;
    }

#pragma warning restore CA1051

    public readonly record struct PathPoint(ulong voxel, Vector3 p, WaypointKind area = WaypointKind.None)
    {
        internal bool Rounded { get; init; }
    }
}
