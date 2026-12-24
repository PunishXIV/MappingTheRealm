using System.Numerics;
using MappingTheRealm.WorldTravel.Enums;

namespace MappingTheRealm.WorldTravel.Models;

internal struct TerritoryNode : IEquatable<TerritoryNode>
{
    public uint TerritoryId;
    public Vector3 Position;
    public Vector3? DistancedPosition;
    public NodeType Type;
    public uint MetadataId;

    private static readonly float Epsilon = 0.1f;

    public bool Equals(TerritoryNode other)
    {
        if (TerritoryId != other.TerritoryId) return false;
        return MathF.Abs(Position.X - other.Position.X) < Epsilon
            && MathF.Abs(Position.Y - other.Position.Y) < Epsilon
            && MathF.Abs(Position.Z - other.Position.Z) < Epsilon;
    }

    public override bool Equals(object? obj) => obj is TerritoryNode tn && Equals(tn);

    public override int GetHashCode()
    {
        var hash = 17;
        hash = (hash * 31) + TerritoryId.GetHashCode();
        hash = (hash * 31) + Math.Round(Position.X, 1).GetHashCode();
        hash = (hash * 31) + Math.Round(Position.Y, 1).GetHashCode();
        hash = (hash * 31) + Math.Round(Position.Z, 1).GetHashCode();
        return hash;
    }
}
