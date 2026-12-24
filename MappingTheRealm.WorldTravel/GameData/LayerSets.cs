using System.Buffers.Binary;

namespace MappingTheRealm.WorldTravel.GameData;

internal static class LayerSets
{
    private const uint SceneSection = 0x314E4353;
    private const int EntrySize = 0x1C;

    internal static Dictionary<uint, uint> Read(ReadOnlySpan<byte> lvb)
    {
        var result = new Dictionary<uint, uint>();
        var section = 12;
        for (var i = UInt(lvb, 8); i > 0; i--)
        {
            if (UInt(lvb, section) == SceneSection)
            {
                var scene = section + 8;
                var offset = Int(lvb, scene + 0x0C);
                if (offset <= 0) break;
                var list = scene + offset;
                var entry = list + Int(lvb, list);
                for (var left = Int(lvb, list + 4); left > 0; left--, entry += EntrySize)
                    result[UInt(lvb, entry + 4)] = BinaryPrimitives.ReadUInt16LittleEndian(lvb[(entry + 0x10)..]);
                break;
            }
            section += Int(lvb, section + 4);
        }
        return result;
    }

    internal static bool BelongsElsewhere(IReadOnlyList<uint> layer, Dictionary<uint, uint> sets, uint territory) =>
        layer.Count != 0 && layer.All(id => sets.TryGetValue(id, out var owner) && owner != 0 && owner != territory);

    private static uint UInt(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static int Int(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data[offset..]);
}
