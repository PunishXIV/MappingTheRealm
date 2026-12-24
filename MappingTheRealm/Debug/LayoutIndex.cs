using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using System;
using System.Collections.Generic;
using System.IO;

namespace MappingTheRealm.Navigation;

internal static partial class SceneFiles
{
    internal readonly record struct LayoutEntry(int Group, ushort Layer, InstanceType Type, bool Expected);

    internal sealed class LayoutIndex(Func<string, byte[]?> read, Action<string> report)
    {
        private readonly Dictionary<string, byte[]?> prefabs = new(StringComparer.Ordinal);
        private readonly Dictionary<ulong, LayoutEntry> entries = [];
        private readonly HashSet<string> missing = new(StringComparer.Ordinal);
        private string? source;
        private uint selected;
        private (ushort Id, ushort Phase)[] active = [];

        internal void Reset()
        {
            source = null;
            entries.Clear();
            missing.Clear();
        }

        private byte[]? Load(string path)
        {
            var bytes = read(path);
            if (bytes == null)
                missing.Add(path);
            return bytes;
        }

        private bool ResourcesChanged()
        {
            foreach (var path in missing)
                if (read(path) != null)
                    return true;
            return false;
        }

        internal Dictionary<ulong, LayoutEntry> Scan(string path, uint filter, ReadOnlySpan<(ushort Id, ushort Phase)> festivals)
        {
            if (path == source && selected == filter && festivals.SequenceEqual(active) && !ResourcesChanged())
                return entries;

            Reset();
            if (Load(path) is not { } data)
                return entries;

            try
            {
                int scene = Section(data, 0x314E4353);
                int embedded = Relative(data, scene, 0);
                int groups = I32(data, scene + 4);
                CheckCount(data, embedded, groups, 16);
                for (int i = 0; i < groups; i++)
                    Group(data, embedded + i * 16, filter, festivals);

                int resources = Relative(data, scene, 0x14);
                int count = I32(data, scene + 0x18);
                CheckCount(data, resources, count, 4);
                for (int i = 0; i < count; i++)
                {
                    var resource = CString(data, checked(resources + I32(data, resources + i * 4)));
                    if (Load(resource) is { } file)
                        Group(file, Section(file, 0x3150474C), filter, festivals);
                }
                selected = filter;
                active = festivals.ToArray();
                source = path;
            }
            catch (Exception ex) when (ex is InvalidDataException or ArgumentOutOfRangeException or OverflowException)
            {
                report($"Invalid layout in {path}: {ex.Message}");
            }
            finally
            {
                prefabs.Clear();
            }
            return entries;
        }

        private void Group(byte[] data, int group, uint filter, ReadOnlySpan<(ushort Id, ushort Phase)> festivals)
        {
            int id = I32(data, group);
            int offsets = Relative(data, group, 8);
            int count = I32(data, group + 12);
            CheckCount(data, offsets, count, 4);
            for (int i = 0; i < count; i++)
            {
                int layer = checked(offsets + I32(data, offsets + i * 4));
                bool active = FestivalActive(U16(data, layer + 0x18), U16(data, layer + 0x1A), festivals)
                    && FilterActive(data, layer, filter);
                Instances(data, layer, new(id, U16(data, layer), default, active), 0, 32);
            }
        }

        private void Instances(byte[] data, int layer, LayoutEntry owner, ulong parent, int shift)
        {
            int offsets = Relative(data, layer, 8);
            int count = I32(data, layer + 12);
            CheckCount(data, offsets, count, 4);
            for (int i = 0; i < count; i++)
            {
                int instance = checked(offsets + I32(data, offsets + i * 4));
                uint id = U32(data, instance + 4);
                ulong key = parent == 0 ? (ulong)id << 32 : parent | (id << shift);
                var type = (InstanceType)U32(data, instance);
                if (!entries.TryAdd(key, owner with { Type = type }))
                {
                    report($"Duplicate instances with key {key:X16}");
                    continue;
                }

                if (shift < 8 || type is not (InstanceType.SharedGroup or InstanceType.HelperObject))
                    continue;
                var path = CStringRelative(data, instance, 0x30);
                if (!prefabs.TryGetValue(path, out var file))
                    prefabs[path] = file = Load(path);
                if (file == null)
                    continue;
                int nested = PrefabLayer(file, key);
                if (nested != 0)
                    Instances(file, nested, owner, key, shift - 8);
            }
        }

        private int PrefabLayer(byte[] data, ulong key)
        {
            int scene = Section(data, 0x314E4353);
            int resources = I32(data, scene + 0x18);
            if (resources != 0)
                report($"Prefab {key:X} has {resources} layer group resources");
            int groups = I32(data, scene + 4);
            if (groups != 1)
            {
                report($"Prefab {key:X} has {groups} embedded layer groups");
                return 0;
            }
            int group = Relative(data, scene, 0);
            int layers = I32(data, group + 12);
            if (layers != 1)
            {
                report($"Prefab {key:X} has {layers} layers");
                return 0;
            }
            int offsets = Relative(data, group, 8);
            return checked(offsets + I32(data, offsets));
        }
    }
}
