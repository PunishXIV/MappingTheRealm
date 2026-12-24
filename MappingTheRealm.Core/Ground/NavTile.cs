using System.Numerics;

namespace MappingTheRealm.Ground;

public enum EdgeKind : byte
{
    Internal,
    Seam,
    Obstacle,
    Wall,
    Ledge,
    StepUp,
}

public readonly record struct DetailRaster(int Offset, float OriginX, float OriginZ, float Spacing, int Nx, int Nz, float Min = 0, float Step = 0);

public sealed class NavTile
{
    internal NarrowWalks? Walks { get; set; }
    public int Id { get; }
    public float[] X { get; }
    public float[] Z { get; }
    public float[] Y { get; }
    public int[] PolyStart { get; }
    public int[] PolyVerts { get; }
    public EdgeKind[] EdgeKinds { get; }
    public int[] EdgeData { get; }
    public DetailRaster[] DetailRasters { get; }
    private ushort[]? heights;
    private readonly PackedHeights? packed;
    public ushort[] DetailHeights => heights ?? LazyInitializer.EnsureInitialized(ref heights, packed!.Expand);
    internal int HeightCount => heights?.Length ?? packed!.Length;
    internal ushort[] ReadHeights() => heights ?? packed!.Expand();

    public float[] PolyMinY { get; }
    public float[] PolyMaxY { get; }
    public Vector3 BoundsMin { get; }
    public Vector3 BoundsMax { get; }

    public TileTransfers Transfers
    {
        get => transfers ??= TileTransfers.Empty(PolyCount);
        init => transfers = CheckTransfers(value);
    }

    private TileTransfers? transfers;

    public int PolyCount => PolyStart.Length - 1;
    public int VertexCount => X.Length;

    public NavTile(int id, float[] x, float[] z, float[] y, int[] polyStart, int[] polyVerts, EdgeKind[] edgeKinds, int[] edgeData,
        DetailRaster[]? detailRasters = null, ushort[]? detailHeights = null)
        : this(id, x, z, y, polyStart, polyVerts, edgeKinds, edgeData, detailRasters, detailHeights, detailHeights?.Length ?? 0, false) { }

    internal NavTile(int id, float[] x, float[] z, float[] y, int[] polyStart, int[] polyVerts, EdgeKind[] edgeKinds, int[] edgeData,
        DetailRaster[]? detailRasters, ushort[]? detailHeights, int heightCount, bool borrowed)
    {
        if (x.Length != z.Length || x.Length != y.Length)
            throw new ArgumentException("vertex arrays differ in length");
        if (polyStart.Length < 1 || polyStart[0] != 0 || polyStart[^1] != polyVerts.Length)
            throw new ArgumentException("PolyStart must start at 0 and end at PolyVerts.Length");
        if (edgeKinds.Length != polyVerts.Length || edgeData.Length != polyVerts.Length)
            throw new ArgumentException("edge arrays must parallel PolyVerts");
        if (detailRasters is { Length: > 0 } && detailRasters.Length != polyStart.Length - 1)
            throw new ArgumentException("detail rasters must parallel polygons");
        if (detailRasters is null or { Length: 0 } && heightCount > 0)
            throw new ArgumentException("detail heights need rasters");

        Id = id;
        X = x;
        Z = z;
        Y = y;
        PolyStart = polyStart;
        PolyVerts = polyVerts;
        EdgeKinds = edgeKinds;
        EdgeData = edgeData;
        DetailRasters = detailRasters ?? [];
        var samples = detailHeights.AsSpan(0, heightCount);

        var polyCount = polyStart.Length - 1;
        PolyMinY = new float[polyCount];
        PolyMaxY = new float[polyCount];
        var boundsMin = new Vector3(float.MaxValue);
        var boundsMax = new Vector3(float.MinValue);
        for (var p = 0; p < polyCount; p++)
        {
            var (start, end) = (polyStart[p], polyStart[p + 1]);
            if (end - start < 3)
                throw new ArgumentException($"polygon {p} has fewer than 3 vertices");
            float minY = float.MaxValue, maxY = float.MinValue;
            for (var i = start; i < end; i++)
            {
                var v = polyVerts[i];
                if ((uint)v >= (uint)x.Length)
                    throw new ArgumentException($"polygon {p} references vertex {v} out of range");
                if (edgeKinds[i] == EdgeKind.Internal && (uint)edgeData[i] >= (uint)polyCount)
                    throw new ArgumentException($"polygon {p} edge {i - start} references polygon {edgeData[i]} out of range");
                minY = MathF.Min(minY, y[v]);
                maxY = MathF.Max(maxY, y[v]);
                var pos = new Vector3(x[v], y[v], z[v]);
                boundsMin = Vector3.Min(boundsMin, pos);
                boundsMax = Vector3.Max(boundsMax, pos);
            }
            if (DetailRasters.Length != 0)
            {
                var raster = DetailRasters[p];
                if (raster.Offset != -1)
                {
                    if (raster.Offset < 0 || raster.Spacing <= 0 || !float.IsFinite(raster.Spacing) ||
                        !float.IsFinite(raster.Min) || raster.Step <= 0 || !float.IsFinite(raster.Step) ||
                        !float.IsFinite(raster.OriginX) || !float.IsFinite(raster.OriginZ) || raster.Nx <= 0 || raster.Nz <= 0 ||
                        (long)raster.Offset + (long)raster.Nx * raster.Nz > samples.Length)
                        throw new ArgumentException($"polygon {p} has invalid detail raster");
                    var rasterEnd = (int)((long)raster.Offset + (long)raster.Nx * raster.Nz);
                    int low = ushort.MaxValue, high = 0;
                    for (var i = raster.Offset; i < rasterEnd; i++)
                    {
                        int code = samples[i];
                        low = Math.Min(low, code);
                        high = Math.Max(high, (ushort)(code + 1));
                    }
                    if (high != 0)
                    {
                        float lo = raster.Min + low * raster.Step;
                        float hi = raster.Min + (high - 1) * raster.Step;
                        if (!float.IsFinite(hi)) throw new ArgumentException($"polygon {p} has invalid detail height");
                        minY = MathF.Min(minY, lo);
                        maxY = MathF.Max(maxY, hi);
                        boundsMin.Y = MathF.Min(boundsMin.Y, lo);
                        boundsMax.Y = MathF.Max(boundsMax.Y, hi);
                    }
                }
            }
            PolyMinY[p] = minY;
            PolyMaxY[p] = maxY;
        }
        if (borrowed)
        {
            packed = PackedHeights.TryPack(samples);
            if (packed == null) heights = samples.ToArray();
        }
        else heights = detailHeights ?? [];
        BoundsMin = boundsMin;
        BoundsMax = boundsMax;
    }

    private TileTransfers CheckTransfers(TileTransfers value) => value.PolyStart.Length == PolyCount + 1
        ? value : throw new ArgumentException("transfers do not match the polygons");

    internal bool SharesGeometry(NavTile other) => ReferenceEquals(PolyMinY, other.PolyMinY);

    public NavTile WithTransfers(TileTransfers transfers)
    {
        var copy = (NavTile)MemberwiseClone();
        copy.transfers = CheckTransfers(transfers);
        return copy;
    }

    public float DetailHeight(int poly, int cell)
    {
        var code = heights is { } dense ? dense[cell] : packed!.Get(cell);
        var raster = DetailRasters[poly];
        return code == ushort.MaxValue ? float.NaN : raster.Min + code * raster.Step;
    }

    public int VertexOf(int poly, int localIndex)
    {
        var start = PolyStart[poly];
        var n = PolyStart[poly + 1] - start;
        return PolyVerts[start + (localIndex % n + n) % n];
    }

    public int EdgeCount(int poly) => PolyStart[poly + 1] - PolyStart[poly];
}
