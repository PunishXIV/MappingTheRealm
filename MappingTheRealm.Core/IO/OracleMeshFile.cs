using System.Globalization;
using MappingTheRealm.Ground;

namespace MappingTheRealm.IO;

public static class OracleMeshFile
{
    public static NavTile Load(string path, int tileId = 0)
    {
        using var reader = new StreamReader(path);
        var header = Fields(reader.ReadLine());
        var (vertexCount, polyCount) = (int.Parse(header[0], CultureInfo.InvariantCulture), int.Parse(header[1], CultureInfo.InvariantCulture));
        var x = new float[vertexCount];
        var z = new float[vertexCount];
        var y = new float[vertexCount];
        for (var i = 0; i < vertexCount; i++)
        {
            var f = Fields(reader.ReadLine());
            x[i] = float.Parse(f[0], CultureInfo.InvariantCulture);
            z[i] = float.Parse(f[1], CultureInfo.InvariantCulture);
            y[i] = float.Parse(f[2], CultureInfo.InvariantCulture);
        }

        var polyStart = new int[polyCount + 1];
        var verts = new List<int>();
        for (var p = 0; p < polyCount; p++)
        {
            var f = Fields(reader.ReadLine());
            var n = int.Parse(f[0], CultureInfo.InvariantCulture);
            for (var i = 0; i < n; i++)
                verts.Add(int.Parse(f[1 + i], CultureInfo.InvariantCulture));
            polyStart[p + 1] = verts.Count;
        }

        var owner = new Dictionary<(int, int), int>(verts.Count);
        for (var p = 0; p < polyCount; p++)
            for (var i = polyStart[p]; i < polyStart[p + 1]; i++)
                owner[(verts[i], verts[i + 1 < polyStart[p + 1] ? i + 1 : polyStart[p]])] = p;
        var kinds = new EdgeKind[verts.Count];
        var data = new int[verts.Count];
        for (var p = 0; p < polyCount; p++)
            for (var i = polyStart[p]; i < polyStart[p + 1]; i++)
            {
                var b = verts[i + 1 < polyStart[p + 1] ? i + 1 : polyStart[p]];
                if (owner.TryGetValue((b, verts[i]), out var neighbour) && neighbour != p)
                {
                    kinds[i] = EdgeKind.Internal;
                    data[i] = neighbour;
                }
                else
                {
                    kinds[i] = EdgeKind.Obstacle;
                }
            }
        return new NavTile(tileId, x, z, y, polyStart, verts.ToArray(), kinds, data);
    }

    private static string[] Fields(string? line)
        => (line ?? throw new InvalidDataException("unexpected end of mesh file")).Split(' ', StringSplitOptions.RemoveEmptyEntries);
}
