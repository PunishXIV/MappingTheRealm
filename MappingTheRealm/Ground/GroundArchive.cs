using MappingTheRealm.Ground.Build;
using MappingTheRealm.IO;
using System.IO;
using System.Threading;

namespace MappingTheRealm.Navigation.Terrain;

internal sealed record GroundArchive(string FileName, uint Territory, ulong Scene, ulong JumpScene,
    bool WithJumps, bool Reachable, int ExpectedTiles)
{
    internal void Validate(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var guard = new MeshFileLock(FileName, token);
        using var polygons = ZoneFile.Open(File.OpenRead(FileName));
        if (polygons.Header != GroundTiles.Header(Territory, Scene))
            throw new InvalidDataException("Ground builder or scene changed.");
        using var index = File.OpenRead(FileName + "tiles");
        var entries = TileReuse.ReadEntries(index);
        var header = GroundTiles.TransferHeader(Territory, JumpScene);
        using var jumps = WithJumps ? TileLayerFile.Open(File.OpenRead(FileName + "jumps")) : null;
        if (jumps != null && (jumps.Kind != TileLayerKind.Jumps || jumps.Header != header))
            throw new InvalidDataException("Jump layer does not match the scene or reachability seeds.");
        using var stream = WithJumps && Reachable ? File.OpenRead(FileName + "waves") : null;
        var waves = stream == null ? null : TileReuse.ReadWaves(stream, header)
            ?? throw new InvalidDataException("Wave cache header mismatch.");
        int count = 0;
        foreach (var (x, z) in polygons.Tiles)
        {
            token.ThrowIfCancellationRequested();
            if (!entries.TryGetValue((x, z), out var entry) || entry.Neighbours.Length != 8 ||
                !polygons.TryRead(x, z, out var tile) ||
                entry.Mesh != (tile == null ? TileReuse.Absent : GroundTiles.MeshHash(tile)))
                throw new InvalidDataException($"Ground index mismatch at ({x}, {z}).");
            count++;
            if (tile == null) continue;
            if (tile.Id != TileBuilder.TileId(x, z))
                throw new InvalidDataException($"Incorrect tile ID at ({x}, {z}).");
            if (jumps == null) continue;
            if (!jumps.TryRead(x, z, out var mesh, out var raw) || mesh != entry.Mesh)
                throw new InvalidDataException($"Jump layer mismatch at ({x}, {z}).");
            _ = TransferBlob.Decode(raw, tile.Id, tile.PolyCount);
            if (waves != null && (!waves.TryGetValue((x, z), out var wave) ||
                wave.Mesh != entry.Mesh || wave.Processed.Length != tile.PolyCount))
                throw new InvalidDataException($"Wave mismatch at ({x}, {z}).");
        }
        if (count != entries.Count || count != ExpectedTiles)
            throw new InvalidDataException($"Expected {ExpectedTiles} tiles, found {count} with {entries.Count} index entries.");
    }
}
