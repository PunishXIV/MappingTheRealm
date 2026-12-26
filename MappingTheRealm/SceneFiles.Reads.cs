using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace MappingTheRealm.Navigation;

internal static partial class SceneFiles
{
    internal static Func<string, byte[]?> CacheLayoutReads(Func<string, byte[]?> read)
    {
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        return path =>
        {
            if (files.TryGetValue(path, out var cached))
                return cached;

            var data = read(path);
            if (data != null)
                files.Add(path, data);
            return data;
        };
    }

    internal static HashSet<uint> DoorLeaves(byte[] sgb, int scene, out float lift)
    {
        lift = 0;
        var leaves = new HashSet<uint>();
        var actions = Relative(sgb, scene, 0x20);
        if (actions == 0) return leaves;
        CheckCount(sgb, actions, 0x58, 1);
        switch (I32(sgb, actions + 0x18))
        {
            case 2:
                if (I32(sgb, actions + 0x44) == 2)
                {
                    var translation = BitConverter.Int32BitsToSingle(I32(sgb, actions + 0x50));
                    if (translation > 0 && float.IsNormal(translation)) lift = translation;
                }
                foreach (var field in (ReadOnlySpan<int>)[0x40, 0x41, 0x56, 0x57])
                    if (sgb[actions + field] != 0) leaves.Add(sgb[actions + field]);
                break;
            case 3:
                var folder = Relative(sgb, scene, 0x10);
                if (folder == 0) break;
                var timelines = Relative(sgb, folder, 0);
                var count = I32(sgb, folder + 4);
                CheckCount(sgb, timelines, count, 0x2C);
                for (var i = 0; i < count; ++i)
                {
                    var timeline = timelines + i * 0x2C;
                    if (U32(sgb, timeline) is var id && id != sgb[actions + 1] && id != sgb[actions + 2]) continue;
                    var members = Relative(sgb, timeline, 8);
                    var memberCount = I32(sgb, timeline + 12);
                    CheckCount(sgb, members, memberCount, 8);
                    for (var j = 0; j < memberCount; ++j)
                        leaves.Add(U32(sgb, members + j * 8 + 4));
                }
                break;
        }
        return leaves;
    }

    private static int Relative(byte[] data, int start, int field)
    {
        var delta = I32(data, start + field);
        return delta == 0 ? 0 : checked(start + delta);
    }

    private static void CheckCount(byte[] data, int offset, int count, int stride)
    {
        if (offset < 0 || count < 0 || (long)count * stride > data.Length - offset)
            throw new InvalidDataException("Scene file offset is outside file bounds.");
    }

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
    private static int I32(byte[] data, int offset) => BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
}
