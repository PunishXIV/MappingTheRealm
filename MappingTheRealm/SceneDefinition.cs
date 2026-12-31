using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using MappingTheRealm.Scene;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace MappingTheRealm.Navigation;

public readonly record struct LayoutShape(Transform Transform, Vector3 Min, Vector3 Max);

public readonly record struct BackgroundPart(ulong Key, Transform Transform, uint Crc, ulong Material, ulong Mask, bool Analytic)
{
    public bool Moving { get; init; }
}
internal readonly record struct RaisedDoorLeaf(BackgroundPart Part, LayoutShape? Shape, string? Path);

public readonly record struct LayoutCollider(ulong Key, Transform Transform, uint Crc, ulong Material, ulong Mask, ColliderType Type)
{
    internal bool ConditionalBody => MaterialRules.Conditional(Material) && MaterialRules.InBodySoup(Material);
    internal bool IsDoorBox => Type == ColliderType.Box && ConditionalBody;
    internal bool ClosedDoor { get; init; }
    internal bool AutoDoor { get; init; }
    internal bool Moving { get; init; }
    internal bool? Active { get; init; }
    public bool Included => NavigationMaterial.HasValue;
    internal ulong? NavigationMaterial => MaterialRules.ResolveCollider(Material, Active, ClosedDoor, AutoDoor);
}

public readonly record struct LayoutExit(ulong Key, Transform Transform, uint Destination, ushort Territory, uint Return, float Heading);

public readonly record struct LayoutArea(ulong Key, Transform Transform, ColliderType Shape);

public readonly record struct LayoutRange(ulong Key, Transform Transform);

public readonly record struct LayoutPath(ulong Key, Vector3[] Points);

public readonly record struct WaterVolume(ulong Key, Transform Transform, ColliderType Shape, ushort Priority, byte Flags);

public class SceneDefinition
{
    public uint TerritoryID, CFCID;
    internal uint FilterKey;

    internal HashSet<ulong> AutoDoorLeaves = [];
    internal Dictionary<ulong, RaisedDoorLeaf> RaisedDoorLeaves = [];
    internal readonly Dictionary<uint, Vector3> EncounterArenas = [];

    internal void ApplyEncounterStates(Dictionary<uint, Vector3> arenas, System.ReadOnlySpan<DynamicEvent> events)
    {
        const float markerRadius = 30;
        for (int i = 0; i < Colliders.Count; i++)
        {
            var collider = Colliders[i];
            if (!collider.ConditionalBody || !arenas.TryGetValue((uint)(collider.Key >> 32), out var center))
                continue;
            DynamicEventState? state = null;
            foreach (ref readonly var encounter in events)
            {
                if (encounter.DynamicEventId == 0 || !(Vector3.DistanceSquared(center, encounter.MapMarker.Position) <= markerRadius * markerRadius))
                    continue;
                if (state.HasValue)
                {
                    state = null;
                    break;
                }
                state = encounter.State;
            }
            if (state is DynamicEventState.Inactive or DynamicEventState.Register or DynamicEventState.Warmup or DynamicEventState.Battle)
                Colliders[i] = collider with { Active = state == DynamicEventState.Battle };
        }
    }

    internal void OpenEncounterArenas(Dictionary<uint, Vector3> arenas)
    {
        for (int i = 0; i < Colliders.Count; i++)
            if (Colliders[i].ConditionalBody && arenas.ContainsKey((uint)(Colliders[i].Key >> 32)))
                Colliders[i] = Colliders[i] with { Active = false };
    }

    internal void ApplyDoorStates(Dictionary<ulong, LayoutCollider> doors, HashSet<ulong> leaves, Dictionary<ulong, RaisedDoorLeaf> raised)
    {
        if (leaves.Count != 0 || raised.Count != 0)
            BgParts.RemoveAll(part => leaves.Contains(part.Key) || raised.ContainsKey(part.Key));
        RaisedDoorLeaves = raised;
        foreach (var (part, shape, path) in raised.Values)
        {
            BgParts.Add(part);
            if (shape is { } analytic) AnalyticShapes[part.Crc] = analytic;
            if (path != null) MeshPaths[part.Crc] = path;
        }
        if (doors.Count == 0) return;
        for (int i = 0; i < Colliders.Count; i++)
        {
            var box = Colliders[i];
            if (box.ConditionalBody && doors.TryGetValue(box.Key, out var door))
                Colliders[i] = box with { ClosedDoor = door.ClosedDoor, AutoDoor = door.AutoDoor };
        }
    }
    public SortedSet<uint> FestivalLayers = new();
    public List<uint> ZoneSGs = new();
    public List<string> Terrains = new();
    public Dictionary<uint, LayoutShape> AnalyticShapes = new();
    public Dictionary<uint, string> MeshPaths = new();
    public List<BackgroundPart> BgParts = new();
    public List<LayoutCollider> Colliders = new();
    public List<LayoutExit> ExitRanges = new();
    public List<LayoutArea> MapRanges = new();
    public Dictionary<uint, Vector3> PopRanges = new();
    public List<LayoutRange> EventRanges = new();
    public List<LayoutPath> ClientPaths = new();
    public List<WaterVolume> WaterRanges = new();

    internal (ushort Id, ushort Phase)[] FestivalPhases()
    {
        if (FestivalLayers.Count == 0) return [];
        var phases = new (ushort, ushort)[FestivalLayers.Count];
        var index = 0;
        foreach (var layer in FestivalLayers)
            phases[index++] = ((ushort)(layer & 0xFFFF), (ushort)(layer >> 16));
        return phases;
    }

    internal Vector3? LocalDestination(in LayoutExit exit) =>
        (exit.Territory == 0 || exit.Territory == TerritoryID) && PopRanges.TryGetValue(exit.Destination, out var position)
            ? position : null;

    internal Vector3[] GateSides() => Terrain.GroundRoutes.GateSides(Colliders.Where(box => box.IsDoorBox).OrderBy(box => box.Key)
        .Select(box => new Terrain.GroundRoutes.Gate(box.Key, box.Transform.Translation, box.Transform.Scale, box.Transform.Rotation)));

    internal List<SceneInstance> GroundRanges()
    {
        var ranges = new List<SceneInstance>();
        if (GroundLimits.Disabled || MapRanges.Count == 0 && ExitRanges.Count == 0 || IsDuty || !IsOverworld) return ranges;
        if (!MapRanges.Exists(area => AreaKind(area.Shape) == null))
            foreach (var (key, transform, shape) in MapRanges)
            {
                var (world, bounds) = Placement(transform);
                ranges.Add(GroundLimits.MapArea(key, AreaKind(shape)!.Value, world, bounds));
            }
        if (PopRanges.Count != 0 && GroundLimits.From(ranges, new(new(float.MinValue), new(float.MaxValue))) is { } limits &&
            !PopRanges.Values.Any(limits.Allows))
            ranges.Clear();
        foreach (var exit in ExitRanges)
        {
            if (exit.Territory == 0 || exit.Territory == TerritoryID || exit.Return == 0) continue;
            var (world, bounds) = Placement(exit.Transform);
            ranges.Add(GroundLimits.ZoneExit(exit.Key, world, bounds, exit.Heading));
        }
        return ranges;

        static InstanceKind? AreaKind(ColliderType shape) => shape switch
        {
            ColliderType.Box => InstanceKind.Box,
            ColliderType.Sphere => InstanceKind.Sphere,
            ColliderType.Cylinder => InstanceKind.Cylinder,
            _ => null,
        };
        static (Matrix4x4, Geometry.Aabb) Placement(Transform transform)
        {
            var world = transform.Compose();
            var bounds = CollisionBounds.Corners(new(world), false);
            return (world, new(bounds.Min, bounds.Max));
        }
    }

    // Cities and field zones. Map areas of other zones do not always cover all the ground in use.
    private bool IsOverworld => EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(TerritoryID)?.TerritoryIntendedUse.RowId is 0 or 1;

    internal bool IsDuty => EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(TerritoryID)?.ContentFinderCondition.RowId != 0;

    internal bool IsCosmicExploration => EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(TerritoryID)?.TerritoryIntendedUse.RowId == 60;

    internal SceneDefinition WithoutFurnishings()
    {
        var copy = (SceneDefinition)MemberwiseClone();
        copy.BgParts = new(BgParts);
        copy.Colliders = new(Colliders);
        copy.RemoveRuntimeFurnishings(IsCosmicExploration);
        return copy;
    }

    internal SceneDefinition OnlyParts(HashSet<ColliderKey> meshes)
    {
        var copy = (SceneDefinition)MemberwiseClone();
        copy.BgParts = BgParts.FindAll(part => part.Analytic || meshes.Contains(new(true, part.Key)));
        copy.Colliders = Colliders.FindAll(box => box.Type != ColliderType.Mesh || meshes.Contains(new(false, box.Key)));
        copy.Terrains = [];
        copy.MeshPaths = copy.BgParts.Where(part => !part.Analytic).Select(part => part.Crc)
            .Concat(copy.Colliders.Where(box => box.Type == ColliderType.Mesh).Select(box => box.Crc)).Distinct().ToDictionary(crc => crc, crc => MeshPaths[crc]);
        return copy;
    }

    internal SceneDefinition TakeOutdoorFurniture(HousingLayout? plots)
    {
        var furniture = new SceneDefinition
        {
            TerritoryID = TerritoryID,
            BgParts = BgParts.FindAll(p => ColliderSurvey.IsRuntimeFurnishing(p.Key, false) || plots?.IsExterior(p.Key) == true),
            Colliders = Colliders.FindAll(c => c.Included && ColliderSurvey.IsRuntimeFurnishing(c.Key, false))
        };
        RemoveRuntimeFurnishings(false);
        plots?.ApplyBases(this);
        foreach (var part in furniture.BgParts)
            if (part.Analytic)
            {
                if (AnalyticShapes.TryGetValue(part.Crc, out var shape))
                    furniture.AnalyticShapes[part.Crc] = shape;
            }
            else
                furniture.MeshPaths[part.Crc] = MeshPaths[part.Crc];
        foreach (var collider in furniture.Colliders)
            if (collider.Type == ColliderType.Mesh)
                furniture.MeshPaths[collider.Crc] = MeshPaths[collider.Crc];
        return furniture;
    }

    internal int RemoveRuntimeFurnishings(bool cosmic)
    {
        return BgParts.RemoveAll(part => ColliderSurvey.IsRuntimeFurnishing(part.Key, cosmic)) +
            Colliders.RemoveAll(collider => ColliderSurvey.IsRuntimeFurnishing(collider.Key, cosmic));
    }

    public MappingTheRealm.Scene.DiveRanges DiveRanges()
    {
        var ranges = new List<MappingTheRealm.Scene.DiveRanges.Range>(WaterRanges.Count);
        foreach (var (_, transform, shape, priority, flags) in WaterRanges)
        {
            var kind = shape switch
            {
                ColliderType.Box => MappingTheRealm.Scene.InstanceKind.Box,
                ColliderType.Sphere => MappingTheRealm.Scene.InstanceKind.Sphere,
                ColliderType.Cylinder => MappingTheRealm.Scene.InstanceKind.Cylinder,
                ColliderType.PlaneTwoSided => MappingTheRealm.Scene.InstanceKind.PlaneTwoSided,
                ColliderType.Mesh => MappingTheRealm.Scene.InstanceKind.FileMesh,
                _ => MappingTheRealm.Scene.InstanceKind.PlaneOneSided,
            };
            ranges.Add(new(kind, transform.Compose(), priority, (flags & 1) != 0, (flags & 2) != 0));
        }
        return new(ranges);
    }

    internal void ClearCapture()
    {
        if (RaisedDoorLeaves.Count != 0) RaisedDoorLeaves = [];
        TerritoryID = CFCID = 0;
        FestivalLayers.Clear();
        ZoneSGs.Clear();
        Terrains.Clear();
        AnalyticShapes.Clear();
        MeshPaths.Clear();
        BgParts.Clear();
        Colliders.Clear();
        ExitRanges.Clear();
        MapRanges.Clear();
        PopRanges.Clear();
        EventRanges.Clear();
        ClientPaths.Clear();
        WaterRanges.Clear();
    }

    public unsafe void FillFromActiveLayout()
    {
        var world = LayoutWorld.Instance();
        FillFromLayout(world->GlobalLayout);
        FillFromLayout(world->ActiveLayout);
    }

    public unsafe void FillFromLayout(LayoutManager* layout) => LayoutCapture.Append(this, layout);
}
