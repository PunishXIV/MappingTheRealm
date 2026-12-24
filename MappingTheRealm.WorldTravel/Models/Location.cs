using System.Numerics;
using MappingTheRealm.WorldTravel.Extensions;

namespace MappingTheRealm.WorldTravel.Models;

internal class Location(uint territoryId, float x, float y, float z, float rotation)
{
    public Location(uint territoryId) : this(territoryId, 0, 0, 0, 0) { }

    public Vector3 Position3D => new(X, Y, Z);
    public float Rotation { get; } = rotation;
    public Vector3 PositionInFront(float distance) => Position3D.GetPositionInFront(Rotation, distance);

    public uint TerritoryId { get; } = territoryId;
    public float X { get; set; } = x;
    public float Y { get; set; } = y;
    public float Z { get; set; } = z;
}
