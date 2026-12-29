using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using System;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text.Json;

namespace MappingTheRealm.Navigation;

internal static class SceneDump
{
    public static unsafe string Write(SceneDefinition scene, string folder)
    {
        if (scene.TerritoryID == 0)
            throw new InvalidOperationException("No live scene is ready to dump.");

        var world = LayoutWorld.Instance();
        if (world == null || world->ActiveLayout == null || world->ActiveLayout->InitState != 7 ||
            world->ActiveLayout->FestivalStatus is > 0 and < 5)
            throw new InvalidOperationException("Active layout is not ready to dump.");
        var now = DateTime.UtcNow;
        var cacheKey = TerritoryIdentity.CacheKey(scene);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, $"{scene.TerritoryID}-{now:yyyyMMdd-HHmmss}.json");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
        using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        json.WriteStartObject();
        json.WriteString("TimestampUtc", now);
        json.WriteString("CacheKey", cacheKey);
        json.WritePropertyName("GlobalLayout");
        WriteLayout(json, world->GlobalLayout);
        json.WritePropertyName("ActiveLayout");
        WriteLayout(json, world->ActiveLayout);
        json.WritePropertyName("ActiveFestivals");
        json.WriteStartArray();
        if (world->ActiveLayout != null)
        {
            for (var i = 0; i < 4; ++i)
            {
                var festival = world->ActiveLayout->ActiveFestivals[i];
                json.WriteStartObject();
                json.WriteNumber("Id", festival.Id);
                json.WriteNumber("Phase", festival.Phase);
                json.WriteEndObject();
            }
        }
        json.WriteEndArray();

        json.WriteNumber("TerritoryID", scene.TerritoryID);
        json.WriteNumber("CFCID", scene.CFCID);
        json.WritePropertyName("FestivalLayers");
        json.WriteStartArray();
        foreach (var layer in scene.FestivalLayers) json.WriteNumberValue(layer);
        json.WriteEndArray();
        json.WritePropertyName("ZoneSGs");
        json.WriteStartArray();
        foreach (var sg in scene.ZoneSGs) json.WriteNumberValue(sg);
        json.WriteEndArray();
        json.WritePropertyName("Terrains");
        json.WriteStartArray();
        foreach (var terrain in scene.Terrains) json.WriteStringValue(terrain);
        json.WriteEndArray();

        json.WritePropertyName("AnalyticShapes");
        json.WriteStartObject();
        foreach (var (crc, shape) in new System.Collections.Generic.SortedDictionary<uint, LayoutShape>(scene.AnalyticShapes))
        {
            json.WritePropertyName(crc.ToString(CultureInfo.InvariantCulture));
            json.WriteStartObject();
            json.WritePropertyName("transform");
            WriteTransform(json, shape.Transform);
            json.WriteNumber("type", shape.Transform.Type);
            json.WritePropertyName("bbMin");
            WriteVector(json, shape.Min);
            json.WritePropertyName("bbMax");
            WriteVector(json, shape.Max);
            json.WriteEndObject();
        }
        json.WriteEndObject();
        json.WritePropertyName("MeshPaths");
        json.WriteStartObject();
        foreach (var (crc, meshPath) in new System.Collections.Generic.SortedDictionary<uint, string>(scene.MeshPaths))
            json.WriteString(crc.ToString(CultureInfo.InvariantCulture), meshPath);
        json.WriteEndObject();

        json.WritePropertyName("BgParts");
        json.WriteStartArray();
        foreach (var part in scene.BgParts)
        {
            json.WriteStartObject();
            json.WriteNumber("key", part.Key);
            json.WritePropertyName("transform");
            WriteTransform(json, part.Transform);
            json.WriteNumber("crc", part.Crc);
            json.WriteNumber("matId", part.Material);
            json.WriteNumber("matMask", part.Mask);
            json.WriteBoolean("analytic", part.Analytic);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WritePropertyName("Colliders");
        json.WriteStartArray();
        foreach (var collider in scene.Colliders)
        {
            json.WriteStartObject();
            json.WriteNumber("key", collider.Key);
            json.WritePropertyName("transform");
            WriteTransform(json, collider.Transform);
            json.WriteNumber("crc", collider.Crc);
            json.WriteNumber("matId", collider.Material);
            json.WriteNumber("matMask", collider.Mask);
            json.WriteNumber("type", (int)collider.Type);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WritePropertyName("ExitRanges");
        json.WriteStartArray();
        foreach (var exit in scene.ExitRanges)
        {
            json.WriteStartObject();
            json.WriteNumber("key", exit.Key);
            json.WritePropertyName("transform");
            WriteTransform(json, exit.Transform);
            json.WriteNumber("destInstance", exit.Destination);
            json.WriteNumber("destTerritory", exit.Territory);
            json.WriteNumber("returnInstance", exit.Return);
            json.WriteNumber("heading", exit.Heading);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WritePropertyName("MapRanges");
        json.WriteStartArray();
        foreach (var area in scene.MapRanges)
        {
            json.WriteStartObject();
            json.WriteNumber("key", area.Key);
            json.WritePropertyName("transform");
            WriteTransform(json, area.Transform);
            json.WriteNumber("type", (int)area.Shape);
            json.WriteEndObject();
        }
        json.WriteEndArray();
        json.WritePropertyName("PopRanges");
        json.WriteStartObject();
        foreach (var (key, position) in new System.Collections.Generic.SortedDictionary<uint, Vector3>(scene.PopRanges))
        {
            json.WritePropertyName(key.ToString(CultureInfo.InvariantCulture));
            WriteVector(json, position);
        }
        json.WriteEndObject();
        json.WritePropertyName("EventRanges");
        json.WriteStartArray();
        foreach (var range in scene.EventRanges) WriteTransform(json, range.Transform);
        json.WriteEndArray();
        json.WritePropertyName("ClientPaths");
        json.WriteStartArray();
        foreach (var (_, points) in scene.ClientPaths)
        {
            json.WriteStartArray();
            foreach (var point in points) WriteVector(json, point);
            json.WriteEndArray();
        }
        json.WriteEndArray();
        json.WriteEndObject();
        System.Diagnostics.Debug.Assert(json.CurrentDepth == 0);
        return path;
    }

    private static unsafe void WriteLayout(Utf8JsonWriter json, LayoutManager* layout)
    {
        if (layout == null)
        {
            json.WriteNullValue();
            return;
        }
        json.WriteStartObject();
        json.WriteNumber("FestivalStatus", layout->FestivalStatus);
        json.WriteNumber("InitState", layout->InitState);
        json.WritePropertyName("SelectedFilterKey");
        if (layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
            json.WriteNullValue();
        else
        {
            var filter = LayoutAccess.FindFilter(layout);
            json.WriteNumberValue(filter != null ? filter->Key : 0);
        }
        json.WriteEndObject();
    }

    private static void WriteTransform(Utf8JsonWriter json, Transform value)
    {
        json.WriteStartObject();
        json.WritePropertyName("translation");
        WriteVector(json, value.Translation);
        json.WritePropertyName("rotation");
        json.WriteStartObject();
        WriteFloat(json, "x", value.Rotation.X);
        WriteFloat(json, "y", value.Rotation.Y);
        WriteFloat(json, "z", value.Rotation.Z);
        WriteFloat(json, "w", value.Rotation.W);
        json.WriteEndObject();
        json.WritePropertyName("scale");
        WriteVector(json, value.Scale);
        json.WriteNumber("type", value.Type);
        json.WriteEndObject();
    }

    private static void WriteVector(Utf8JsonWriter json, Vector3 value)
    {
        json.WriteStartObject();
        WriteFloat(json, "x", value.X);
        WriteFloat(json, "y", value.Y);
        WriteFloat(json, "z", value.Z);
        json.WriteEndObject();
    }

    private static void WriteFloat(Utf8JsonWriter json, string name, float value)
    {
        if (!float.IsFinite(value)) throw new InvalidDataException($"Scene contains a non-finite {name} coordinate.");
        json.WritePropertyName(name);
        json.WriteRawValue(value.ToString("R", CultureInfo.InvariantCulture));
    }
}
