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

    [Flags]
    private enum Motion { None, Endless, Event }

    private static Dictionary<uint, Motion>? TimelineMotion(byte[] sgb, int scene)
    {
        var folder = Relative(sgb, scene, 0x10);
        if (folder == 0) return null;
        var timelines = Relative(sgb, folder, 0);
        var count = I32(sgb, folder + 4);
        CheckCount(sgb, timelines, count, 0x2C);
        Dictionary<uint, Motion>? result = null;
        for (var i = 0; i < count; ++i)
        {
            var timeline = timelines + i * 0x2C;
            if (!MovesMembers(sgb, Relative(sgb, timeline, 0x14))) continue;
            var motion = sgb[timeline + 0x20] != 0 && sgb[timeline + 0x21] != 0 ? Motion.Endless : Motion.Event;
            var members = Relative(sgb, timeline, 8);
            var memberCount = I32(sgb, timeline + 12);
            CheckCount(sgb, members, memberCount, 8);
            result ??= [];
            for (var j = 0; j < memberCount; ++j)
            {
                var id = U32(sgb, members + j * 8 + 4);
                result[id] = result.GetValueOrDefault(id) | motion;
            }
        }
        return result;
    }

    private static bool MovesMembers(byte[] sgb, int timeline)
    {
        const uint header = 0x424C4D54, movement = 0x33313043;
        if (timeline <= 0 || timeline > sgb.Length - 12 || U32(sgb, timeline) != header) return false;
        var count = I32(sgb, timeline + 8);
        for (int i = 0, node = timeline + 12; i < count && node <= sgb.Length - 8; ++i)
        {
            if (U32(sgb, node) == movement) return true;
            var size = I32(sgb, node + 4);
            if (size <= 0 || size > sgb.Length - node) return false;
            node += size;
        }
        return false;
    }

    private static Motion ControllerMotion(byte[] sgb, int scene, byte[] data, int instance)
    {
        var actions = Relative(sgb, scene, 0x20);
        if (actions == 0) return Motion.None;
        var list = Relative(sgb, actions, 0x20);
        if (list == 0) return Motion.None;
        var controllers = Relative(sgb, list, 0);
        var count = I32(sgb, list + 4);
        CheckCount(sgb, controllers, count, 4);
        for (var i = 0; i < count; ++i)
            if (I32(sgb, checked(controllers + I32(sgb, controllers + i * 4))) switch
                {
                    2 => I32(data, instance + 0x40) == (int)Lumina.Data.Parsing.Layer.RotationState.Rounding,
                    5 => I32(data, instance + 0x54) == (int)Lumina.Data.Parsing.Layer.TransformState.TransformStatePlay,
                    _ => false
                })
                return Motion.Endless;
        return Motion.None;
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
