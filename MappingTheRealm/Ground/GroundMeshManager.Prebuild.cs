using MappingTheRealm.Geometry;
using System.IO;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Threading;
using System.Collections.Generic;
using System;

namespace MappingTheRealm.Navigation.Terrain;

public sealed partial class GroundMeshManager
{
    private const double PrebuildStartMemoryGb = 3, PrebuildAbortMemoryGb = 1.5, PrebuildMinDiskGb = 10;
    internal const int PrebuildPollSeconds = 2;
    private readonly List<uint> prebuildQueue = [];
    private Session? prebuild;
    private FishingBuildActivity.Snapshot? lastBackgroundFishing;
    private bool prebuildPreparing;
    private CancellationTokenSource? preparation;
    private volatile MeshWork flightWork;
    internal MeshWork BackgroundFlightWork => flightWork;
    private volatile string preparationPhase = "Reading layout";
    private uint? preparingTerritory;
    private readonly Dictionary<uint, bool> prebuildResults = [];
    private readonly Dictionary<(uint Territory, bool Jumps), GroundBuildSample> groundBuildSamples = [];
    internal IReadOnlyDictionary<(uint Territory, bool Jumps), GroundBuildSample> GroundBuildSamples => groundBuildSamples;
    internal int PrebuildRevision { get; private set; }
    internal uint? BackgroundTerritory => prebuild?.Territory ?? preparingTerritory;
    internal string? BackgroundPhase => prebuild is { } s ? PrebuildPhase(s) : preparingTerritory.HasValue ? preparationPhase : null;
    internal int QueuedZones => prebuildQueue.Count;
    internal IReadOnlyList<uint> WaitingTerritories => prebuildQueue;
    internal int PrebuildFailures => prebuildFailed;
    internal int BatchProcessed => PrebuildRevision - batchStart;
    private int batchStart;
    private int flightColumnsDone, flightColumns;
    internal float BackgroundFlightProgress => preparationPhase == "Flight" && flightColumns > 0
        ? .99f * Volatile.Read(ref flightColumnsDone) / flightColumns : -1;
    internal MeshProgress? BackgroundProgress => prebuild is { } s ? ProgressOf(s) : null;
    internal string QueueWait => prebuildWait;
    private readonly Dictionary<uint, TaskCompletionSource<bool>> prebuildRequests = [];

    internal Task<bool> RequestPrebuild(uint territory)
    {
        if (prebuildRequests.TryGetValue(territory, out var pending)) return pending.Task;
        QueuePrebuild([territory]);
        var request = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        prebuildRequests.Add(territory, request);
        return request.Task;
    }

    private void ClearPrebuildQueue()
    {
        prebuildQueue.Clear();
        foreach (var request in prebuildRequests.Values) request.TrySetCanceled();
        prebuildRequests.Clear();
    }

    internal bool Unqueue(uint territory)
    {
        if (!prebuildQueue.Remove(territory)) return false;
        if (prebuildRequests.Remove(territory, out var request)) request.TrySetCanceled();
        return true;
    }

    internal bool Queued(uint territory) => prebuildQueue.Contains(territory);
    internal string BackgroundResult(uint territory) => prebuildResults.TryGetValue(territory, out var ok)
        ? ok ? "Complete" : "Failed" : "";

    private void PrebuildFinished(uint territory, bool success)
    {
        if (success) prebuildDone++;
        else prebuildFailed++;
        prebuildResults[territory] = success;
        PrebuildRevision++;
        if (prebuildRequests.Remove(territory, out var request)) request.TrySetResult(success);
    }

    private int prebuildDone, prebuildFailed, prebuildStartId;
    private long prebuildNextCheck;
    private string prebuildWait = "";

    public int QueuePrebuild(IEnumerable<uint> territories)
    {
        if (BackgroundTerritory == null && QueuedZones == 0) batchStart = PrebuildRevision;
        var added = 0;
        foreach (var territory in territories)
            if (!prebuildQueue.Contains(territory) && BackgroundTerritory != territory)
            {
                prebuildQueue.Add(territory);
                added++;
            }
        Svc.Log.Information("Ground prebuild: {Added} zones queued, {Queued} in the queue", added, prebuildQueue.Count);
        return added;
    }

    public void StopPrebuild()
    {
        ClearPrebuildQueue();
        prebuildWait = "";
        StopPreparing();
        if (prebuild is { } s)
        {
            End(s);
            prebuild = null;
        }
    }

    public List<uint> PrebuildCandidates() => PrebuildCandidates(seedFile, EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>,
        static path => Svc.Data.GetFile(path)?.Data, NavigationPreferences.Current.GroundMeshWanted);

    internal static List<uint> PrebuildCandidates(string seedFile, Func<uint, Lumina.Excel.Sheets.TerritoryType?> territory,
        Func<string, byte[]?> readFile, Func<uint, bool> wanted)
    {
        var seeded = new HashSet<uint>();
        ReadSeeds(seedFile, 0, seeded);
        var ids = new List<uint>(seeded);
        ids.Sort();
        var keys = new HashSet<string>();
        var result = new List<uint>();
        foreach (var id in ids)
        {
            if (territory(id) is not { } row ||
                row.TerritoryIntendedUse.RowId is not (0 or 1 or 3 or 41 or 48 or 61) || !wanted(id))
                continue;
            var bg = row.Bg.ToString();
            if (bg.Length == 0 || readFile($"bg/{bg}.lvb") is not { } lvb)
                continue;
            string key;
            try
            {
                key = SceneInputs.PrebuildLayout(row, bg, lvb).Key;
            }
            catch (InvalidDataException)
            {
                continue;
            }
            if (keys.Add(key))
                result.Add(id);
        }
        return result;
    }

    public string PrebuildStatus
    {
        get
        {
            var what = prebuild is { } s ? $"territory {s.Territory}, {PrebuildPhase(s)}"
                : prebuildPreparing ? $"T{preparingTerritory} {preparationPhase}"
                : prebuildQueue.Count == 0 ? "idle"
                : prebuildWait.Length > 0 ? prebuildWait : "waiting for the current zone";
            var disk = FreeDiskGb() is { } free ? $"{Fmt(free, "F1")} GB disk" : "disk space unavailable";
            return $"{what}; {prebuildQueue.Count} queued, {prebuildDone} done, {prebuildFailed} failed; " +
                $"{disk} and {Fmt(AvailableMemoryGb(), "F1")} GB memory free";
        }
    }

    private static string PrebuildPhase(Session s)
    {
        if (s.FishingActivity?.Progress is { Finished: false }) return "Fishing";
        var p = ProgressOf(s);
        return p.WalkReadySeconds < 0 ? $"meshes {p.Meshed} of {p.Total}"
            : s.Reachable ? $"jumps wave {s.WaveNumber}" : $"jumps {p.Done} of {p.Total}";
    }

    private bool PrebuildBlocked => !Svc.ClientState.IsLoggedIn || preparingScene || pendingKey != null || session is { CacheFinished: false };

    private void UpdatePrebuild()
    {
        if (disposed)
            return;
        var liveBusy = PrebuildBlocked;
        if (prebuild is { } s)
        {
            if (s.Ended || (s.PublishedAll && s.Threads.TrueForAll(static t => !t.IsAlive)))
            {
                if (s.FishingActivity?.Progress is { Finished: true } fishing) lastBackgroundFishing = fishing;
                prebuild = null;
                bool success = !s.Ended && s.CacheFinished && !s.CacheFailed && s.Failed.Count == 0;
                if (success && s.Rebuilt > 0 && s.ReusedAll == 0 && s.MeshOnly == 0 && s.WaveReused == 0 && s.FinishedSeconds > 0)
                    groundBuildSamples[(s.Territory, s.WithJumps)] = new(s.FinishedSeconds, s.Workers, s.JumpWorkers);
                PrebuildFinished(s.Territory, success);
                Svc.Log.Information("Ground prebuild of territory {Territory} {Result} after {Seconds} s; {Queued} queued",
                    s.Territory, success ? "done" : "failed", Fmt(s.Clock.Elapsed.TotalSeconds, "F1"), prebuildQueue.Count);
                CollectBuildGarbage("prebuild");
            }
            else if (liveBusy)
                PausePrebuild(s, "waiting for the current zone");
            else if (PrebuildCheckDue() && AvailableMemoryGb() < PrebuildAbortMemoryGb)
                PausePrebuild(s, $"waiting for {Fmt(PrebuildStartMemoryGb, "F0")} GB free memory");
            return;
        }
        if (preparingTerritory is { } reading && (liveBusy || PrebuildCheckDue() && AvailableMemoryGb() < PrebuildAbortMemoryGb))
        {
            StopPreparing();
            prebuildQueue.Insert(0, reading);
        }
        if (prebuildPreparing || prebuildQueue.Count == 0 || liveBusy || !PrebuildCheckDue())
            return;
        if (FreeDiskGb() is not { } disk)
        {
            prebuildWait = "waiting for the mesh cache drive's free space";
            return;
        }
        if (disk < PrebuildMinDiskGb)
        {
            Svc.Log.Warning("Ground prebuild stopped: {Disk} GB free on the mesh cache drive, {Needed} GB needed; {Queued} zones not built",
                Fmt(disk, "F1"), Fmt(PrebuildMinDiskGb, "F0"), prebuildQueue.Count);
            Svc.Chat.Print(L.F($"Ground prebuild stopped: {Fmt(disk, "F1")} GB free on the mesh cache drive, {Fmt(PrebuildMinDiskGb, "F0")} GB needed."));
            StopPrebuild();
            return;
        }
        var memory = AvailableMemoryGb();
        if (memory < PrebuildStartMemoryGb)
        {
            var wait = $"waiting for {Fmt(PrebuildStartMemoryGb, "F0")} GB free memory";
            if (prebuildWait != wait)
                Svc.Log.Information("Ground prebuild {Wait} ({Memory} GB free); {Queued} queued", wait, Fmt(memory, "F1"), prebuildQueue.Count);
            prebuildWait = wait;
            return;
        }
        prebuildWait = "";
        var territory = prebuildQueue[0];
        prebuildQueue.RemoveAt(0);
        Svc.Log.Information("Ground prebuild of territory {Territory} starts; {Queued} queued, {Memory} GB memory and {Disk} GB disk free",
            territory, prebuildQueue.Count, Fmt(memory, "F1"), Fmt(disk, "F1"));
        prebuildPreparing = true;
        preparingTerritory = territory;
        preparationPhase = "Reading layout";
        preparation = new();
        _ = PreparePrebuild(territory, prebuildStartId, preparation.Token);
    }

    private void PausePrebuild(Session s, string reason)
    {
        End(s);
        prebuild = null;
        prebuildQueue.Insert(0, s.Territory);
        prebuildWait = reason;
        Svc.Log.Information("Ground prebuild of territory {Territory} stopped, {Reason}", s.Territory, reason);
    }

    private void StopPreparing()
    {
        prebuildStartId++;
        preparation?.Cancel();
        preparingTerritory = null;
    }

    private bool PrebuildCheckDue()
    {
        var now = Stopwatch.GetTimestamp();
        if (now < prebuildNextCheck)
            return false;
        prebuildNextCheck = now + PrebuildPollSeconds * Stopwatch.Frequency;
        return true;
    }

    private async Task PreparePrebuild(uint territory, int startId, CancellationToken token)
    {
        GroundScene? state = null;
        try
        {
            state = await Task.Run(() => FileScene(territory, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "Ground prebuild of territory {Territory}: the scene could not be read", territory);
        }
        if (disposed)
            return;
        await Svc.Framework.Run(() =>
        {
            preparation?.Dispose();
            preparation = null;
            prebuildPreparing = false;
            preparingTerritory = null;
            if (disposed || startId != prebuildStartId)
                return;
            if (state == null)
                PrebuildFinished(territory, false);
            else if (PrebuildBlocked)
                prebuildQueue.Insert(0, territory);
            else if (session is { } live && live.State.CacheKey == state.CacheKey)
                PrebuildFinished(territory, !live.CacheFailed && live.Failed.Count == 0);
            else
                Start(state, "", territory, null, new Dictionary<ulong, FFXIVClientStructs.FFXIV.Client.LayoutEngine.Transform>(), prebuild: true);
        });
    }

    private GroundScene FileScene(uint territory, CancellationToken token)
    {
        var readFile = SceneFiles.CacheLayoutReads(static path => Svc.Data.GetFile(path)?.Data);
        var row = EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(territory)
            ?? throw new InvalidOperationException($"TerritoryType {territory} is missing.");
        var bg = row.Bg.ToString();
        if (bg.Length == 0) throw new InvalidOperationException($"Territory {territory} has no scene.");
        var lvb = readFile($"bg/{bg}.lvb") ?? throw new FileNotFoundException($"Scene file is missing: bg/{bg}.lvb");
        var (filterKey, zoneSgs, key) = SceneInputs.PrebuildLayout(row, bg, lvb);
        var baseKey = SceneInputs.BaseKey(key);
        var scene = SceneFiles.Fill(territory, row.ContentFinderCondition.RowId, filterKey,
            ReadOnlySpan<(ushort Id, ushort Phase)>.Empty, zoneSgs, readFile);
        token.ThrowIfCancellationRequested();
        flightColumnsDone = 0;
        flightColumns = 0;
        flightWork = MeshWork.Loading;
        preparationPhase = "Flight";
        var builder = new FlightMapBuilder(scene);
        Volatile.Write(ref flightColumns, builder.ColumnCount);
        TerritoryNavigation.PrebuildFlight(cacheFolder, key, scene, builder, token, () => Interlocked.Increment(ref flightColumnsDone), work => flightWork = work);
        token.ThrowIfCancellationRequested();
        preparationPhase = "Ground";
        var extractor = builder.Scene;
        var movingGroups = SceneFiles.MovingGroupKeys(territory, readFile);
        var inputs = SceneSoup.From(extractor, new Aabb(new Vector3(-1e9f), new Vector3(1e9f)), movingGroups, out _);
        return new GroundScene(territory, baseKey, GroundTiles.SceneHash(baseKey, TerritoryRules.Version), inputs,
            SupportsFlight: TerritoryRules.IsFlyingSupported(scene))
        {
            GateSides = row.ContentFinderCondition.RowId != 0 ? scene.GateSides() : []
        };
    }

    private double? FreeDiskGb() => CacheFreeDiskGb(cacheFolder.FullName);

    internal static double? CacheFreeDiskGb(string directory) =>
        GetDiskFreeSpaceEx(directory, out var available, out _, out _) ? available / 1073741824.0 : null;

    [LibraryImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetDiskFreeSpaceEx(string directory, out ulong available, out ulong capacity, out ulong free);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [System.Runtime.InteropServices.LibraryImport("kernel32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    private static double AvailableMemoryGb()
    {
        var status = new MemoryStatusEx { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref status) ? status.AvailPhys / 1073741824.0 : 0;
    }

    public static (int X, int Z) TileOf(Vector3 p) => ((int)MathF.Floor(p.X / GroundTiles.TileSize), (int)MathF.Floor(p.Z / GroundTiles.TileSize));
}
