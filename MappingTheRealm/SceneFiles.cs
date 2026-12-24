using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace MappingTheRealm.Navigation;

internal static partial class SceneFiles
{
    internal sealed class FileScene : SceneDefinition
    {
        internal readonly HashSet<uint> PlotGroups = [];
        internal readonly Dictionary<ulong, (Vector3 Euler, Transform Local, Transform Parent, bool HaveParent)> EulerAngles = new();
    }

    public static SceneDefinition Fill(uint territory, uint cfc, uint filterKey,
        ReadOnlySpan<(ushort Id, ushort Phase)> festivals, IReadOnlyList<uint> zoneSharedGroups,
        Func<string, byte[]?> readFile)
        => Read(new SceneDefinition(), territory, cfc, filterKey, festivals, zoneSharedGroups, readFile);

    internal static FileScene ForComparison(uint territory, uint cfc, uint filterKey,
        ReadOnlySpan<(ushort Id, ushort Phase)> festivals, IReadOnlyList<uint> zoneSharedGroups,
        Func<string, byte[]?> readFile)
        => Read(new FileScene(), territory, cfc, filterKey, festivals, zoneSharedGroups, readFile);

    private static T Read<T>(T result, uint territory, uint cfc, uint filterKey,
        ReadOnlySpan<(ushort Id, ushort Phase)> festivals, IReadOnlyList<uint> zoneSharedGroups,
        Func<string, byte[]?> readFile) where T : SceneDefinition
    {
        result.TerritoryID = territory;
        result.CFCID = cfc;
        for (var i = 0; i < zoneSharedGroups.Count; ++i)
            result.ZoneSGs.Add(zoneSharedGroups[i]);
        new LayoutReader(result, null, filterKey, festivals, readFile).Read(territory);
        return result;
    }

    internal static Dictionary<ulong, Transform> PartPoses(uint territory, uint filterKey,
        SceneDefinition live, Func<string, byte[]?> readFile)
    {
        var poses = new PoseIndex(live.BgParts.Count);
        new LayoutReader(null, poses, filterKey, live.FestivalPhases(), readFile).Read(territory);
        return poses.Values;
    }

    public static HashSet<ulong> MovingGroupKeys(uint territory, Func<string, byte[]?> readFile)
    {
        var keys = new HashSet<ulong>();
        var lvb = ReadRequired(readFile, $"bg/{TerritoryBg(territory, readFile)}.lvb");
        ScanMovingScene(keys, lvb, Section(lvb, 0x314E4353), readFile, 0, 32);
        return keys;
    }

    private static void ScanMovingScene(HashSet<ulong> keys, byte[] data, int scene,
        Func<string, byte[]?> readFile, ulong parentKey, int childShift)
    {
        var embedded = Relative(data, scene, 0);
        var embeddedCount = I32(data, scene + 4);
        CheckCount(data, embedded, embeddedCount, 16);
        for (var i = 0; i < embeddedCount; ++i)
            ScanMovingGroup(keys, data, embedded + i * 16, readFile, parentKey, childShift);
        var resources = Relative(data, scene, 0x14);
        var resourceCount = I32(data, scene + 0x18);
        CheckCount(data, resources, resourceCount, 4);
        for (var i = 0; i < resourceCount; ++i)
        {
            var path = CString(data, checked(resources + I32(data, resources + i * 4)));
            var groupFile = readFile(path);
            if (groupFile != null)
                ScanMovingGroup(keys, groupFile, Section(groupFile, 0x3150474C), readFile, parentKey, childShift);
        }
    }

    private static void ScanMovingGroup(HashSet<ulong> keys, byte[] data, int group,
        Func<string, byte[]?> readFile, ulong parentKey, int childShift)
    {
        var offsets = Relative(data, group, 8);
        var count = I32(data, group + 12);
        CheckCount(data, offsets, count, 4);
        for (var i = 0; i < count; ++i)
        {
            var layer = checked(offsets + I32(data, offsets + i * 4));
            var instances = Relative(data, layer, 8);
            var instanceCount = I32(data, layer + 12);
            CheckCount(data, instances, instanceCount, 4);
            for (var j = 0; j < instanceCount; ++j)
            {
                var instance = checked(instances + I32(data, instances + j * 4));
                var type = (InstanceType)U32(data, instance);
                if (type is not (InstanceType.SharedGroup or InstanceType.HelperObject)) continue;
                var id = U32(data, instance + 4);
                var key = parentKey == 0 ? (ulong)id << 32 : parentKey | (ulong)id << childShift;
                if (type == InstanceType.SharedGroup)
                {
                    CheckCount(data, instance, 0x50, 1);
                    if (U32(data, instance + 0x48) != 0)
                    {
                        var settings = Relative(data, instance, 0x4C);
                        if (settings != 0)
                        {
                            CheckCount(data, settings, 8, 1);
                            if (I32(data, settings) == (int)Lumina.Data.Parsing.Layer.MovePathMode.SharedGroupAction &&
                                I32(data, settings + 4) != 0)
                                keys.Add(key);
                        }
                    }
                }
                if (childShift < 8) continue;
                var path = CStringRelative(data, instance, 0x30);
                if (path.Length == 0) continue;
                var sgb = readFile(path);
                if (sgb != null)
                    ScanMovingScene(keys, sgb, Section(sgb, 0x314E4353), readFile, key, childShift - 8);
            }
        }
    }

    private static string TerritoryBg(uint territory, Func<string, byte[]?> readFile)
    {
        var exh = ReadRequired(readFile, "exd/territorytype.exh");
        if (exh.Length < 32 || Encoding.ASCII.GetString(exh, 0, 4) != "EXHF")
            throw new InvalidDataException("Invalid TerritoryType EXH.");
        var columns = U16BE(exh, 8);
        var pages = U16BE(exh, 10);
        var bgOffset = U16BE(exh, 32 + 4 + 2);
        if (U16BE(exh, 32 + 4) != 0 || bgOffset != 4)
            throw new InvalidDataException("TerritoryType.Bg column schema changed.");
        var dataOffset = U16BE(exh, 6);
        for (var i = 0; i < pages; ++i)
        {
            var page = 32 + columns * 4 + i * 8;
            var start = U32BE(exh, page);
            if (territory < start || territory >= start + U32BE(exh, page + 4))
                continue;
            var exd = readFile($"exd/territorytype_{start}.exd") ??
                readFile($"exd/territorytype_{start}_en.exd") ??
                throw new FileNotFoundException($"TerritoryType EXD page {start} is missing.");
            if (exd.Length < 32 || Encoding.ASCII.GetString(exd, 0, 4) != "EXDF")
                throw new InvalidDataException("Invalid TerritoryType EXD.");
            var indexSize = checked((int)U32BE(exd, 8));
            for (var row = 32; row < 32 + indexSize; row += 8)
            {
                if (U32BE(exd, row) != territory)
                    continue;
                var offset = checked((int)U32BE(exd, row + 4)) + 6;
                var pathOffset = checked(offset + dataOffset + (int)U32BE(exd, offset + bgOffset));
                return CString(exd, pathOffset);
            }
            break;
        }
        throw new InvalidDataException($"TerritoryType {territory} has no Bg row.");
    }

    private static bool FestivalActive(ushort id, ushort phase, ReadOnlySpan<(ushort Id, ushort Phase)> festivals)
    {
        if (id == 0) return true;
        for (var i = 0; i < festivals.Length; ++i)
            if (festivals[i].Id == id && (phase == 0 || festivals[i].Phase == phase))
                return true;
        return false;
    }

    private static bool FilterActive(byte[] data, int layer, uint filterKey)
    {
        var filter = Relative(data, layer, 0x14);
        if (filter == 0) return true;
        var operation = I32(data, filter);
        if (operation is not (1 or 2)) return true;
        var entries = Relative(data, filter, 4);
        var count = I32(data, filter + 8);
        CheckCount(data, entries, count, 4);
        for (var i = 0; i < count; ++i)
            if (U32(data, entries + i * 4) == filterKey)
                return operation == 1;
        return operation == 2;
    }

    private static Transform FileTransform(byte[] data, int offset, out Vector3 euler)
    {
        euler = Vector(data, offset + 12);
        return new Transform
        {
            Translation = Vector(data, offset),
            Rotation = EulerRotation(euler, 5),
            Scale = Vector(data, offset + 24)
        };
    }

    internal static Transform Compose(Transform local, Transform parent, bool haveParent)
    {
        if (!haveParent) return local;
        var matrix = local.Compose() * parent.Compose();
        if (Matrix4x4.Decompose(matrix, out var scale, out var rotation, out var translation))
            return new Transform { Translation = translation, Rotation = rotation, Scale = scale };
        return new Transform
        {
            Translation = matrix.Translation,
            Rotation = MappingTheRealm.Geometry.GameRotation.OfProduct(matrix),
            Scale = local.Scale * parent.Scale
        };
    }

    internal static Quaternion EulerRotation(Vector3 euler, int order)
    {
        var x = Quaternion.CreateFromAxisAngle(Vector3.UnitX, euler.X);
        var y = Quaternion.CreateFromAxisAngle(Vector3.UnitY, euler.Y);
        var z = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, euler.Z);
        return order switch
        {
            0 => x * y * z,
            1 => x * z * y,
            2 => y * x * z,
            3 => y * z * x,
            4 => z * x * y,
            _ => z * y * x
        };
    }

    private static uint PathCrc(string path) => ~Lumina.Misc.Crc32.Get(path);

    private static byte[] ReadRequired(Func<string, byte[]?> readFile, string path) =>
        readFile(path) ?? throw new FileNotFoundException($"Scene file is missing: {path}");

    private static int Section(byte[] data, uint magic)
    {
        if (data.Length < 12) throw new InvalidDataException("Scene file has no header.");
        var offset = 12;
        var count = U32(data, 8);
        for (var i = 0; i < count; ++i)
        {
            var sectionMagic = U32(data, offset);
            var length = checked((int)U32(data, offset + 4));
            CheckCount(data, offset, length, 1);
            if (sectionMagic == magic) return offset + 8;
            offset = checked(offset + length);
        }
        throw new InvalidDataException($"Scene section {magic:X8} is missing.");
    }

    private static string CStringRelative(byte[] data, int start, int offsetField)
    {
        var offset = Relative(data, start, offsetField);
        return offset == 0 ? "" : CString(data, offset);
    }

    private static string CString(byte[] data, int offset) => Encoding.UTF8.GetString(StringBytes(data, offset));

    private static ReadOnlySpan<byte> StringBytes(byte[] data, int offset)
    {
        CheckCount(data, offset, 1, 1);
        var end = Array.IndexOf(data, (byte)0, offset);
        if (end < 0) throw new InvalidDataException("Scene string is unterminated.");
        return data.AsSpan(offset, end - offset);
    }

    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));
    private static ushort U16BE(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset, 2));
    private static uint U32BE(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
    private static float F32(byte[] data, int offset) => BitConverter.Int32BitsToSingle(I32(data, offset));
    private static Vector3 Vector(byte[] data, int offset) => new(F32(data, offset), F32(data, offset + 4), F32(data, offset + 8));
}
