using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.Loader;

namespace MappingTheRealm.Navigation;

internal static class NavigationDiagnostics
{
    internal static void ReportMemory(long allocatedAtLoad)
    {
        using var process = Process.GetCurrentProcess();
        var before = GC.GetGCMemoryInfo();
        var beforeManaged = GC.GetTotalMemory(false);
        var allocatedSinceLoad = GC.GetTotalAllocatedBytes(false) - allocatedAtLoad;
        var gen0 = GC.CollectionCount(0);
        var gen1 = GC.CollectionCount(1);
        var gen2 = GC.CollectionCount(2);
        process.Refresh();
        var beforePrivate = process.PrivateMemorySize64;

        var timer = Stopwatch.StartNew();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        timer.Stop();

        var after = GC.GetGCMemoryInfo();
        var afterManaged = GC.GetTotalMemory(false);
        process.Refresh();
        var afterPrivate = process.PrivateMemorySize64;

        var currentContext = AssemblyLoadContext.GetLoadContext(typeof(Plugin).Assembly);
        var names = new List<string>();
        var allContexts = 0;
        foreach (var context in AssemblyLoadContext.All)
        {
            ++allContexts;
            foreach (var assembly in context.Assemblies)
            {
                if (assembly.GetName().Name != "MappingTheRealm") continue;
                names.Add($"{context.Name ?? "<unnamed>"}{(ReferenceEquals(context, currentContext) ? " (current)" : "")}");
                break;
            }
        }

        var report = $"Memory: before heap {before.HeapSizeBytes / 1048576.0:F1} MB, committed {before.TotalCommittedBytes / 1048576.0:F1} MB, " +
            $"fragmented {before.FragmentedBytes / 1048576.0:F1} MB, managed {beforeManaged / 1048576.0:F1} MB, private {beforePrivate / 1048576.0:F1} MB; " +
            $"GC {timer.Elapsed.TotalMilliseconds:F1} ms; after heap {after.HeapSizeBytes / 1048576.0:F1} MB, committed {after.TotalCommittedBytes / 1048576.0:F1} MB, " +
            $"fragmented {after.FragmentedBytes / 1048576.0:F1} MB, managed {afterManaged / 1048576.0:F1} MB, private {afterPrivate / 1048576.0:F1} MB; " +
            $"MappingTheRealm contexts: {names.Count} ({(names.Count == 0 ? "none" : string.Join(", ", names))}); all contexts: {allContexts}; " +
            $"allocated since plugin load {allocatedSinceLoad / 1048576.0:F1} MB process-wide; GCs gen0/1/2 {gen0}/{gen1}/{gen2}";
        Svc.Chat.Print($"[{Svc.PluginInterface.Manifest.Name}] {report}");
        Svc.Log.Info(report);
    }

    internal static void DumpScene()
    {
        try
        {
            var scene = new SceneDefinition();
            scene.FillFromActiveLayout();
            var folder = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "scenedumps");
            Svc.Chat.Print($"Scene dump: {SceneDump.Write(scene, folder)}");
        }
        catch (Exception exception)
        {
            Svc.Log.Error(exception, "Scene dump failed");
            Svc.Chat.Print($"Scene dump: {exception.Message}");
        }
    }

    internal static void CompareScene()
    {
        _ = Svc.Framework.Run(() =>
        {
            try
            {
                var live = new SceneDefinition();
                live.FillFromActiveLayout();
                unsafe
                {
                    var layout = FFXIVClientStructs.FFXIV.Client.LayoutEngine.LayoutWorld.Instance()->ActiveLayout;
                    if (layout == null || layout->InitState != 7 || layout->FestivalStatus is > 0 and < 5)
                        throw new InvalidOperationException("Active layout is not ready.");
                    var filter = LayoutAccess.FindFilter(layout);
                    var sourceTerritory = layout->TerritoryTypeId != 0 ? layout->TerritoryTypeId : live.TerritoryID;
                    var sourceRow = EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(sourceTerritory)
                        ?? throw new InvalidOperationException($"TerritoryType {sourceTerritory} is missing.");
                    var lvbPath = $"bg/{sourceRow.Bg}.lvb";
                    var readLayout = SceneFiles.CacheLayoutReads(static path => Svc.Data.GetFile(path)?.Data);
                    var lvb = readLayout(lvbPath)
                        ?? throw new FileNotFoundException($"Scene file is missing: {lvbPath}");
                    var (fileFilterKey, filterTerritory) = SceneInputs.FindFilterKey(lvb, layout->TerritoryTypeId, layout->CfcId,
                        layout->LayerFilterKey);
                    var fileTerritory = filterTerritory != 0 ? filterTerritory : layout->TerritoryTypeId;
                    if (fileTerritory == 0) fileTerritory = sourceTerritory;
                    var fileRow = EnglishData.Row<Lumina.Excel.Sheets.TerritoryType>(fileTerritory)
                        ?? throw new InvalidOperationException($"TerritoryType {fileTerritory} is missing.");
                    var rows = new System.Collections.Generic.List<ExdZoneSharedGroup>();
                    foreach (var row in fileRow.ZoneSharedGroup.Value) rows.Add(row);
                    var fileZoneSGs = SceneInputs.ZoneSharedGroupsAllDone(rows);
                    var files = SceneFiles.ForComparison(fileTerritory, live.CFCID, fileFilterKey,
                        Array.Empty<(ushort Id, ushort Phase)>(), fileZoneSGs, readLayout);
                    var liveFilterKey = filter != null ? filter->Key : 0;
                    var liveCacheKey = TerritoryIdentity.CacheKey(live);
                    var fileCacheKey = SceneInputs.CacheKey(fileRow.Bg.ToString(), fileFilterKey,
                        Array.Empty<uint>(), fileZoneSGs);
                    var folder = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "scenecompare",
                        $"{live.TerritoryID}-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}");
                    if (Directory.Exists(folder)) throw new IOException($"Capture folder already exists: {folder}");
                    Directory.CreateDirectory(folder);
                    SceneDump.Write(live, Path.Combine(folder, "live"));
                    SceneDump.Write(files, Path.Combine(folder, "files"));
                    var summary = SceneCompare.Write(live, files, Path.Combine(folder, "report.txt"),
                        liveFilterKey, fileFilterKey, liveCacheKey, fileCacheKey);
                    Svc.Chat.Print($"{summary} ({folder})");
                }
            }
            catch (Exception exception)
            {
                Svc.Log.Error(exception, "Scene compare failed");
                Svc.Chat.Print($"Scene compare: {exception.Message}");
            }
        });
    }
}
