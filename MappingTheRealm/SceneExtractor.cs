using MappingTheRealm.Geometry;
using MappingTheRealm.Scene;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using AnalyticKind = FFXIVClientStructs.FFXIV.Client.LayoutEngine.FileLayerGroupAnalyticCollider.Type;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MappingTheRealm.Navigation;

public sealed class CollisionModel(InstanceKind kind, List<SceneExtractor.MeshPart>? geometry = null)
{
    public InstanceKind Kind { get; } = kind;
    public List<SceneExtractor.MeshPart> Parts { get; } = geometry ?? [];
    public List<SceneExtractor.MeshInstance> Instances { get; } = [];

    internal AABB WorldBounds(Matrix4x3 world)
    {
        var bounds = CollisionBounds.Empty;
        foreach (var part in CollectionsMarshal.AsSpan(Parts))
            foreach (var vertex in part.Vertices)
                CollisionBounds.Include(ref bounds, world.TransformCoordinate(vertex));
        return bounds;
    }
}

public class SceneExtractor
{
	public enum InstanceOrigin { Terrain, BgPart, Collider }

	public readonly record struct MeshPart(Vector3[] Vertices, CollisionFace[] Primitives);

	public class MeshInstance(ulong id, Matrix4x3 worldTransform, AABB worldBounds, ulong material, TriangleFlags setFlags, TriangleFlags clearFlags, ulong materialMask, InstanceOrigin origin)
	{
		public ulong Id = id;
		public ulong Material = material;
		public Matrix4x3 WorldTransform = worldTransform;
		public AABB WorldBounds = worldBounds;
		public TriangleFlags SetFlags = setFlags;
		public TriangleFlags ClearFlags = clearFlags;
		public ulong MaterialMask { get; set; } = materialMask;
		public InstanceOrigin Origin { get; set; } = origin;
		public bool Moving { get; init; }
		public Matrix4x3? LayoutTransform => (this as LayoutPart)?.Transform;
		public AABB? LayoutBounds => (this as LayoutPart)?.Bounds;
	}

	private sealed class LayoutPart(ulong id, ulong material, ulong mask,
		(string path, Matrix4x3 transform, AABB bounds) world,
		(string path, Matrix4x3 transform, AABB bounds) layout)
		: MeshInstance(id, world.transform, world.bounds, material, MaterialRules.Flags(material), default, mask, InstanceOrigin.BgPart)
	{
		public readonly Matrix4x3 Transform = layout.transform;
		public readonly AABB Bounds = layout.bounds;
	}

	public Dictionary<string, CollisionModel> Meshes { get; } = [];
	public List<AABB> ExitRangeBounds { get; } = [];
	internal List<SceneInstance> GroundRanges { get; }

	public const string KeyPlaneOneSided = "<plane one-sided>";
	private const string Box = "<box>", Sphere = "<sphere>", Cylinder = "<cylinder>";
	private const string DoublePlane = "<plane two-sided>", MeshCylinder = "<mesh cylinder>";

	private static readonly (string Key, InstanceKind Kind, List<MeshPart> Parts)[] Templates = TemplatesForScene();
	private readonly Action<string>? _warn;

	private static (string, InstanceKind, List<MeshPart>)[] TemplatesForScene()
	{
		List<MeshPart> plane = [CollisionShapes.Plane()];
		List<MeshPart> cylinder = [CollisionShapes.Cylinder()];
		return [
			(Box, InstanceKind.Box, [CollisionShapes.Box()]),
			(Sphere, InstanceKind.Sphere, [CollisionShapes.Sphere()]),
			(Cylinder, InstanceKind.Cylinder, cylinder),
			(KeyPlaneOneSided, InstanceKind.PlaneOneSided, plane),
			(DoublePlane, InstanceKind.PlaneTwoSided, plane),
			(MeshCylinder, InstanceKind.Cylinder, cylinder)
		];
	}

	public SceneExtractor(SceneDefinition scene, IReadOnlyDictionary<ulong, Transform>? layoutPoses = null)
		: this(scene, path => Svc.Data.GetFile(path)?.Data, msg => Svc.Log.Verbose(msg), layoutPoses) { }

	internal IReadOnlyDictionary<ulong, RaisedDoorLeaf> RaisedDoorLeaves { get; }

	public SceneExtractor(SceneDefinition scene, Func<string, byte[]?> readFile, Action<string>? warn = null,
		IReadOnlyDictionary<ulong, Transform>? layoutPoses = null)
	{
		ArgumentNullException.ThrowIfNull(readFile);
		RaisedDoorLeaves = scene.RaisedDoorLeaves;
		GroundRanges = scene.GroundRanges();
		_warn = warn;
		Meshes.EnsureCapacity(Templates.Length + scene.MeshPaths.Count);
		foreach (var (key, kind, geometry) in Templates)
			Meshes[key] = new(kind, geometry);
		foreach (var path in scene.MeshPaths.Values)
			Meshes[path] = CollisionFile.Load(readFile(path), InstanceKind.FileMesh);
		foreach (var terrain in scene.Terrains)
			CollisionFile.LoadTerrain(terrain, readFile, Meshes);

		foreach (var part in scene.BgParts)
		{
			var pose = ExtractBgPartInfo(scene, part.Key, part.Transform, part.Crc, part.Analytic);
			if (pose.path.Length == 0)
				continue;
			if (layoutPoses != null && layoutPoses.TryGetValue(part.Key, out var original))
			{
				var layout = ExtractBgPartInfo(scene, part.Key, original, part.Crc, part.Analytic);
				Meshes[pose.path].Instances.Add(new LayoutPart(part.Key, part.Material, part.Mask, pose, layout) { Moving = part.Moving });
			}
			else
				Place(pose, part.Key, part.Material, part.Mask, InstanceOrigin.BgPart, part.Moving);
		}

		foreach (var box in scene.Colliders)
		{
			var material = box.NavigationMaterial;
			if (material == null && !MaterialRules.IsMissionFishingWater(box.Material))
				continue;
			var pose = ExtractColliderInfo(scene, box.Key, box.Transform, box.Crc, box.Type);
			if (pose.path.Length != 0)
				Place(pose, box.Key, material ?? box.Material, box.Mask, InstanceOrigin.Collider, box.Moving);
		}

		ExitRangeBounds.EnsureCapacity(scene.ExitRanges.Count);
		foreach (var exit in scene.ExitRanges)
			ExitRangeBounds.Add(CollisionBounds.Corners(new Matrix4x3(exit.Transform.Compose()), false));
	}

	private void Place((string path, Matrix4x3 transform, AABB bounds) pose, ulong id, ulong material, ulong mask, InstanceOrigin origin, bool moving)
	{
		var instance = new MeshInstance(id, pose.transform, pose.bounds, material, MaterialRules.Flags(material), default, mask, origin) { Moving = moving };
		Meshes[pose.path].Instances.Add(instance);
	}

	public (string path, Matrix4x3 transform, AABB bounds) ExtractBgPartInfo(SceneDefinition scene, ulong key, Transform instanceTransform, uint crc, bool analytic)
	{
		if (!analytic)
			return FilePlacement(scene.MeshPaths[crc], new Matrix4x3(instanceTransform.Compose()));
		if (!scene.AnalyticShapes.TryGetValue(crc, out var shape))
			return ("", Matrix4x3.Identity, default);

		var kind = (AnalyticKind)shape.Transform.Type;
		var half = (shape.Max - shape.Min) * .5f;
		if (kind == AnalyticKind.Cylinder)
			half.Z = half.X;
		var local = Matrix4x4.CreateScale(half);
		local.Translation = (shape.Min + shape.Max) * .5f;
		var world = new Matrix4x3(local * shape.Transform.Compose() * instanceTransform.Compose());
		var name = kind switch
		{
			AnalyticKind.Box => Box,
			AnalyticKind.Sphere => Sphere,
			AnalyticKind.Cylinder => MeshCylinder,
			AnalyticKind.Plane => KeyPlaneOneSided,
			_ => ""
		};
		return ShapePlacement(name, key, world);
	}

	public (string path, Matrix4x3 transform, AABB bounds) ExtractColliderInfo(SceneDefinition scene, ulong key, Transform instanceTransform, uint crc, ColliderType type)
	{
		var world = new Matrix4x3(instanceTransform.Compose());
		if (type == ColliderType.Mesh)
			return FilePlacement(scene.MeshPaths[crc], world);
		var name = type switch
		{
			ColliderType.Box => Box,
			ColliderType.Sphere => Sphere,
			ColliderType.Cylinder => Cylinder,
			ColliderType.Plane => KeyPlaneOneSided,
			ColliderType.PlaneTwoSided => DoublePlane,
			_ => ""
		};
		return ShapePlacement(name, key, world);
	}

	private (string, Matrix4x3, AABB) FilePlacement(string path, Matrix4x3 world)
		=> Meshes.TryGetValue(path, out var mesh) ? (path, world, mesh.WorldBounds(world)) : ("", world, default);

	private (string, Matrix4x3, AABB) ShapePlacement(string name, ulong key, Matrix4x3 world)
	{
		var bounds = name switch
		{
			"" => default,
			Sphere => CollisionBounds.Sphere(key, world, _warn),
			_ => CollisionBounds.Corners(world, name is KeyPlaneOneSided or DoublePlane)
		};
		return (name, world, bounds);
	}
}
