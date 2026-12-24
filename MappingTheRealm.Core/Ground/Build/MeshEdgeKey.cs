namespace MappingTheRealm.Ground.Build;

internal static class MeshEdgeKey
{
    internal static long Directed(int from, int to)
    {
        uint mixed = unchecked((uint)from * 2654435761u);
        return ((long)mixed << 32) | unchecked((uint)to);
    }

    internal static long Undirected(int a, int b) => Directed(Math.Min(a, b), Math.Max(a, b));
}
