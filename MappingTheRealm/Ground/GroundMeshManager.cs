using MappingTheRealm.Geometry;
using MappingTheRealm.Ground;
using MappingTheRealm.Ground.Build;
using MappingTheRealm.IO;
using MappingTheRealm.Transfers;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Numerics;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed record GroundScene(uint Territory, string CacheKey, ulong Hash, IReadOnlyList<SoupInput> Inputs,
    IReadOnlyDictionary<ulong, FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform>? LayoutPoses = null,
    HashSet<ulong>? MovingGroups = null, IReadOnlyList<GroundLink>? Links = null, bool SupportsFlight = false)
{
    internal IReadOnlyList<SoupInput> Gates { get; init; } = [];
    internal bool IsDuty { get; init; }
    internal Vector3[] GateSides { get; init; } = [];
}

public enum MeshPhase { Idle, Loading, Building, Ready }

public sealed record MeshProgress(MeshPhase Phase, int Done, int Meshed, int Total, int NonEmpty, int Polygons, int Cached, double Seconds,
    double WalkReadySeconds,
    double Rate, double EtaSeconds, double LastPublishMs, double WorkerMb, double PublishMb, int Gcs, double GcPauseMs)
{
    internal MeshWork Work { get; init; }
    internal int? WaveCompleted { get; init; }
    internal bool Finalizing { get; init; }
    internal int TransferDone => WaveCompleted ?? Done;
    internal int TransferTotal => WaveCompleted.HasValue ? Polygons : Total;
    internal float TransferFraction => Finalizing ? 1 : TransferTotal > 0 ? (float)TransferDone / TransferTotal : 0;
}

public sealed partial class GroundMeshManager : IDisposable
{
    private const int PublishIntervalMs = 250;
    private const float ReorderDistance = 64f;

    private sealed class Session(GroundScene state, string navmeshKey, uint optInTerritory, IReadOnlyDictionary<ColliderKey, ColliderSnapshot>? colliderBaseline, IReadOnlyDictionary<ulong, FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform> settledFilePoses, int x0, int z0, int x1, int z1, Vector3 position, string cacheFile, string tilesFile, string seedFile) : IDisposable
    {
        public readonly string CacheFile = cacheFile;
        public readonly string Folder = Path.GetDirectoryName(cacheFile)!;
        public readonly string TilesFile = tilesFile;
        public readonly string SeedFile = seedFile;
        public ulong SceneHash = state.Hash;
        public Vector3[] Seeds = [];
        public bool Reachable;
        public string ModeReason = "jumps off";
        public ReachableWaves? Waves;
        public NavTile?[]? WaveMeshes;
        public Thread? Coordinator;
        public readonly Dictionary<int, TileTransfers> WaveResults = [];
        public int WavePending, WaveNumber, WavePolygons, WaveCompleted, SnappedSeeds;

        public void RecordWaveResult(int index, TileTransfers links)
        {
            WaveResults.Add(index, links);
            WaveCompleted += Waves!.WaveSize(index);
        }

        public double WaveSeconds;
        public PerchFilter.Result? Perches;
        public Dictionary<(int X, int Z), TileReuse.WaveEntry>? WaveEntries;
        public int WaveReused;
        public string WavesFile => CacheFile + "waves";
        public string JumpsFile => CacheFile + "jumps";
        public bool JumpsComplete, RepackGround, LocalPatch, FinishLater;
        public GroundStore? Store;
        public Dictionary<(int X, int Z), NavTile?>? SceneMeshes;
        public int SavedStates => Housing ? GroundVariants.HousingLimit : GroundVariants.Limit;
        public int LayerJumps;
        public readonly HashSet<(int X, int Z)> LayerTiles = [], StaleTiles = [], UnsavedMeshes = [];
        public readonly List<FinishJob> FinishJobs = [];
        public readonly HashSet<(ulong Gate, object Version)> QueuedGates = [];
        public bool Finishing;
        public readonly object GenerationId = new();
        public bool IgnoreTransfers;
        public volatile bool CacheFinished;
        public bool CacheFailed;
        public volatile Task<FishingFile.Stand[]>? FishingPreviewTask;
        public volatile FishingBuildActivity? FishingActivity;
        public volatile bool FishingBuildRequested;
        public TransferTotals? Totals;
        public readonly object Gate = new();
        public readonly GroundScene State = state;
        public readonly bool Housing = TravelTerritories.IsHousing(state.Territory);
        public readonly string NavmeshKey = navmeshKey;
        public bool WithJumps { get; init; }
        public readonly IReadOnlyDictionary<ColliderKey, ColliderSnapshot>? StaticBaseline = colliderBaseline;
        public IReadOnlyDictionary<ColliderKey, ColliderSnapshot>? ColliderBaseline = colliderBaseline;
        public volatile IReadOnlyList<SoupInput>? LiveInputs;
        public volatile object CollisionId = new();
        public readonly WorldBuilder Links = new(GroundTiles.Settings.SeamHeightTolerance);
        public readonly GroundLinker Linker = new();
        public int LinkCount = -1;
        public bool LiveRebuilding, CheckRequested;
        public readonly HashSet<(int X, int Z)> PendingJumps = [];
        public Task? JumpWork;
        public CancellationTokenSource? JumpCancel;
        public WalkingChange? Early;
        public Task? GatePreparation;
        public CancellationTokenSource? GateCancel;
        public ulong RequestedGate, PreparedGate;
        public object? PreparedVersion;
        public Vector3 PreparedPosition;
        public GroundTiles.LiveCache? LiveCache;
        public GroundTiles.LiveCache? PlotCache;
        public HousingPatch? Patch;
        public readonly OpenGateState OpenGates = new();
        public int LiveRebuilds, LiveRebuiltTiles;
        public readonly IReadOnlyDictionary<ulong, FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform> SettledFilePoses = settledFilePoses;
        public readonly uint OptInTerritory = optInTerritory;
        public readonly uint Territory = state.Territory;
        public readonly int X0 = x0, Z0 = z0, X1 = x1, Z1 = z1;
        public readonly int Total = x1 < x0 || z1 < z0 ? 0 : (x1 - x0 + 1) * (z1 - z0 + 1);
        public readonly CancellationTokenSource Cts = new();
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public readonly List<Thread> Threads = [];
        public readonly ManualResetEventSlim Signal = new(false);

        public readonly TileWorkQueue Jobs = new(x0, z0, x1, z1, GroundTiles.TileSize, position);
        public readonly TilePublication Publication = new(x0, z0, x1, z1);
        public readonly Dictionary<int, NavTile> Tiles = [];
        public readonly Dictionary<(int X, int Z), NavTile?> Meshes = [];
        public readonly Dictionary<(int X, int Z), NavTile?> Candidates = [];
        public readonly Dictionary<(int X, int Z), TileEntry> CandidateEntries = [];
        public Dictionary<(int X, int Z), TileEntry> Entries = [];
        public readonly Dictionary<(int X, int Z), TileFingerprint> Fingerprints = [];
        public readonly Dictionary<(int X, int Z), ulong> MeshHashes = [];
        public readonly Dictionary<(int X, int Z), (GapFillState State, Reuse Reuse)> ExtendedStates = [];
        private Vector3 lastOrder = position;

        public List<((int X, int Z) Tile, NavTile Mesh)> Fresh = [];
        public bool Ended;
        public int Polygons;
        public bool Loading;
        public int Loaded;
        public int Built;
        public int ReusedAll, MeshOnly, Rebuilt;
        public volatile bool HasTileWork;
        public int OriginalEntryCount;
        public readonly HashSet<(int X, int Z)> Failed = [];
        public double FinishedSeconds = -1;
        public double WalkReadySeconds = -1;
        public double NormalReadySeconds = -1;
        public double ExtendedSeconds = -1;
        public int NormalReady;
        public int ExtendedTiles;
        public double LoadedSeconds;
        public double LastPublishMs;
        public long PublishBytes;
        public long WorkerBytes;
        public long SoupTicks, BuildTicks;
        public long SoupBytes;
        public int Workers, JumpWorkers;
        public ThreadPriority BuildPriority;
        public bool IgnoreCache, CacheOnly;
        public volatile bool CacheMiss;
        public bool Prebuild;
        public readonly (int Count, TimeSpan Pause) GcAtStart = Gc();
        public (int Count, TimeSpan Pause)? GcAtEnd;

        public static (int Count, TimeSpan Pause) Gc() =>
            (GC.CollectionCount(0) + GC.CollectionCount(1) + GC.CollectionCount(2), GC.GetTotalPauseDuration());

        public volatile bool PublishedAll;
        public volatile bool WalkingSaved;

        public void StoreMesh((int X, int Z) tile, NavTile? mesh)
        {
            Meshes[tile] = mesh;
            Publication.RecordMesh(tile);
        }

        public void Reorder(Vector3 player)
        {
            if (Vector2.Distance(new(player.X, player.Z), new(lastOrder.X, lastOrder.Z)) <= ReorderDistance)
                return;
            lock (Gate)
            {
                lastOrder = player;
                Jobs.Reorder(player);
            }
        }

        public void Dispose()
        {
            Cts.Dispose();
            Signal.Dispose();
        }

        public bool InRange((int X, int Z) t) => t.X >= X0 && t.X <= X1 && t.Z >= Z0 && t.Z <= Z1;
    }

    private volatile DirectoryInfo cacheFolder;
    private readonly string seedFile;
    private string? pendingKey;
    private string? failedKey;
    private string? housingWaitKey;
    private long housingWaitStart;
    private bool preparingScene;
    private int pendingStartId;
    private volatile bool disposed;

    private volatile MeshSnapshot? current;
    private volatile Session? session;
    private readonly GroundTiles.RecentLiveCaches liveCaches = new();

    internal const string EmbeddedSeeds = "embedded";
    private static readonly Lazy<Dictionary<uint, List<WorldTravelCache.Seed>>> GroundArrivals = new(() =>
        MappingTheRealm.WorldTravel.MappingNavigator.ReadGroundArrivals().ToDictionary(pair => pair.Key,
            pair => pair.Value.Select(seed => new WorldTravelCache.Seed(seed.Id, seed.Source, seed.Position)).ToList()));

    internal static IReadOnlyList<WorldTravelCache.Seed> ReadSeeds(string source, uint territory, HashSet<uint>? seeded = null)
    {
        if (source != EmbeddedSeeds)
            return WorldTravelCache.ReadSeeds(source, territory, out _, out _, out _, seeded);
        var arrivals = GroundArrivals.Value;
        seeded?.UnionWith(arrivals.Keys);
        return arrivals.GetValueOrDefault(territory) ?? [];
    }

    public GroundMeshManager(DirectoryInfo cacheFolder, string seedFile)
    {
        this.cacheFolder = cacheFolder;
        this.seedFile = seedFile;
    }

    internal void ChangeCacheFolder(DirectoryInfo folder)
    {
        cacheFolder = folder;
        prebuildResults.Clear();
        if (prebuild is { } building) PausePrebuild(building, "waiting for the current zone");
        else if (preparingTerritory is { } reading)
        {
            StopPreparing();
            prebuildQueue.Insert(0, reading);
        }
        pendingKey = null;
        pendingStartId++;
        failedKey = null;
        if (session is { } s) End(s);
    }

    internal volatile FurnitureCollision? Furniture;

    internal void SetFurniture(FurnitureCollision? furniture)
    {
        Furniture = furniture;
        if (session is { } s)
            lock (s.Gate)
            {
                s.Patch = null;
                s.CollisionId = new();
            }
    }

    internal object? CollisionVersion() => session?.CollisionId;

    public BodyQueries? Collision(Aabb region)
    {
        if (session is not { } s)
            return null;
        var (body, _) = GroundSoupAdapter.Build(s.LiveInputs ?? s.State.Inputs, region, GroundTiles.Body, extra: Furniture?.Inputs);
        return new BodyQueries(body, new CollisionBvh(body), GroundTiles.Body);
    }

    public MeshSnapshot? Current => current;

    private sealed record ArrivalSeedSet(uint Territory, Vector3[] Seeds);
    private ArrivalSeedSet arrivalSeeds = new(uint.MaxValue, []);

    public Vector3[] ArrivalSeeds(uint territory)
    {
        var cached = arrivalSeeds;
        if (cached.Territory == territory)
            return cached.Seeds;
        Vector3[] seeds = [];
        try
        {
            var found = ReadSeeds(seedFile, territory);
            seeds = new Vector3[found.Count];
            for (var i = 0; i < found.Count; i++) seeds[i] = found[i].Position;
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Arrival seeds unavailable for territory {Territory}", territory);
        }
        arrivalSeeds = new(territory, seeds);
        return seeds;
    }

    public MeshSnapshot? WalkSnapshot(string navmeshKey)
    {
        if (session is not { } s)
            return null;
        lock (s.Gate)
        {
            if (!ReferenceEquals(session, s) || s.NavmeshKey != navmeshKey || s.Publication.Published.Meshes != s.Total)
                return null;
            return s.Patch is { } patch && ReferenceEquals(patch.Base, current) && ReferenceEquals(patch.Live, Furniture)
                ? patch.Snapshot : current;
        }
    }

    internal IReadOnlyDictionary<ColliderKey, ColliderSnapshot>? ColliderBaseline(string navmeshKey)
    {
        if (session is not { } s)
            return null;
        lock (s.Gate)
            return ReferenceEquals(session, s) && s.NavmeshKey == navmeshKey ? s.ColliderBaseline : null;
    }

    internal IReadOnlyDictionary<ulong, FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform>? SettledFilePoses(
        string navmeshKey, IReadOnlyDictionary<ColliderKey, ColliderSnapshot> baseline)
    {
        if (session is not { } s)
            return null;
        lock (s.Gate)
            return ReferenceEquals(session, s) && s.NavmeshKey == navmeshKey && ReferenceEquals(s.ColliderBaseline, baseline)
                ? s.SettledFilePoses : null;
    }

    public bool Complete => session is { PublishedAll: true };

    internal bool WalkingSaved => session is { WalkingSaved: true };

    public bool WalkReady
    {
        get
        {
            if (session is not { } s)
                return false;
            lock (s.Gate)
                return s.Publication.Published.Meshes == s.Total;
        }
    }

    public MeshProgress Progress => session is { } s ? ProgressOf(s) : new(MeshPhase.Idle, 0, 0, 0, 0, 0, 0, 0, -1, 0, -1, 0, 0, 0, 0, 0);

    private static MeshProgress ProgressOf(Session s)
    {
        lock (s.Gate)
        {
            var phase = s.CacheMiss ? MeshPhase.Idle : s.Loading ? MeshPhase.Loading : s.FinishedSeconds >= 0 ? MeshPhase.Ready : MeshPhase.Building;
            var seconds = s.FinishedSeconds >= 0 ? s.FinishedSeconds : s.Clock.Elapsed.TotalSeconds;
            var built = s.Publication.Done - s.Loaded;
            var rate = s.Loading || built == 0 ? 0 : built / Math.Max(1e-3, seconds - s.LoadedSeconds);
            var eta = phase == MeshPhase.Building && rate > 0 ? (s.Total - s.Publication.Done) / rate : -1;
            var gc = s.GcAtEnd ?? Session.Gc();
            return new(phase, s.Publication.Done, s.Publication.Published.Meshes, s.Total, s.Tiles.Count, s.Polygons, s.Loaded, seconds,
                s.WalkReadySeconds, rate, eta, s.LastPublishMs,
                Interlocked.Read(ref s.WorkerBytes) / 1048576.0, s.PublishBytes / 1048576.0, gc.Count - s.GcAtStart.Count,
                (gc.Pause - s.GcAtStart.Pause).TotalMilliseconds)
            {
                WaveCompleted = s.Waves != null && s.Polygons > 0 && s.WaveSeconds == 0 ? s.WaveCompleted : null,
                Finalizing = s.WaveSeconds > 0 || phase == MeshPhase.Ready,
                Work = MeshActivity.Ground(s.Loading, s.OriginalEntryCount > 0,
                    s.HasTileWork || s.Built > 0,
                    s.LiveRebuilding || s.PendingJumps.Count != 0)
            };
        }
    }

    internal bool CacheMiss => session?.CacheMiss == true;

    public string Status => CacheMiss ? "No matching ground cache. Use /mtr reload to build it." : Progress switch
    {
        { Phase: MeshPhase.Idle } => "Idle",
        { Phase: MeshPhase.Ready } p => $"Ready, {p.NonEmpty} of {p.Total} tiles non-empty, {Fmt(p.Seconds, "F1")} s; walking ready after {Fmt(p.WalkReadySeconds, "F1")} s" +
            (session is { WithJumps: false } ? "; jumps off" : ""),
        { WalkReadySeconds: < 0 } p => $"Building meshes {p.Meshed} of {p.Total}",
        var p => session is { WithJumps: false }
            ? $"Walking ready after {Fmt(p.WalkReadySeconds, "F1")} s; jumps off"
            : session is { Reachable: true } s
                ? $"Walking ready after {Fmt(p.WalkReadySeconds, "F1")} s; jumps wave {s.WaveNumber}, {s.WavePolygons} polygons"
                : $"Walking ready after {Fmt(p.WalkReadySeconds, "F1")} s; jumps {p.Done} of {p.Total}",
    };

    private uint? requestedJumps;
    internal bool JumpsWanted(uint territory) => NavigationPreferences.Current.Ground.AllowJumps || requestedJumps == territory;

    internal bool JumpsReady => session is { WithJumps: true } && GenerationState == BuildState.Ready;

    internal BuildState GenerationState
    {
        get
        {
            if (session is not { } s) return failedKey == null ? BuildState.Unavailable : BuildState.Failed;
            if (s.CacheMiss) return BuildState.Failed;
            if (!s.CacheFinished) return BuildState.Busy;
            lock (s.Gate)
                return s.LiveRebuilding || s.PendingJumps.Count != 0 ? BuildState.Busy :
                    s.CacheFailed || s.Failed.Count > 0 ? BuildState.Failed : BuildState.Ready;
        }
    }

    internal bool JumpsPending
    {
        get
        {
            if (session is not { } s) return false;
            lock (s.Gate) return s.PendingJumps.Count != 0;
        }
    }

    internal bool AcceptsChanges
    {
        get
        {
            if (session is not { } s) return false;
            lock (s.Gate) return !s.LiveRebuilding && !s.Ended && (s.CacheFinished || s.Publication.Published.Meshes == s.Total);
        }
    }

    internal void RefreshChangedTiles(bool manual = false)
    {
        failedKey = null;
        if (session is not { } s) return;
        if (manual && s.State.IsDuty && GenerationState == BuildState.Ready)
            s.CheckRequested = true;
        else End(s);
    }

    internal void Restart(bool transfersOnly, bool restore = false, bool reuseJumps = false)
    {
        if (session is not { } s)
        {
            if (!restore) failedKey = null;
            return;
        }
        if (restore && s.PublishedAll) return;
        if (restore) requestedJumps = null;
        else if (transfersOnly && !NavigationPreferences.Current.Ground.AllowJumps) requestedJumps = s.OptInTerritory;
        End(s);
        Start(s.State, s.NavmeshKey, s.OptInTerritory, s.StaticBaseline, s.SettledFilePoses,
            ignoreCache: !restore && !transfersOnly, transfersOnly: transfersOnly && !reuseJumps && s.WithJumps);
    }

    public void Rebuild() => _ = Svc.Framework.Run(() =>
    {
        failedKey = null;
        if (session is not { } s)
            return;
        if (disposed || !NavigationPreferences.Current.GroundMeshWanted(Svc.ClientState.TerritoryType) ||
            s.OptInTerritory != Svc.ClientState.TerritoryType || TerritoryNavigation.InCutscene)
            return;
        End(s);
        Start(s.State, s.NavmeshKey, s.OptInTerritory, s.StaticBaseline, s.SettledFilePoses, ignoreCache: true);
    });

    public void Update(TerritoryNavigation navmesh)
    {
        UpdatePrebuild();
        var territory = Svc.ClientState.TerritoryType;
        var key = navmesh.CurrentKey;
        if (housingWaitKey != key)
        {
            housingWaitKey = null;
            housingWaitStart = 0;
        }
        var wanted = !disposed && NavigationPreferences.Current.GroundMeshWanted(territory) && key.Length > 0;
        if (!wanted || failedKey != key)
            failedKey = null;
        if (NavigationPreferences.Current.Ground.AllowJumps || requestedJumps != territory) requestedJumps = null;
        var s = session;
        if (s != null && (!wanted || s.NavmeshKey != key || s.OptInTerritory != territory ||
            s.WithJumps != JumpsWanted(territory)))
        {
            End(s);
            if (wanted && s.NavmeshKey == key && s.OptInTerritory == territory)
            {
                Start(s.State, s.NavmeshKey, s.OptInTerritory, s.StaticBaseline, s.SettledFilePoses, cacheOnly: navmesh.CacheOnly);
                s = session;
            }
            else
                s = null;
        }
        if (pendingKey != null && (!wanted || pendingKey != key))
        {
            pendingKey = null;
            pendingStartId++;
        }
        var captureWanted = wanted && !navmesh.SamplingLayout && (s == null || s.CheckRequested) && !preparingScene && failedKey != key;
        var housingPending = captureWanted && TerritoryNavigation.HousingWardPending(territory);
        if (housingPending && housingWaitKey == null)
        {
            housingWaitKey = key;
            housingWaitStart = Stopwatch.GetTimestamp();
        }
        if (captureWanted && (!housingPending || Stopwatch.GetElapsedTime(housingWaitStart).TotalSeconds >= 20))
        {
            if (housingWaitKey != null)
            {
                Svc.Log.Information($"Waited {Stopwatch.GetElapsedTime(housingWaitStart).TotalMilliseconds:F0} ms for housing ward data{(housingPending ? ", giving up" : "")}");
                housingWaitKey = null;
                housingWaitStart = 0;
            }
            try
            {
                if (s != null) s.CheckRequested = false;
                var scene = new SceneDefinition();
                scene.FillFromActiveLayout();
                navmesh.StabilizeGround(scene);
                var furnishings = scene.RemoveRuntimeFurnishings(scene.IsCosmicExploration);
                var plots = navmesh.Plots;
                plots?.ApplyBases(scene);
                var cacheKey = TerritoryIdentity.CacheKey(scene);
                var baseKey = SceneInputs.BaseKey(cacheKey) + (plots != null ? "_district" : TerritoryNavigation.HousingWardSuffix(scene.TerritoryID, divisionOnly: true));
                uint layoutTerritory = 0, layoutCfc = 0, layerFilterKey = 0;
                unsafe
                {
                    var layout = FFXIVClientStructs.FFXIV.Client.LayoutEngine.LayoutWorld.Instance()->ActiveLayout;
                    if (layout != null && layout->InitState == 7 && layout->FestivalStatus is not (> 0 and < 5))
                    {
                        layoutTerritory = layout->TerritoryTypeId;
                        layoutCfc = layout->CfcId;
                        layerFilterKey = layout->LayerFilterKey;
                    }
                }
                pendingKey = key;
                preparingScene = true;
                _ = PrepareScene(scene, territory, key, baseKey, navmesh, s,
                    ++pendingStartId, layoutTerritory, layoutCfc, layerFilterKey, furnishings);
            }
            catch (Exception ex)
            {
                failedKey = key;
                Svc.Log.Error(ex, "Ground scene capture failed");
            }
        }
        if (s != null && Svc.Objects.LocalPlayer is { } player)
        {
            s.Reorder(player.Position);
            if (JumpsPending) s.GateCancel?.Cancel();
            else if (navmesh.HasDutyGates && s.CacheFinished && s.PublishedAll && s.State.Gates.Count != 0)
                PrepareNearbyGates(s, player.Position);
        }
    }

    private void Start(GroundScene state, string navmeshKey, uint optInTerritory,
        IReadOnlyDictionary<ColliderKey, ColliderSnapshot>? colliderBaseline,
        IReadOnlyDictionary<ulong, FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform> settledFilePoses, bool ignoreCache = false,
        bool prebuild = false, bool transfersOnly = false, bool cacheOnly = false)
    {
        var (x0, z0, x1, z1) = GroundTiles.TileRange(state.Inputs);
        var position = prebuild ? Vector3.Zero : Svc.Objects.LocalPlayer?.Position ?? Vector3.Zero;
        var cacheFiles = GroundTiles.CacheFiles(cacheFolder.FullName, state.CacheKey);
        var s = new Session(state, navmeshKey, optInTerritory, colliderBaseline, settledFilePoses, x0, z0, x1, z1, position,
            cacheFiles.Ground, cacheFiles.Tiles, seedFile) { IgnoreCache = ignoreCache, IgnoreTransfers = transfersOnly, Prebuild = prebuild, CacheOnly = cacheOnly, WithJumps = JumpsWanted(optInTerritory) };
        if (prebuild) this.prebuild = s;
        else
        {
            s.LiveCache = liveCaches.Get(state.CacheKey, ignoreCache || transfersOnly);
            session = s;
        }
        if (s.Total == 0)
        {
            s.FinishedSeconds = 0;
            s.CacheFinished = true;
            s.WalkReadySeconds = 0;
            s.NormalReadySeconds = 0;
            s.ExtendedSeconds = 0;
            s.PublishedAll = true;
            Svc.Log.Information("Mesh for territory {Territory}: no ground tiles in the scene", s.Territory);
            return;
        }
        s.Loading = true;
        var preferences = NavigationPreferences.Current.Ground;
        var workers = s.Workers = preferences.WorkerCount;
        var jumpWorkers = s.JumpWorkers = s.WithJumps ? preferences.JumpWorkerCount : workers;
        var priority = s.BuildPriority = prebuild ? ThreadPriority.Lowest : preferences.BuildPriority;
        s.Threads.Add(NewThread(() => LoadAndStart(s), "MappingTheRealm ground loader"));
        for (var i = 0; i < workers; i++)
        {
            var meshOnly = i >= jumpWorkers;
            s.Threads.Add(NewThread(() => Work(s, meshOnly), $"MappingTheRealm ground worker {i}"));
        }
        s.Threads.Add(NewThread(() => Publish(s), "MappingTheRealm ground publisher"));
        s.Coordinator = new Thread(Coordinate) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = "MappingTheRealm ground waves" };
        s.Threads.Add(s.Coordinator);
        foreach (var thread in s.Threads)
            thread.Priority = priority;
        s.Threads[0].Start();
    }

    private static Thread NewThread(ThreadStart body, string name) => new(body) { IsBackground = true, Priority = ThreadPriority.BelowNormal, Name = name };

    private static void CollectBuildGarbage(string after)
    {
        if (!NavigationPreferences.Current.Ground.ReleaseMemoryAfterBuild)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
            return;
        }
        using var process = Process.GetCurrentProcess();
        var before = process.PrivateMemorySize64;
        var timer = Stopwatch.StartNew();
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        timer.Stop();
        process.Refresh();
        Svc.Log.Information("Released memory after the {After}: private bytes {Before} -> {Now} MB, GC pause {Ms} ms",
            after, before / 1048576, process.PrivateMemorySize64 / 1048576, timer.ElapsedMilliseconds);
    }

    private void End(Session s, bool failed = false)
    {
        s.Cts.Cancel();
        s.GateCancel?.Dispose();
        lock (s.Gate)
        {
            s.Ended = true;
            Monitor.PulseAll(s.Gate);
            if (session == s)
            {
                if (failed) failedKey = s.NavmeshKey;
                session = null;
                current = null;
            }
        }
        s.Signal.Set();
    }

    private static string Fmt(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);

    public void Dispose()
    {
        disposed = true;
        preparation?.Cancel();
        pendingKey = null;
        pendingStartId++;
        ClearPrebuildQueue();
        var deadline = Stopwatch.GetTimestamp();
        foreach (var s in new[] { session, prebuild })
        {
            if (s == null)
                continue;
            End(s);
            foreach (var t in s.Threads)
            {
                var remaining = 2000 - (int)Stopwatch.GetElapsedTime(deadline).TotalMilliseconds;
                if (t.IsAlive && (remaining <= 0 || !t.Join(remaining)))
                    Svc.Log.Warning("Mesh thread {Name} did not finish within 2 s", t.Name ?? "?");
            }
            if (s.Threads.TrueForAll(t => !t.IsAlive))
                s.Dispose();
        }
    }
}
