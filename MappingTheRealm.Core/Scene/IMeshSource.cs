using System.Numerics;

namespace MappingTheRealm.Scene;

public interface IMeshSource
{
    MeshData? Load(string path);
}

public readonly record struct MeshTriangle(int A, int B, int C, ulong Material);

public sealed record MeshData(Vector3[] Vertices, MeshTriangle[] Triangles);
