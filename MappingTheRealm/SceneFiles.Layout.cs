using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using DoorState = Lumina.Data.Parsing.Layer.DoorState;

namespace MappingTheRealm.Navigation;

internal static partial class SceneFiles
{
    private sealed class PoseIndex(int capacity)
    {
        internal readonly Dictionary<ulong, Transform> Values = new(capacity);
        private HashSet<ulong>? ambiguous;

        internal void Add(in BackgroundPart part)
        {
            if (ambiguous?.Contains(part.Key) == true || Values.TryAdd(part.Key, part.Transform))
                return;

            var previous = Values[part.Key];
            if (previous.Translation == part.Transform.Translation && previous.Rotation == part.Transform.Rotation &&
                previous.Scale == part.Transform.Scale)
                Values[part.Key] = part.Transform;
            else
            {
                Values.Remove(part.Key);
                (ambiguous ??= []).Add(part.Key);
            }
        }
    }

    private readonly ref struct LayoutReader(SceneDefinition? result, PoseIndex? poses, uint filterKey,
        ReadOnlySpan<(ushort Id, ushort Phase)> phases, Func<string, byte[]?> readFile)
    {
        private readonly ReadOnlySpan<(ushort Id, ushort Phase)> festivals = phases;

        internal void Read(uint territory)
        {
            var bg = TerritoryBg(territory, readFile);
            var lvb = ReadRequired(readFile, $"bg/{bg}.lvb");
            FillScene(lvb, Section(lvb, 0x314E4353), 0, 32, default);
        }

        private void FillScene(byte[] data, int scene, ulong parentKey, int childShift, Transform parent, DoorState? door = null,
            HashSet<uint>? leaves = null, float lift = 0, Motion motion = Motion.None)
        {
            var timelines = parentKey == 0 || result == null ? null : TimelineMotion(data, scene);
            if (parentKey == 0)
            {
                var general = Relative(data, scene, 8);
                if (general != 0)
                {
                    var terrain = CStringRelative(data, general, 4);
                    if (terrain.Length != 0)
                        result?.Terrains.Add($"{terrain}/collision");
                }
            }
            var embedded = Relative(data, scene, 0);
            var embeddedCount = I32(data, scene + 4);
            CheckCount(data, embedded, embeddedCount, 16);
            for (var i = 0; i < embeddedCount; ++i)
                FillGroup(data, embedded + i * 16, parentKey, childShift, parent, door, leaves, lift, motion, timelines);
            var resources = Relative(data, scene, 0x14);
            var resourceCount = I32(data, scene + 0x18);
            CheckCount(data, resources, resourceCount, 4);
            for (var i = 0; i < resourceCount; ++i)
            {
                var path = CString(data, checked(resources + I32(data, resources + i * 4)));
                var groupFile = readFile(path);
                if (groupFile == null) continue;
                FillGroup(groupFile, Section(groupFile, 0x3150474C), parentKey, childShift, parent, door, leaves, lift, motion, timelines);
            }
        }

        private static ReadOnlySpan<byte> MeshPath(byte[] data, int instance, int field)
        {
            var offset = Relative(data, instance, field);
            return offset == 0 ? default : StringBytes(data, offset);
        }

        private uint RegisterMesh(ReadOnlySpan<byte> path, bool background)
        {
            if (result == null || path.IsEmpty) return 0;
            var name = Encoding.UTF8.GetString(path);
            var crc = PathCrc(name);
            if (background || crc != 0) result.MeshPaths[crc] = name;
            return crc;
        }

        private static bool HasDoorRange(byte[] data, int scene)
        {
            var groups = Relative(data, scene, 0);
            var groupCount = I32(data, scene + 4);
            CheckCount(data, groups, groupCount, 16);
            for (var i = 0; i < groupCount; ++i)
            {
                var layers = Relative(data, groups + i * 16, 8);
                var layerCount = I32(data, groups + i * 16 + 12);
                CheckCount(data, layers, layerCount, 4);
                for (var j = 0; j < layerCount; ++j)
                {
                    var layer = checked(layers + I32(data, layers + j * 4));
                    var instances = Relative(data, layer, 8);
                    var instanceCount = I32(data, layer + 12);
                    CheckCount(data, instances, instanceCount, 4);
                    for (var k = 0; k < instanceCount; ++k)
                        if ((InstanceType)U32(data, checked(instances + I32(data, instances + k * 4))) == InstanceType.DoorRange)
                            return true;
                }
            }
            return false;
        }

        private void FillGroup(byte[] data, int group, ulong parentKey, int childShift, Transform parent, DoorState? door,
            HashSet<uint>? leaves, float lift, Motion inherited, Dictionary<uint, Motion>? timelines)
        {
            var offsets = Relative(data, group, 8);
            var count = I32(data, group + 12);
            CheckCount(data, offsets, count, 4);
            for (var i = 0; i < count; ++i)
            {
                var layer = checked(offsets + I32(data, offsets + i * 4));
                var festival = U16(data, layer + 0x18);
                var phase = U16(data, layer + 0x1A);
                if (!FestivalActive(festival, phase, festivals) || !FilterActive(data, layer, filterKey))
                    continue;
                if (festival != 0)
                    result?.FestivalLayers.Add(((uint)phase << 16) | festival);
                var instances = Relative(data, layer, 8);
                var instanceCount = I32(data, layer + 12);
                CheckCount(data, instances, instanceCount, 4);
                for (var j = 0; j < instanceCount; ++j)
                {
                    var instance = checked(instances + I32(data, instances + j * 4));
                    var id = U32(data, instance + 4);
                    var key = parentKey == 0 ? (ulong)id << 32 : parentKey | (ulong)id << childShift;
                    var local = FileTransform(data, instance + 12, out var euler);
                    var type = (InstanceType)U32(data, instance);
                    var motion = inherited | (timelines?.GetValueOrDefault(id) ?? Motion.None);
                    var leaf = type == InstanceType.BgPart && leaves?.Contains(id) == true;
                    if (leaf && lift > 0) local.Translation.Y += lift;
                    if (result is FileScene comparison)
                        comparison.EulerAngles[key] = (euler, local, parent, parentKey != 0);
                    var transform = Compose(local, parent, parentKey != 0);
                    switch (type)
                    {
                        case InstanceType.SharedGroup:
                        case InstanceType.HelperObject:
                        {
                            if (childShift < 8)
                                break;
                            var path = CStringRelative(data, instance, 0x30);
                            if (path.Length == 0)
                                break;
                            if (parentKey == 0 && type == InstanceType.SharedGroup && result?.TerritoryID is 1252 or 1346 &&
                                path.StartsWith("bgcommon/world/mkd/shared/for_bg/sgbg_w_mkd_col", StringComparison.Ordinal))
                                result.EncounterArenas[id] = transform.Translation;
                            if (parentKey == 0 && type == InstanceType.SharedGroup && result is FileScene file &&
                                path.Contains("/hou/dyna/house/", StringComparison.Ordinal))
                                file.PlotGroups.Add(id);
                            var sgb = readFile(path);
                            if (sgb == null) break;
                            var content = Section(sgb, 0x314E4353);
                            DoorState? state = type == InstanceType.SharedGroup ? (DoorState)I32(data, instance + 0x34) : null;
                            if (state == DoorState.Auto && !HasDoorRange(sgb, content)) state = null;
                            float doorLift = 0;
                            var doorLeaves = state is DoorState.Auto or DoorState.Open ? DoorLeaves(sgb, content, out doorLift) : null;
                            if (result != null) motion |= ControllerMotion(sgb, content, data, instance);
                            FillScene(sgb, content, key, childShift - 8, transform, state, doorLeaves, doorLift, motion);
                            break;
                        }
                        case InstanceType.BgPart:
                        {
                            var kind = I32(data, instance + 0x38);
                            var path = MeshPath(data, instance, 0x34);
                            var analytic = kind == 2;
                            if (!analytic && (kind != 1 || path.IsEmpty))
                                break;
                            uint crc;
                            if (analytic)
                            {
                                var analyticData = Relative(data, instance, 0x4C);
                                if (analyticData == 0)
                                    break;
                                crc = ~Lumina.Misc.Crc32.Get(data.AsSpan(analyticData, 0x50));
                                var shape = FileTransform(data, analyticData + 0x14, out _);
                                shape.Type = I32(data, analyticData + 0x10);
                                var bounds = new LayoutShape(shape, Vector(data, analyticData + 0x38),
                                    Vector(data, analyticData + 0x44));
                                if (result != null) result.AnalyticShapes[crc] = bounds;
                            }
                            else
                                crc = RegisterMesh(path, background: true);
                            var part = new BackgroundPart(key, transform, crc,
                                ((ulong)U32(data, instance + 0x48) << 32) | U32(data, instance + 0x40),
                                ((ulong)U32(data, instance + 0x44) << 32) | U32(data, instance + 0x3C), analytic) { Moving = motion == Motion.Endless };
                            if (result == null) poses!.Add(part);
                            else if (leaf && lift == 0) result.AutoDoorLeaves.Add(key);
                            else
                            {
                                result.BgParts.Add(part);
                                if (leaf) result.RaisedDoorLeaves[key] = new(part,
                                    analytic ? result.AnalyticShapes[crc] : null, analytic ? null : result.MeshPaths[crc]);
                            }
                            break;
                        }
                        case InstanceType.CollisionBox:
                        {
                            if (data[instance + 0x36] == 0)
                                break;
                            var crc = RegisterMesh(MeshPath(data, instance, 0x50), background: false);
                            var collider = new LayoutCollider(key, transform, crc,
                                ((ulong)U32(data, instance + 0x48) << 32) | U32(data, instance + 0x40),
                                ((ulong)U32(data, instance + 0x44) << 32) | U32(data, instance + 0x3C),
                                (ColliderType)I32(data, instance + 0x30)) { Moving = motion == Motion.Endless };
                            if (collider.ConditionalBody)
                                collider = collider with { ClosedDoor = collider.IsDoorBox && door == DoorState.Closed, AutoDoor = door == DoorState.Auto };
                            result?.Colliders.Add(collider);
                            break;
                        }
                        case InstanceType.WaterRange:
                            if (data[instance + 0x36] == 0)
                                break;
                            var water = new WaterVolume(key, transform, (ColliderType)I32(data, instance + 0x30), U16(data, instance + 0x34),
                                (byte)((data[instance + 0x3C] != 0 ? 1 : 0) | (data[instance + 0x3D] != 0 ? 2 : 0)));
                            result?.WaterRanges.Add(water);
                            break;
                        case InstanceType.ExitRange:
                            var exit = new LayoutExit(key, transform, U32(data, instance + 0x48), U16(data, instance + 0x42),
                                U32(data, instance + 0x4C), BitConverter.Int32BitsToSingle(I32(data, instance + 0x50)));
                            result?.ExitRanges.Add(exit);
                            break;
                        case InstanceType.MapRange:
                            if (data[instance + 0x36] != 0)
                                result?.MapRanges.Add(new(key, transform, (ColliderType)I32(data, instance + 0x30)));
                            break;
                        case InstanceType.PopRange:
                            if (result != null) result.PopRanges[(uint)(key >> 32)] = transform.Translation;
                            break;
                        case InstanceType.EventRange:
                            result?.EventRanges.Add(new(key, transform));
                            break;
                        case InstanceType.ClientPath:
                        {
                            var countPoints = I32(data, instance + 0x34);
                            if (countPoints < 2)
                                break;
                            var pointsOffset = Relative(data, instance, 0x30);
                            CheckCount(data, pointsOffset, countPoints, 16);
                            if (result == null) break;
                            var points = new Vector3[countPoints];
                            for (var p = 0; p < countPoints; ++p)
                                points[p] = Vector3.Transform(Vector(data, pointsOffset + p * 16) * transform.Scale, transform.Rotation) + transform.Translation;
                            result.ClientPaths.Add(new(key, points));
                            break;
                        }
                    }
                }
            }
        }
    }
}
