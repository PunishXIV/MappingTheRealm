using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace MappingTheRealm.Navigation;

internal static class SceneCompare
{
    private readonly record struct Instance(string Type, Transform Transform, uint Crc, ulong MatId,
        ulong MatMask, bool Analytic, uint DestInstance, ushort DestTerritory);

    public static string Write(SceneDefinition live, SceneFiles.FileScene files, string path,
        uint liveFilterKey, uint fileFilterKey, string liveCacheKey, string fileCacheKey)
    {
        var filterStatus = liveFilterKey == fileFilterKey ? "equal" : "different";
        var zoneStatus = EqualIndices(live.ZoneSGs, files.ZoneSGs) ? "equal" : "different";
        var keyStatus = liveCacheKey == fileCacheKey ? "equal" : "different";
        var liveBaseKey = SceneInputs.BaseKey(liveCacheKey);
        var fileBaseKey = SceneInputs.BaseKey(fileCacheKey);
        var baseStatus = liveBaseKey == fileBaseKey ? "equal" : "different";
        var details = new StringBuilder();
        var total = 0;
        var matched = 0;
        var onlyLive = 0;
        var onlyFiles = 0;
        var different = 0;
        var moved = 0;
        var shapesEqual = 0;
        var shapesDifferent = 0;
        var rotationOrders = new int[7];
        var instanceKinds = new int[3];
        var liveInstances = Instances(live, details, "live", instanceKinds, ref total, ref different);
        var fileInstances = Instances(files, details, "files", instanceKinds, ref total, ref different);
        CompareInstances(live, files, liveInstances, fileInstances, details,
            instanceKinds, rotationOrders,
            ref total, ref matched, ref moved, ref onlyLive, ref onlyFiles, ref different, ref shapesEqual, ref shapesDifferent);
        details.AppendLine($"Rotation order matches (dot >= 1-1e-5): XYZ={rotationOrders[0]}, XZY={rotationOrders[1]}, YXZ={rotationOrders[2]}, YZX={rotationOrders[3]}, ZXY={rotationOrders[4]}, ZYX={rotationOrders[5]}, none={rotationOrders[6]}");
        var instanceStats = Category("instances", (0, 0, 0), total, matched, moved);

        var before = (total, matched, moved);
        CompareValue("TerritoryID", live.TerritoryID, files.TerritoryID, details, ref total, ref matched, ref different);
        CompareValue("CFCID", live.CFCID, files.CFCID, details, ref total, ref matched, ref different);
        var idStats = Category("IDs", before, total, matched, moved);
        before = (total, matched, moved);
        CompareList("FestivalLayers", live.FestivalLayers, files.FestivalLayers, details, ref total, ref matched, ref onlyLive, ref onlyFiles, ref different);
        var festivalStats = Category("festivals", before, total, matched, moved);
        before = (total, matched, moved);
        CompareList("ZoneSGs", live.ZoneSGs, files.ZoneSGs, details, ref total, ref matched, ref onlyLive, ref onlyFiles, ref different);
        var zoneStats = Category("zoneSGs", before, total, matched, moved);
        before = (total, matched, moved);
        CompareList("Terrains", live.Terrains, files.Terrains, details, ref total, ref matched, ref onlyLive, ref onlyFiles, ref different);
        var terrainStats = Category("terrains", before, total, matched, moved);

        before = (total, matched, moved);
        foreach (var (key, value) in live.MeshPaths)
        {
            ++total;
            if (!files.MeshPaths.TryGetValue(key, out var other)) { ++onlyLive; details.AppendLine($"MeshPaths only live {key:X8}: {value}"); }
            else if (value != other) { ++different; details.AppendLine($"MeshPaths {key:X8}: live={value} files={other}"); }
            else ++matched;
        }
        foreach (var (key, value) in files.MeshPaths)
            if (!live.MeshPaths.ContainsKey(key)) { ++total; ++onlyFiles; details.AppendLine($"MeshPaths only files {key:X8}: {value}"); }
        var meshStats = Category("meshPaths", before, total, matched, moved);

        var onlyLiveShapeKeys = 0;
        var onlyFileShapeKeys = 0;
        foreach (var (key, value) in live.AnalyticShapes)
            if (!files.AnalyticShapes.ContainsKey(key)) { ++onlyLiveShapeKeys; details.AppendLine($"AnalyticShapes key only live {key:X8}: {ShapeText(value)}"); }
        foreach (var (key, value) in files.AnalyticShapes)
            if (!live.AnalyticShapes.ContainsKey(key)) { ++onlyFileShapeKeys; details.AppendLine($"AnalyticShapes key only files {key:X8}: {ShapeText(value)}"); }
        details.AppendLine($"AnalyticShapes key differences (informational): only-live={onlyLiveShapeKeys}, only-files={onlyFileShapeKeys}");

        before = (total, matched, moved);
        ComparePositions(live.PopRanges, files.PopRanges, details, ref total, ref matched, ref onlyLive, ref onlyFiles, ref different);
        var popStats = Category("popRanges", before, total, matched, moved);
        before = (total, matched, moved);
        CompareTransforms("EventRanges", live.EventRanges.ConvertAll(r => r.Transform), files.EventRanges.ConvertAll(r => r.Transform), details, ref total, ref matched, ref onlyLive, ref onlyFiles, ref different);
        var eventStats = Category("eventRanges", before, total, matched, moved);
        before = (total, matched, moved);
        ComparePaths(live.ClientPaths.ConvertAll(p => p.Points), files.ClientPaths.ConvertAll(p => p.Points), details, ref total, ref matched, ref onlyLive, ref onlyFiles, ref different);
        var pathStats = Category("clientPaths", before, total, matched, moved);

        var summary = $"Scene compare: total={total}, matched={matched}, moved at runtime={moved}, different={total - matched - moved}, only-live={onlyLive}, only-files={onlyFiles}; " +
            $"{idStats}; {instanceStats} (bg={instanceKinds[0]}, collider={instanceKinds[1]}, exit={instanceKinds[2]}); {festivalStats}; {zoneStats}; {terrainStats}; " +
            $"{meshStats}; shapes resolved equal={shapesEqual} / different={shapesDifferent}; {popStats}; {eventStats}; {pathStats}; " +
            $"inputs: filter={filterStatus}, zoneSGs={zoneStatus}, key={keyStatus}";
        var report = new StringBuilder(summary).AppendLine().AppendLine()
            .AppendLine($"Input filter key ({filterStatus}): live={liveFilterKey:X}, files={fileFilterKey:X}")
            .AppendLine($"Input zone SG indices ({zoneStatus}): live={string.Join('.', live.ZoneSGs)}, files={string.Join('.', files.ZoneSGs)}")
            .AppendLine($"Input cache key ({keyStatus}): live={liveCacheKey}, files={fileCacheKey}")
            .AppendLine($"Input base key ({baseStatus}): live={liveBaseKey}, files={fileBaseKey}")
            .AppendLine()
            .AppendLine($"TerritoryID: live={live.TerritoryID}, files={files.TerritoryID}")
            .AppendLine($"CFCID: live={live.CFCID}, files={files.CFCID}")
            .AppendLine($"FestivalLayers: live={live.FestivalLayers.Count}, files={files.FestivalLayers.Count}")
            .AppendLine($"ZoneSGs: live={live.ZoneSGs.Count}, files={files.ZoneSGs.Count}")
            .AppendLine($"Terrains: live={live.Terrains.Count}, files={files.Terrains.Count}")
            .AppendLine($"AnalyticShapes: live={live.AnalyticShapes.Count}, files={files.AnalyticShapes.Count}")
            .AppendLine($"MeshPaths: live={live.MeshPaths.Count}, files={files.MeshPaths.Count}")
            .AppendLine($"BgParts: live={live.BgParts.Count}, files={files.BgParts.Count}")
            .AppendLine($"Colliders: live={live.Colliders.Count}, files={files.Colliders.Count}")
            .AppendLine($"ExitRanges: live={live.ExitRanges.Count}, files={files.ExitRanges.Count}")
            .AppendLine($"MapRanges: live={live.MapRanges.Count}, files={files.MapRanges.Count}")
            .AppendLine($"PopRanges: live={live.PopRanges.Count}, files={files.PopRanges.Count}")
            .AppendLine($"EventRanges: live={live.EventRanges.Count}, files={files.EventRanges.Count}")
            .AppendLine($"ClientPaths: live={live.ClientPaths.Count}, files={files.ClientPaths.Count}")
            .AppendLine().Append(details);
        File.WriteAllText(path, report.ToString());
        return summary;
    }

    private static bool EqualIndices(List<uint> live, List<uint> files)
    {
        if (live.Count != files.Count) return false;
        for (var i = 0; i < live.Count; ++i)
            if (live[i] != files[i]) return false;
        return true;
    }

    private static string Category(string name, (int Total, int Matched, int Moved) before, int total, int matched, int moved)
    {
        var count = total - before.Total;
        var matches = matched - before.Matched;
        var runtime = moved - before.Moved;
        return $"{name}: matched={matches}, moved at runtime={runtime}, different={count - matches - runtime}";
    }

    private static Dictionary<ulong, Instance> Instances(SceneDefinition scene, StringBuilder report, string side, int[] kinds, ref int total, ref int different)
    {
        var result = new Dictionary<ulong, Instance>();
        foreach (var value in scene.BgParts)
            Add(result, value.Key, new("BgPart", value.Transform, value.Crc, value.Material, value.Mask, value.Analytic, 0, 0), report, side, kinds, ref total, ref different);
        foreach (var value in scene.Colliders)
            Add(result, value.Key, new("Collider:" + value.Type, value.Transform, value.Crc, value.Material, value.Mask, false, 0, 0), report, side, kinds, ref total, ref different);
        foreach (var value in scene.ExitRanges)
            Add(result, value.Key, new("ExitRange", value.Transform, 0, 0, 0, false, value.Destination, value.Territory), report, side, kinds, ref total, ref different);
        foreach (var value in scene.MapRanges)
            Add(result, value.Key, new("MapRange:" + value.Shape, value.Transform, 0, 0, 0, false, 0, 0), report, side, kinds, ref total, ref different);
        return result;
    }

    private static void Add(Dictionary<ulong, Instance> instances, ulong key, Instance value,
        StringBuilder report, string side, int[] kinds, ref int total, ref int different)
    {
        if (instances.TryAdd(key, value)) return;
        ++total;
        ++different;
        MarkKind(value.Type, kinds);
        report.AppendLine($"Duplicate {side} instance {key:X16}: {value.Type} crc={value.Crc:X8}");
    }

    private static void MarkKind(string type, int[] kinds)
    {
        ++kinds[type == "BgPart" ? 0 : type.StartsWith("Collider:", StringComparison.Ordinal) ? 1 : 2];
    }

    private static void CompareInstances(SceneDefinition live, SceneFiles.FileScene files,
        Dictionary<ulong, Instance> a, Dictionary<ulong, Instance> b, StringBuilder report,
        int[] kinds, int[] rotationOrders,
        ref int total, ref int matched, ref int moved, ref int onlyLive, ref int onlyFiles, ref int different,
        ref int shapesEqual, ref int shapesDifferent)
    {
        foreach (var (key, value) in a)
        {
            ++total;
            if (!b.TryGetValue(key, out var other))
            { ++onlyLive; if (value.Type == "BgPart" && value.Analytic) ++shapesDifferent; MarkKind(value.Type, kinds); report.AppendLine($"Instance only live {key:X16}: {Text(value, live)}"); continue; }
            var fields = new StringBuilder();
            if (value.Type != other.Type) fields.Append($" type {value.Type}/{other.Type}");
            if (!Equal(value.Transform.Translation, other.Transform.Translation)) fields.Append($" translation {value.Transform.Translation}/{other.Transform.Translation}");
            if (!Equal(value.Transform.Rotation, other.Transform.Rotation))
            {
                fields.Append($" rotation {value.Transform.Rotation}/{other.Transform.Rotation}");
                if (files.EulerAngles.TryGetValue(key, out var source))
                {
                    var found = false;
                    for (var order = 0; order < 6; ++order)
                    {
                        var local = source.Local;
                        local.Rotation = SceneFiles.EulerRotation(source.Euler, order);
                        var candidate = SceneFiles.Compose(local, source.Parent, source.HaveParent).Rotation;
                        if (!RotationMatches(value.Transform.Rotation, candidate, 1e-5f)) continue;
                        ++rotationOrders[order];
                        found = true;
                    }
                    if (!found) ++rotationOrders[6];
                }
                else ++rotationOrders[6];
            }
            if (!Equal(value.Transform.Scale, other.Transform.Scale)) fields.Append($" scale {value.Transform.Scale}/{other.Transform.Scale}");
            if (value.Transform.Type != other.Transform.Type) fields.Append($" transformType {value.Transform.Type}/{other.Transform.Type}");
            var bothAnalytic = value.Type == "BgPart" && other.Type == "BgPart" && value.Analytic && other.Analytic;
            var sameShape = true;
            if (bothAnalytic)
            {
                var haveLiveShape = live.AnalyticShapes.TryGetValue(value.Crc, out var liveShape);
                var haveFileShape = files.AnalyticShapes.TryGetValue(other.Crc, out var fileShape);
                sameShape = haveLiveShape && haveFileShape && EqualShape(liveShape, fileShape);
                if (sameShape) ++shapesEqual;
                else
                {
                    ++shapesDifferent;
                    fields.Append($" shape {(haveLiveShape ? ShapeText(liveShape) : "<missing>")}/{(haveFileShape ? ShapeText(fileShape) : "<missing>")}");
                }
            }
            else
            {
                if (value.Type == "BgPart" && value.Analytic || other.Type == "BgPart" && other.Analytic) ++shapesDifferent;
                if (value.Crc != other.Crc) fields.Append($" crc {value.Crc:X8}/{other.Crc:X8}");
            }
            if (value.MatId != other.MatId) fields.Append($" matId {value.MatId:X16}/{other.MatId:X16}");
            if (value.MatMask != other.MatMask) fields.Append($" matMask {value.MatMask:X16}/{other.MatMask:X16}");
            if (value.Analytic != other.Analytic) fields.Append($" analytic {value.Analytic}/{other.Analytic}");
            if (value.DestInstance != other.DestInstance) fields.Append($" destInstance {value.DestInstance}/{other.DestInstance}");
            if (value.DestTerritory != other.DestTerritory) fields.Append($" destTerritory {value.DestTerritory}/{other.DestTerritory}");
            if (fields.Length == 0) ++matched;
            else if (Vector3.Distance(value.Transform.Translation, other.Transform.Translation) > 0.05f &&
                     value.Type == other.Type && (bothAnalytic ? sameShape : value.Crc == other.Crc) && value.MatId == other.MatId &&
                     value.MatMask == other.MatMask && value.Analytic == other.Analytic &&
                     value.DestInstance == other.DestInstance && value.DestTerritory == other.DestTerritory &&
                     Equal(value.Transform.Scale, other.Transform.Scale) && value.Transform.Type == other.Transform.Type)
            { ++moved; report.AppendLine($"Moved at runtime {key:X16}:{fields} path={Path(value, live)}"); }
            else { ++different; MarkKind(value.Type, kinds); report.AppendLine($"Instance {key:X16}:{fields} livePath={Path(value, live)} filePath={Path(other, files)}"); }
        }
        foreach (var (key, value) in b)
            if (!a.ContainsKey(key)) { ++total; ++onlyFiles; if (value.Type == "BgPart" && value.Analytic) ++shapesDifferent; MarkKind(value.Type, kinds); report.AppendLine($"Instance only files {key:X16}: {Text(value, files)}"); }
    }

    private static string Path(Instance instance, SceneDefinition scene) =>
        instance.Crc != 0 && !instance.Analytic && scene.MeshPaths.TryGetValue(instance.Crc, out var path) ? path : "";
    private static string Text(Instance value, SceneDefinition scene) =>
        $"{value.Type} path={Path(value, scene)} crc={value.Crc:X8} transform={TransformText(value.Transform)} mat={value.MatId:X16}/{value.MatMask:X16} analytic={value.Analytic} dest={value.DestInstance}/{value.DestTerritory}";
    private static string ShapeText(LayoutShape shape) =>
        $"{TransformText(shape.Transform)} bounds={shape.Min}/{shape.Max}";
    private static string TransformText(Transform value) =>
        $"T{value.Translation} R{value.Rotation} S{value.Scale} Type={value.Type}";

    private static bool Equal(float a, float b) => float.IsFinite(a) && float.IsFinite(b) && MathF.Abs(a - b) <= 0.0001f;
    private static bool Equal(Vector3 a, Vector3 b) => Equal(a.X, b.X) && Equal(a.Y, b.Y) && Equal(a.Z, b.Z);
    private static bool RotationMatches(Quaternion a, Quaternion b, float tolerance)
    {
        var dot = Quaternion.Dot(a, b);
        return float.IsFinite(dot) && MathF.Abs(dot) >= 1 - tolerance;
    }
    private static bool Equal(Quaternion a, Quaternion b) => RotationMatches(a, b, 1e-6f);
    private static bool Equal(Transform a, Transform b) => a.Type == b.Type && Equal(a.Translation, b.Translation) && Equal(a.Rotation, b.Rotation) && Equal(a.Scale, b.Scale);
    private static bool EqualShape(LayoutShape a, LayoutShape b) =>
        Equal(a.Transform, b.Transform) && Equal(a.Min, b.Min) && Equal(a.Max, b.Max);

    private static void CompareValue<T>(string name, T live, T files, StringBuilder report, ref int total, ref int matched, ref int different)
    {
        ++total;
        if (EqualityComparer<T>.Default.Equals(live, files)) ++matched;
        else { ++different; report.AppendLine($"{name}: live={live} files={files}"); }
    }

    private static void CompareList<T>(string name, IEnumerable<T> live, IEnumerable<T> files, StringBuilder report,
        ref int total, ref int matched, ref int onlyLive, ref int onlyFiles, ref int different)
    {
        var a = new List<T>(live);
        var b = new List<T>(files);
        var count = Math.Max(a.Count, b.Count);
        for (var i = 0; i < count; ++i)
        {
            ++total;
            if (i >= a.Count) { ++onlyFiles; report.AppendLine($"{name}[{i}] only files: {b[i]}"); }
            else if (i >= b.Count) { ++onlyLive; report.AppendLine($"{name}[{i}] only live: {a[i]}"); }
            else if (EqualityComparer<T>.Default.Equals(a[i], b[i])) ++matched;
            else { ++different; report.AppendLine($"{name}[{i}]: live={a[i]} files={b[i]}"); }
        }
    }

    private static void ComparePositions(Dictionary<uint, Vector3> a, Dictionary<uint, Vector3> b, StringBuilder report,
        ref int total, ref int matched, ref int onlyLive, ref int onlyFiles, ref int different)
    {
        foreach (var (key, value) in a)
        {
            ++total;
            if (!b.TryGetValue(key, out var other)) { ++onlyLive; report.AppendLine($"PopRanges only live {key:X8}: {value}"); }
            else if (!Equal(value, other)) { ++different; report.AppendLine($"PopRanges {key:X8}: live={value} files={other}"); }
            else ++matched;
        }
        foreach (var (key, value) in b)
            if (!a.ContainsKey(key)) { ++total; ++onlyFiles; report.AppendLine($"PopRanges only files {key:X8}: {value}"); }
    }

    private static void CompareTransforms(string name, List<Transform> a, List<Transform> b, StringBuilder report,
        ref int total, ref int matched, ref int onlyLive, ref int onlyFiles, ref int different)
    {
        var used = new bool[b.Count];
        for (var i = 0; i < a.Count; ++i)
        {
            ++total;
            var found = false;
            for (var j = 0; j < b.Count; ++j)
                if (!used[j] && Equal(a[i], b[j])) { used[j] = true; found = true; break; }
            if (found) ++matched;
            else { ++onlyLive; report.AppendLine($"{name} unmatched live[{i}]: {TransformText(a[i])}"); }
        }
        for (var j = 0; j < b.Count; ++j)
            if (!used[j]) { ++total; ++onlyFiles; report.AppendLine($"{name} unmatched files[{j}]: {TransformText(b[j])}"); }
    }

    private static void ComparePaths(List<Vector3[]> a, List<Vector3[]> b, StringBuilder report,
        ref int total, ref int matched, ref int onlyLive, ref int onlyFiles, ref int different)
    {
        var used = new bool[b.Count];
        for (var i = 0; i < a.Count; ++i)
        {
            ++total;
            var found = false;
            for (var j = 0; j < b.Count; ++j)
                if (!used[j] && EqualPath(a[i], b[j])) { used[j] = true; found = true; break; }
            if (found) ++matched;
            else { ++onlyLive; report.AppendLine($"ClientPaths unmatched live[{i}]: {PathText(a[i])}"); }
        }
        for (var j = 0; j < b.Count; ++j)
            if (!used[j]) { ++total; ++onlyFiles; report.AppendLine($"ClientPaths unmatched files[{j}]: {PathText(b[j])}"); }
    }

    private static bool EqualPath(Vector3[] a, Vector3[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; ++i)
            if (!Equal(a[i], b[i])) return false;
        return true;
    }

    private static string PathText(Vector3[] points)
    {
        var text = new StringBuilder($"{points.Length} points:");
        for (var i = 0; i < points.Length; ++i)
            text.Append(' ').Append(points[i]);
        return text.ToString();
    }
}
