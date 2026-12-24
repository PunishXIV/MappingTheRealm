using System.Text;
using Lumina.Data;
using Lumina.Data.Parsing.Layer;

namespace MappingTheRealm.WorldTravel.GameData;

internal sealed class NavigationLgbFile : FileResource
{
    private static readonly int CompactChunkOffset   = 0x0C;
    private static readonly int AlternateChunkOffset = 0x20;
    private static readonly int AlternateGroupOffset = 0x30;

    private const int IncludeOperation = 1;
    private readonly Dictionary<uint, uint[]> layerSets = [];

    internal LayerCommon.Layer[] Layers { get; private set; } = [];

    internal IReadOnlyList<uint> SetsOf(LayerCommon.Layer layer) => layerSets.GetValueOrDefault(layer.LayerId, []);

    public override void LoadFile()
    {
        if (!HasFourCc(0, "LGB1"))
            throw new InvalidDataException("Invalid LGB1 header.");

        if (HasFourCc(CompactChunkOffset, "LGP1"))
        {
            LoadCompactLayout();
            return;
        }

        if (HasFourCc(AlternateChunkOffset, "LGP1"))
        {
            LoadAlternatePlannerLayout();
            return;
        }

        throw new InvalidDataException("Unsupported LGB layout: LGP1 section not found at a known offset.");
    }

    private void LoadCompactLayout()
    {
        EnsureRange(CompactChunkOffset, 24, "compact layer-group header");
        Reader.Position = CompactChunkOffset + 8;

        var groupStart = Reader.Position;
        _ = Reader.ReadUInt32();
        var nameOffset = Reader.ReadInt32();
        _ = Reader.ReadInt32();
        var layerCount = Reader.ReadInt32();
        var tableStart = Reader.Position;
        _ = ReadNullTerminatedString(groupStart + nameOffset, "layer-group name");

        LoadCompactLayers(tableStart, layerCount);
    }

    private void LoadAlternatePlannerLayout()
    {
        EnsureRange(AlternateGroupOffset, 16, "alternate planner layer-group header");
        Reader.Position = AlternateGroupOffset;

        _ = Reader.ReadUInt32();
        var nameOffset       = Reader.ReadInt32();
        var layerTableOffset = Reader.ReadInt32();
        var layerCount       = Reader.ReadInt32();
        var tableStart       = checked((long)AlternateGroupOffset      + layerTableOffset);
        _ = ReadNullTerminatedString(AlternateGroupOffset + nameOffset, "legacy layer-group name");

        var layerPositions = ReadOffsetTable(tableStart, layerCount, "layer-offset table");
        Layers = new LayerCommon.Layer[layerPositions.Length];
        for (var i = 0; i < layerPositions.Length; i++)
        {
            var layerPosition = layerPositions[i];
            EnsureRange(layerPosition, 16, $"legacy layer {i} header");
            Reader.Position = layerPosition;

            var id                  = Reader.ReadUInt32();
            var layerNameOffset     = Reader.ReadInt32();
            var instanceTableOffset = Reader.ReadInt32();
            var instanceCount       = Reader.ReadInt32();
            if (instanceCount < 0 || instanceCount > Data.Length / sizeof(int))
                throw new InvalidDataException($"Invalid legacy layer {i} instance count: {instanceCount}.");

            var name = ReadNullTerminatedString(layerPosition + layerNameOffset, $"legacy layer {i} name");
            var instanceTableStart = checked(layerPosition + instanceTableOffset);
            var instancePositions  = ReadOffsetTable(instanceTableStart, instanceCount, $"legacy layer {i} instance table");
            var instanceObjects    = new LayerCommon.InstanceObject[instancePositions.Length];
            for (var j = 0; j < instancePositions.Length; j++)
            {
                Reader.Position    = instancePositions[j];
                instanceObjects[j] = LayerCommon.InstanceObject.Read(Reader);
            }

            Layers[i] = new LayerCommon.Layer
                        {
                                LayerId                   = id,
                                Name                      = name,
                                InstanceObjectCount       = instanceCount,
                                InstanceObjects           = instanceObjects,
                                LayerSetReferences        = [],
                                OBSetReferencedList       = [],
                                OBSetEnableReferencedList = []
                        };
        }
    }

    private void LoadCompactLayers(long tableStart, int layerCount)
    {
        var layerPositions = ReadOffsetTable(tableStart, layerCount, "layer-offset table");
        Layers = new LayerCommon.Layer[layerPositions.Length];
        for (var i = 0; i < layerPositions.Length; i++)
        {
            Reader.Position = layerPositions[i];
            Layers[i]       = LayerCommon.Layer.Read(Reader);
            if (ReadLayerSets(layerPositions[i]) is { Length: > 0 } sets)
                layerSets[Layers[i].LayerId] = sets;
        }
    }

    private uint[] ReadLayerSets(long layerPosition)
    {
        Reader.Position = layerPosition + 0x14;
        var offset = Reader.ReadInt32();
        if (offset == 0) return [];

        var filter = layerPosition + offset;
        Reader.Position = filter;
        var operation = Reader.ReadInt32();
        var entries   = Reader.ReadInt32();
        var count     = Reader.ReadInt32();
        if (operation != IncludeOperation || count <= 0) return [];

        EnsureRange(filter + entries, (long)count * sizeof(uint), "layer-set list");
        Reader.Position = filter + entries;
        var sets = new uint[count];
        for (var i = 0; i < count; i++)
            sets[i] = Reader.ReadUInt32();
        return sets;
    }

    private long[] ReadOffsetTable(long tableStart, int entryCount, string description)
    {
        if (entryCount < 0 || entryCount > Data.Length / sizeof(int))
            throw new InvalidDataException($"Invalid LGB {description} entry count: {entryCount}.");

        EnsureRange(tableStart, checked((long)entryCount * sizeof(int)), description);

        var positions = new long[entryCount];
        Reader.Position = tableStart;
        var offsets = Reader.ReadInt32Array(entryCount);

        for (var i = 0; i < offsets.Length; i++)
        {
            var position = checked(tableStart + offsets[i]);
            EnsureRange(position, 1, $"{description} entry {i}");
            positions[i] = position;
        }

        return positions;
    }

    private string ReadNullTerminatedString(long offset, string description)
    {
        EnsureRange(offset, 1, description);
        var end = offset;
        while (end < Data.Length && Data[end] != 0)
            end++;
        if (end == Data.Length)
            throw new InvalidDataException($"LGB {description} is not null-terminated.");

        return Encoding.UTF8.GetString(Data, checked((int)offset), checked((int)(end - offset)));
    }

    private bool HasFourCc(int offset, string value)
    {
        if (offset < 0 || offset + 4 > Data.Length)
            return false;

        return Data[offset]     == value[0] &&
               Data[offset + 1] == value[1] &&
               Data[offset + 2] == value[2] &&
               Data[offset + 3] == value[3];
    }

    private void EnsureRange(long offset, long length, string description)
    {
        if (offset < 0 || length < 0 || offset > Data.Length || length > Data.Length - offset)
            throw new InvalidDataException($"LGB {description} is outside file bounds.");
    }
}
