using System.Numerics;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using MappingTheRealm.WorldTravel.Enums;
using MappingTheRealm.WorldTravel.Models;

namespace MappingTheRealm.WorldTravel;

internal class WalkReachabilityData
{
    internal record struct UnreachablePair(
        NodeType FromType,
        uint FromId,
        NodeType ToType,
        uint ToId);

    internal record struct WalkDistancePair(
        NodeType FromType,
        uint FromId,
        NodeType ToType,
        uint ToId,
        float Distance);

    internal record struct TerritoryData(
        List<UnreachablePair> Unreachable,
        List<WalkDistancePair> Distances);

    private readonly Dictionary<uint, HashSet<UnreachablePair>> _unreachable;
    private readonly Dictionary<uint, Dictionary<UnreachablePair, float>> _distances;
    private readonly HashSet<uint> _collected;

    private WalkReachabilityData(
        Dictionary<uint, HashSet<UnreachablePair>> unreachable,
        HashSet<uint> collected,
        Dictionary<uint, Dictionary<UnreachablePair, float>> distances)
    {
        _unreachable = unreachable;
        _collected = collected;
        _distances = distances;
    }

    private readonly HashSet<uint> localTerritories = [];
    internal bool HasOverride(uint territory) => localTerritories.Contains(territory);
    internal int CollectedCount => _collected.Count;
    internal int BlockedCount(uint territory) => _unreachable.GetValueOrDefault(territory)?.Count ?? 0;
    internal int DistanceCount(uint territory) => _distances.GetValueOrDefault(territory)?.Count ?? 0;
    internal UnreachablePair[] BlockedPairs(uint territory) => _unreachable.GetValueOrDefault(territory)?.ToArray() ?? [];

    internal TerritoryData Flip(uint territory, TerritoryNode from, TerritoryNode to)
    {
        var blocked = new HashSet<UnreachablePair>(_unreachable.GetValueOrDefault(territory) ?? []);
        var pair = new UnreachablePair(from.Type, from.MetadataId, to.Type, to.MetadataId);
        if (!blocked.Add(pair)) blocked.Remove(pair);
        return new([.. blocked], Distances(_distances.GetValueOrDefault(territory) ?? []));
    }

    internal static TerritoryData Collect(IEnumerable<(TerritoryNode From, TerritoryNode To, float? Distance)> results)
    {
        var blocked = new HashSet<UnreachablePair>();
        var distances = new Dictionary<UnreachablePair, float>();
        foreach (var (from, to, distance) in results)
        {
            var pair = new UnreachablePair(from.Type, from.MetadataId, to.Type, to.MetadataId);
            if (distance is { } length && float.IsFinite(length) && length > 0)
            {
                blocked.Remove(pair);
                if (!distances.TryGetValue(pair, out var previous) || length < previous)
                    distances[pair] = length;
            }
            else if (!distances.ContainsKey(pair))
                blocked.Add(pair);
        }
        return new([.. blocked], Distances(distances));
    }

    private static List<WalkDistancePair> Distances(Dictionary<UnreachablePair, float> distances) =>
        distances.Select(p => new WalkDistancePair(p.Key.FromType, p.Key.FromId, p.Key.ToType, p.Key.ToId, p.Value)).ToList();

    internal static void Save(string path, uint territory, TerritoryData data, string version)
    {
        var local = File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Invalid walk reachability overrides.")
            : new Dictionary<string, JsonElement>();
        local[territory.ToString(System.Globalization.CultureInfo.InvariantCulture)] =
            JsonSerializer.SerializeToElement(new { gameVersion = version, unreachable = data.Unreachable, distances = data.Distances },
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } });
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(local));
        if (File.Exists(path)) File.Replace(temporary, path, path + ".bak", true);
        else File.Move(temporary, path);
    }

    public bool IsReachable(uint territoryId, TerritoryNode from, TerritoryNode to)
    {
        if (!_unreachable.TryGetValue(territoryId, out var set)) return true;
        return !set.Contains(new UnreachablePair(from.Type, from.MetadataId, to.Type, to.MetadataId));
    }

    public float? GetDistance(uint territoryId, TerritoryNode from, TerritoryNode to)
    {
        if (!_distances.TryGetValue(territoryId, out var distMap)) return null;
        var key = new UnreachablePair(from.Type, from.MetadataId, to.Type, to.MetadataId);
        return distMap.TryGetValue(key, out float dist) ? dist : null;
    }

    public bool IsCollected(uint territoryId) => _collected.Contains(territoryId);

    public static IEnumerable<Vector3> GetSnapCandidates(TerritoryNode node, MappingNavigator nav)
    {
        if (node.Type == NodeType.ExitRange
            && nav.GetExitRanges().TryGetValue(node.MetadataId, out var exitRange)
            && exitRange.Scale != Vector3.Zero)
        {
            var center = exitRange.Position;
            var halfX = exitRange.Scale.X / 2f;
            var halfZ = exitRange.Scale.Z / 2f;

            foreach (var tx in new[] { 0f, 0.75f, -0.75f })
                foreach (var tz in new[] { 0f, 0.75f, -0.75f })
                    yield return new Vector3(center.X + tx * halfX, center.Y, center.Z + tz * halfZ);
        }
        else
        {
            yield return node.Position;
            if (node.DistancedPosition.HasValue)
                yield return node.DistancedPosition.Value;
        }
    }

    internal static WalkReachabilityData Load(string? localOverridePath, MappingNavigator nav)
    {
        Dictionary<string, JsonElement> embedded = [];
        try
        {
            var assembly = Assembly.GetExecutingAssembly();
            using var stream = assembly.GetManifestResourceStream("walk-reachability.json");
            if (stream != null)
                embedded = (Dictionary<string, JsonElement>?)JsonSerializer.Deserialize(
                    stream, typeof(Dictionary<string, JsonElement>), WalkReachabilityJsonContext.Default) ?? [];
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WalkReachability] Failed to load embedded resource: {ex.Message}");
        }

        HashSet<uint> overrides = [];
        if (localOverridePath != null)
        {
            try
            {
                using var st = File.OpenRead(localOverridePath);
                var local = (Dictionary<string, JsonElement>?)JsonSerializer.Deserialize(
                    st, typeof(Dictionary<string, JsonElement>), WalkReachabilityJsonContext.Default) ?? [];
                foreach (var (territory, data) in local)
                {
                    if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("gameVersion", out var version)
                        && version.ValueKind == JsonValueKind.String && version.GetString() is { Length: > 0 } saved
                        && saved != nav.GameVersion) continue;
                    embedded[territory] = data;
                    if (uint.TryParse(territory, out var zone)) overrides.Add(zone);
                }
            }
            catch (FileNotFoundException) { }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[WalkReachability] Failed to load local override: {ex.Message}");
            }
        }

        var warpOwners = nav.GetWarps().Values
            .SelectMany(warp => warp.Instances.Where(instance => instance.OwnerId != 0)
                .Select(instance => (instance.Location.TerritoryId, WarpId: warp.Id, instance.OwnerId)))
            .Distinct()
            .GroupBy(entry => (entry.TerritoryId, entry.WarpId))
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().OwnerId);

        var result = FromRaw(embedded, warpOwners);
        result.localTerritories.UnionWith(overrides);
        return result;
    }

    private static WalkReachabilityData FromRaw(
        Dictionary<string, JsonElement> raw, Dictionary<(uint TerritoryId, uint WarpId), uint> warpOwners)
    {
        var unreachableDict = new Dictionary<uint, HashSet<UnreachablePair>>();
        var distanceDict = new Dictionary<uint, Dictionary<UnreachablePair, float>>();
        var collected = new HashSet<uint>();

        foreach (var (territoryStr, element) in raw)
        {
            if (!uint.TryParse(territoryStr, out var territoryId)) continue;
            collected.Add(territoryId);

            var unreachableSet = new HashSet<UnreachablePair>();
            var distMap = new Dictionary<UnreachablePair, float>();
            uint AnchorId(NodeType type, uint id) =>
                type == NodeType.Warp && warpOwners.TryGetValue((territoryId, id), out var owner) ? owner : id;
            UnreachablePair Key(NodeType fromType, uint fromId, NodeType toType, uint toId) =>
                new(fromType, AnchorId(fromType, fromId), toType, AnchorId(toType, toId));

            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                {
                    var pair = (UnreachablePair)JsonSerializer.Deserialize(
                        item, typeof(UnreachablePair), WalkReachabilityJsonContext.Default)!;
                    unreachableSet.Add(Key(pair.FromType, pair.FromId, pair.ToType, pair.ToId));
                }
            }
            else if (element.ValueKind == JsonValueKind.Object)
            {
                if (element.TryGetProperty("unreachable", out var unreachableEl))
                {
                    foreach (var item in unreachableEl.EnumerateArray())
                    {
                        var pair = (UnreachablePair)JsonSerializer.Deserialize(
                            item, typeof(UnreachablePair), WalkReachabilityJsonContext.Default)!;
                        unreachableSet.Add(Key(pair.FromType, pair.FromId, pair.ToType, pair.ToId));
                    }
                }

                if (element.TryGetProperty("distances", out var distancesEl))
                {
                    foreach (var item in distancesEl.EnumerateArray())
                    {
                        var pair = (WalkDistancePair)JsonSerializer.Deserialize(
                            item, typeof(WalkDistancePair), WalkReachabilityJsonContext.Default)!;
                        var key = Key(pair.FromType, pair.FromId, pair.ToType, pair.ToId);
                        if (key.FromId == pair.FromId && key.ToId == pair.ToId)
                            distMap[key] = pair.Distance;
                        else
                            distMap.TryAdd(key, pair.Distance);
                    }
                }
            }

            if (unreachableSet.Count > 0)
                unreachableDict[territoryId] = unreachableSet;
            if (distMap.Count > 0)
                distanceDict[territoryId] = distMap;
        }

        return new WalkReachabilityData(unreachableDict, collected, distanceDict);
    }
}

[JsonSourceGenerationOptions(
    ReadCommentHandling = JsonCommentHandling.Skip,
    PropertyNameCaseInsensitive = true,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(WalkReachabilityData.UnreachablePair))]
[JsonSerializable(typeof(WalkReachabilityData.WalkDistancePair))]
internal partial class WalkReachabilityJsonContext : JsonSerializerContext;
