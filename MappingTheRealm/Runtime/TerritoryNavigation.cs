using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision.Math;
using MappingTheRealm.Navigation.Terrain;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace MappingTheRealm.Navigation;

public sealed partial class TerritoryNavigation : IDisposable
{
	public bool UseRaycasts = true;

	public string CurrentKey { get; private set; } = "";
	public TerritoryMap? Map { get; private set; }
	private CancellationToken mapLifetime;
	internal TerritoryMap? CurrentMap => mapLifetime.IsCancellationRequested ? null : Map;
	public FlightQuery? Query { get; private set; }
	public MappingTheRealm.Scene.DiveRanges? Dive { get; private set; }
	internal GroundMeshManager? Ground { get; set; }
	private readonly object _rebuiltTilesGate = new();
	private readonly List<(Vector2 Min, Vector2 Max)> _rebuiltTiles = [];
	private IReadOnlyDictionary<ColliderKey, ColliderSnapshot>? _guardColliderBaseline;
	internal IReadOnlyList<(Vector2 Min, Vector2 Max)> GroundGuardAreas => ChangedColliderAreas();
	internal (Vector2 Min, Vector2 Max)[] ChangedColliderAreas()
	{
		var baseline = Ground?.ColliderBaseline(CurrentKey);
		lock (_rebuiltTilesGate)
			return baseline != null && ReferenceEquals(_guardColliderBaseline, baseline) ? _rebuiltTiles.ToArray() : [];
	}
	private bool GroundMesh(bool allowUnreachable, out GroundMeshManager ground, out MeshSnapshot snapshot, out bool flyable,
		out IReadOnlyList<Vector3>? reachableFrom, bool openGates = false)
	{
		(ground, snapshot, flyable, reachableFrom) = (null!, null!, Query?.VolumeQuery != null, null);
		if (Ground is not { } g || g.WalkSnapshot(CurrentKey) is not { } s)
			return false;
		if (openGates)
		{
			if (g.OpenGateSnapshot(CurrentKey) is { } open) s = open;
			else g.PrepareOpenGates(CurrentKey);
		}
		(ground, snapshot) = (g, s);
		if (!allowUnreachable && !flyable)
			reachableFrom = g.ArrivalSeeds(s.Territory);
		return true;
	}

	public Vector3? FindPointOnFloor(Vector3 p, float halfExtentXZ = 5, bool allowUnreachable = true, bool allowUnlandable = false,
		bool jumpsRequested = false, bool openGates = false) =>
		GroundMesh(allowUnreachable, out var ground, out var snapshot, out var flyable, out var reachableFrom, openGates)
			? GroundRoutes.Floor(snapshot.World, snapshot.Locator, ground.Collision, p, halfExtentXZ, allowUnlandable || !flyable, reachableFrom,
				jumpsRequested || NavigationPreferences.Current.Ground.AllowJumps, ChangedColliderAreas()).Point
			: null;

	internal Vector3? FindMapDestinationFloor(Vector3 click, bool allowUnreachable = false, bool jumpsRequested = false,
		bool openGates = false) =>
		FindPointOnFloor(click with { Y = float.MaxValue }, WalkingPathValidation.MapClickSnapRadius, allowUnreachable, jumpsRequested: jumpsRequested, openGates: openGates)
			is { } floor && WalkingPathValidation.IsNearMapClick(click, floor) ? floor : null;

	public Vector3? FindNearestPointOnMesh(Vector3 p, float halfExtentXZ = 5, float halfExtentY = 5, bool allowUnreachable = true,
		bool openGates = false) =>
		GroundMesh(allowUnreachable, out _, out var snapshot, out _, out var reachableFrom, openGates)
			? GroundRoutes.NearestPoint(snapshot.World, snapshot.Locator, p, halfExtentXZ, halfExtentY, reachableFrom,
				NavigationPreferences.Current.Ground.AllowJumps, ChangedColliderAreas())
			: null;

	private async Task WaitForLandingMesh(Vector3[] goals, CancellationToken cancel)
	{
		if (Ground?.WalkSnapshot(CurrentKey) == null && Query is { } query && Array.Exists(goals, query.NeedsGroundMesh))
			await Svc.Framework.Run<MeshSnapshot?>(() => WalkSnapshotAsync(cancel, stopOnFailure: true), cancel).ConfigureAwait(false);
	}

	internal async Task<MeshSnapshot?> WalkSnapshotAsync(CancellationToken cancel, bool stopOnFailure = false)
	{
		for (var waited = false; ; waited = true)
		{
			if (Ground?.WalkSnapshot(CurrentKey) is { } snapshot)
				return snapshot;
			if (Ground == null || !NavigationPreferences.Current.GroundMeshWanted(Svc.ClientState.TerritoryType))
			{
				LogInfo("Walking query: the ground mesh is off in this territory");
				return null;
			}
			if (stopOnFailure && Ground.GenerationState == BuildState.Failed)
				return null;
			if (!waited)
				LogInfo("Path query waits for the ground mesh");
			await Task.Delay(100, cancel);
		}
	}

	public Vector3? SnapToMesh(Vector3 position)
	{
		for (var height = 1f; height <= 10f; height += 1f)
		{
			var probe = position with { Y = position.Y + height };
			if ((FindNearestPointOnMesh(probe) ?? FindPointOnFloor(probe)) is { } point)
				return point;
		}
		return null;
	}

	internal Func<Vector3, (bool Known, Vector3? Point)>? GroundLanding() =>
		Ground is { } ground && ground.WalkSnapshot(CurrentKey) is { } snapshot
			? to => GroundRoutes.Landing(snapshot.Locator, ground.Collision, to, ChangedColliderAreas())
			: null;

	private Func<Vector3, List<Vector3>, bool, int>? BodySweep() => Ground is { } ground ? FlightQuery.BodySweep(ground.Collision) : null;

	internal bool IsCurrentMeshReady => !LayoutDeferred && Query is not null && CurrentKey.Length > 0 && CurrentKey == _identity.Read();
	public event Action<TerritoryMap?, FlightQuery?>? OnMapChanged;
	public event Action<IReadOnlyList<(Vector2 Min, Vector2 Max)>, IReadOnlyList<Vector3>>? OnTilesRebuilt;
	internal event Action<uint, Vector2, Vector2>? GroundChanged;
	private CancellationToken _announcedGround;

	internal MeshSnapshot? CurrentGround =>
		Ground?.WalkSnapshot(CurrentKey) is { } mesh && mesh.Territory == Svc.ClientState.TerritoryType && IsCurrentMeshReady ? mesh : null;

	internal void AnnounceGround()
	{
		if (Ground?.WalkSnapshot(CurrentKey) is not { } mesh || mesh.Lifetime == _announcedGround || CurrentGround == null)
			return;
		_announcedGround = mesh.Lifetime;
		GroundChanged?.Invoke(mesh.Territory, new(-GroundTiles.WorldLimit), new(GroundTiles.WorldLimit));
	}

	private readonly TerritoryIdentity _identity = new();
	private TerritoryLoad? _active;
	internal bool CacheOnly => _active?.CacheOnly == true;
	internal bool FlightCacheMiss => _active?.CacheMiss == true;
	internal bool CacheMiss => FlightCacheMiss || Ground?.CacheMiss == true;
	internal object LoadOwner => (object?)_active ?? this;
	internal BuildState LoadState => _active == null ? BuildState.Unavailable :
		!_active.Finished ? BuildState.Busy : Query != null && mapLifetime == _active.Token ? BuildState.Ready : BuildState.Failed;
	internal CancellationToken CurrentLoadToken => _active?.Token ?? default;
	internal MeshWork FlightWork => _active?.Work ?? MeshWork.Loading;
	internal bool RefreshingLayout => _colliderRebuildRunning;
	public float LoadTaskProgress => _active?.Progress ?? -1;

	private readonly TerritoryWorkQueue _work = new(
		static action => Svc.Framework.Run(action),
		static error => Svc.Log.Error(error, "Territory work failed"));

	internal TerritoryWorkQueue Work => _work;
	public bool PathfindInProgress => _work.Searches > 0 || Volatile.Read(ref _waitingRoutes) > 0;

	private volatile DirectoryInfo _cacheDir;

	public TerritoryNavigation(DirectoryInfo cacheDir)
	{
		_cacheDir = cacheDir;
		cacheDir.Create();
	}

	internal void ChangeCacheFolder(DirectoryInfo folder)
	{
		_cacheDir = folder;
		if (CurrentKey.Length > 0) ReloadLayout(true, !NavigationPreferences.Current.AutoBuild);
	}

	public void Dispose()
	{
		_switches.Dispose();
		Retire();
	}

	internal bool LayoutDeferred { get; private set; }

	public void Update()
	{
		var loggedIn = Svc.ClientState.IsLoggedIn;
		var watching = InCutscene;
		var next = loggedIn && !watching ? _identity.Read() : "";
		var resuming = LayoutDeferred && !watching && loggedIn;
		var transitioning = resuming && (Svc.Condition[ConditionFlag.BetweenAreas] ||
			Svc.Condition[ConditionFlag.BetweenAreas51] || Svc.Objects.LocalPlayer == null ||
			HousingWardPending(Svc.ClientState.TerritoryType));
		LayoutDeferred = LayoutKey.DeferUpdate(watching, LayoutDeferred, loggedIn, transitioning, next);
		if (LayoutDeferred) return;
		if (resuming) _checks.Request("cutscene ended", DateTime.Now, true);
		var housing = resuming ? HousingWardSuffix(Svc.ClientState.TerritoryType) : "";
		var prefs = NavigationPreferences.Current;
		if (LayoutKey.NeedsReload(CurrentKey, next, _colliderCache?.Name, housing) ||
			CacheOnly && CacheMiss && prefs.AutoLoad && prefs.AutoBuild)
		{
			if (!prefs.AutoLoad && CurrentKey.Length == 0)
				return;
			if (next == CurrentKey) Ground?.RefreshChangedTiles();
			CurrentKey = prefs.AutoLoad ? next : "";
			ReloadLayout(true, !prefs.AutoBuild);
		}
		CheckColliderChanges();
	}

	public bool Reload(bool allowLoadFromCache)
	{
		if (!Svc.ClientState.IsLoggedIn || InCutscene || LayoutDeferred || Svc.Objects.LocalPlayer == null ||
			Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51] ||
			HousingWardPending(Svc.ClientState.TerritoryType)) return false;
		var key = _identity.Read();
		if (key.Length == 0) return false;
		CurrentKey = key;
		if (allowLoadFromCache && Ground?.CacheMiss == true) Ground.RefreshChangedTiles();
		ReloadLayout(allowLoadFromCache);
		return true;
	}

	private void ReloadLayout(bool allowLoadFromCache, bool cacheOnly = false)
	{
		Retire();
		lock (_rebuiltTilesGate)
		{
			_rebuiltTiles.Clear();
			_guardColliderBaseline = null;
		}
		ResetColliderTracking();
		animations.Clear();
		fileDoors.Clear();
		fileDoorLeaves.Clear();
		fileRaisedDoorLeaves = [];
		encounterArenas = [];
		sampling = null;
		if (CurrentKey.Length > 0)
		{
			var load = new TerritoryLoad(cacheOnly);
			sampling = _active = load;
			_work.Post(token => LoadAsync(load, allowLoadFromCache, token), load.Token);
		}
	}

	private static bool InDuty => Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56];

	internal static bool InCutscene => Svc.Condition[ConditionFlag.WatchingCutscene] ||
		Svc.Condition[ConditionFlag.WatchingCutscene78] || Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent];

	internal static unsafe bool HousingWardPending(uint territoryId)
	{
		if (EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(territoryId)?.TerritoryIntendedUse.RowId != 13)
			return false;
		var housing = HousingManager.Instance();
		return housing == null || housing->OutdoorTerritory == null || !housing->OutdoorTerritory->IsLoaded() ||
			Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51] ||
			Svc.Objects.LocalPlayer == null || !AddonHelper.IsScreenReady();
	}

	internal static unsafe string HousingWardSuffix(uint territoryId, bool divisionOnly = false)
	{
		if (EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(territoryId)?.TerritoryIntendedUse.RowId != 13)
			return "";
		var housing = HousingManager.Instance();
		if (housing == null || housing->OutdoorTerritory == null || !housing->OutdoorTerritory->IsLoaded() ||
			Svc.Objects.LocalPlayer is not { } player)
			return "";
		var division = housing->GetCurrentDivision();
		return divisionOnly ? $"_division{division}" : $"_w{player.CurrentWorld.RowId}-{housing->GetCurrentWard()}-{division}";
	}

	private async Task<T> RunExclusive<T>(TerritoryLoad? active, Func<CancellationToken, T> work, CancellationToken externalCancel)
	{
		if (active is null)
			throw new InvalidOperationException("Can't initiate query - navmesh is not loaded");

		return await _work.Worker(work, active.Token, externalCancel).ConfigureAwait(false);
	}

	public async Task<List<Vector3>> QueryPathBasic(Vector3 from, Vector3 to, bool flying, float range = 0, CancellationToken externalCancel = default, Vector3? avoidCenter = null, float avoidRadius = 0, bool interactionApproach = false,
		bool openGates = false)
	{
		var result = await PlanOnFreshCollision(() =>
			QueryPath(from, to, flying, range, externalCancel, avoidCenter, avoidRadius, 0, interactionApproach, openGates), externalCancel);
		return result.ConvertAll(static w => w.Position);
	}

	public static void RegisterExitRanges(TerritoryMap mesh, SceneDefinition scene)
	{
		foreach (var exit in scene.ExitRanges)
		{
			var transform = new Matrix4x3(exit.Transform.Compose());
			var pop = scene.LocalDestination(exit);
			mesh.ExitRanges.Add(new((uint)(exit.Key >> 32), transform, pop));
		}
	}

	private static void Log(string message) => Svc.Log.Debug($"[TerritoryNavigation] [{Environment.CurrentManagedThreadId}] {message}");
	private static void LogInfo(string message)
	{
		NavigationRecording.Active?.Record("Navigation", message);
		Svc.Log.Info($"[TerritoryNavigation] [{Environment.CurrentManagedThreadId}] {message}");
	}
}
