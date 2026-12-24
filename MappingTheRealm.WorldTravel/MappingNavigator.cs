using System.Numerics;
using LgbFile = MappingTheRealm.WorldTravel.GameData.NavigationLgbFile;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using MappingTheRealm.WorldTravel.GameData;
using MappingTheRealm.WorldTravel.Interfaces;
using MappingTheRealm.WorldTravel.Models;
using MappingTheRealm.WorldTravel.Providers;
using Aetheryte = MappingTheRealm.WorldTravel.Models.Aetheryte;
using AetheryteSheet = Lumina.Excel.Sheets.Aetheryte;
using Warp = MappingTheRealm.WorldTravel.Models.Warp;
using WarpSheet = Lumina.Excel.Sheets.Warp;
using QuestSheet = Lumina.Excel.Sheets.Quest;

namespace MappingTheRealm.WorldTravel;

internal partial class MappingNavigator : IDisposable
{
    private readonly Dictionary<uint, Territory> Territories = new();
    private readonly Dictionary<uint, Aetheryte> Aetherytes = new();
    private readonly Dictionary<uint, WksAetheryte> WksAetherytes = new();
    private readonly Dictionary<uint, WarpNPC> WarpNpcs = new();
    private readonly Dictionary<uint, WarpOBJ> WarpObjs = new();
    private readonly Dictionary<uint, Warp> Warps = new();
    private readonly Dictionary<uint, Territory.ExitRange> ExitRanges = new();
    private readonly Dictionary<uint, PopRange> PopRanges = new();
    private readonly Dictionary<uint, ENPC> ENpcs = new();
    private readonly Dictionary<uint, EOBJ> EObjs = new();
    private readonly Dictionary<uint, PortalOBJ> PortalObjs = new();
    private readonly Dictionary<uint, ChocoboPorter> ChocoboPorters = new();
    private readonly Dictionary<string, LgbFile?> _lgbFiles = new(StringComparer.Ordinal);
    private List<MutexWarpGroup> _detectedMutexGroups = new();

    internal List<IMovementProvider> MovementProviders { get; private set; } = new();
    internal PathfindGraph Graph { get; private set; } = null!;

    public TerritoryNode? CurrentGoal { get; set; }
    public Dictionary<uint, int> CurrentHopsToGoal { get; } = new();
    internal bool _pathNeedsRecalcOnArrival;

    internal Dictionary<uint, ENPC> Menders { get; private set; } = new();

    private readonly Lumina.GameData _gameData;
    public void Dispose() => _gameData.Dispose();
    private readonly string _gameVersion;
    internal WalkReachabilityData WalkReachability { get; private set; }
    internal string GameVersion => _gameVersion;
    private readonly string? _localOverridePath;

    internal void UpdateReachability(uint territory, WalkReachabilityData.TerritoryData data)
    {
        if (_localOverridePath is null) throw new InvalidOperationException("No local override file configured.");
        WalkReachabilityData.Save(_localOverridePath, territory, data, _gameVersion);
        WalkReachability = WalkReachabilityData.Load(_localOverridePath, this);
        Graph.Build(this);
    }

    private readonly ExcelSheet<TerritoryType> _territorySheet;
    private readonly HashSet<uint> _restrictedTerritories;
    private readonly ExcelSheet<AetheryteSheet> _aetheryteSheet;
    private readonly ExcelSheet<HousingAethernet> _housingAethernetSheet;
    private readonly ExcelSheet<ENpcBase> _enpcBaseSheet;
    private readonly ExcelSheet<EObj> _eobjSheet;
    private readonly ExcelSheet<EObjName> _eobjNameSheet;
    private readonly ExcelSheet<WarpSheet> _warpSheet;
    private readonly ExcelSheet<ENpcResident> _enpcResidentSheet;
    private readonly ExcelSheet<ChocoboTaxi> _chocoboTaxiSheet;
    private readonly ExcelSheet<QuestSheet>? _questSheet;

    internal string HousingAethernetMenuText { get; }

    internal string GetTerritoryPlaceName(uint territoryId) =>
        _territorySheet.TryGetRow(territoryId, out var territory) && territory.PlaceName.IsValid
            ? territory.PlaceName.Value.Name.ExtractText()
            : string.Empty;

    internal uint DistrictPlaceId(uint territoryId) =>
        _territorySheet.TryGetRow(territoryId, out var territory) ? territory.PlaceName.RowId : 0;

    internal uint MoonTravelEventId => _entrances.GetValueOrDefault(CosmicExplorationScript)?.Talk.RowId ?? 0;
    internal string MoonTravelMenuText(uint row) => ReadMenuText(CosmicExplorationScript, row);

    internal string GetDistrictMenuName(uint territoryId) =>
        _territorySheet.TryGetRow(territoryId, out var territory) && territory.PlaceName.IsValid
            ? territory.PlaceName.Value.NameNoArticle.ExtractText()
            : string.Empty;

    private string ReadMenuText(string sheetName, uint rowId) =>
        _gameData.Excel.SheetNames.Contains(sheetName) &&
        _gameData.GetExcelSheet<RawRow>(name: sheetName) is { } sheet && sheet.TryGetRow(rowId, out var row)
            ? row.ReadStringColumn(1).ExtractText().Trim()
            : string.Empty;

    public MappingNavigator(string gameDir, string? localOverridePath = null, bool useEmbeddedSnapshot = true,
        int clientLanguage = (int)Lumina.Data.Language.English, string? snapshotOutput = null)
    {
        _gameData = new Lumina.GameData(gameDir, GameExcelLanguage.Options(clientLanguage));
        _gameVersion = ReadGameVersion(gameDir);

        _territorySheet = _gameData.GetExcelSheet<TerritoryType>()!;
        TerritoryAccess.Load(_territorySheet);
        _restrictedTerritories = _territorySheet.Where(TerritoryAccess.IsRestricted).Select(row => row.RowId).ToHashSet();
        _aetheryteSheet = _gameData.GetExcelSheet<AetheryteSheet>()!;
        _housingAethernetSheet = _gameData.GetExcelSheet<HousingAethernet>()!;
        _enpcBaseSheet = _gameData.GetExcelSheet<ENpcBase>()!;
        _eobjSheet = _gameData.GetExcelSheet<EObj>()!;
        _eobjNameSheet = _gameData.GetExcelSheet<EObjName>()!;
        _warpSheet = _gameData.GetExcelSheet<WarpSheet>()!;
        _enpcResidentSheet = _gameData.GetExcelSheet<ENpcResident>()!;
        _chocoboTaxiSheet = _gameData.GetExcelSheet<ChocoboTaxi>()!;
        _questSheet = _gameData.GetExcelSheet<QuestSheet>();
        HousingAethernetMenuText = ReadMenuText("transport/Aetheryte", 2);

        if (snapshotOutput != null || !useEmbeddedSnapshot || !TryLoadEmbeddedSnapshot())
        {
            PopulateEverything();
            BuildEventPathMoveRoutes();
            _lgbFiles.Clear();
            if (snapshotOutput != null) SaveSnapshot(snapshotOutput);
        }
        else
        {
            DetectAndApplyMutexWarpGroups();
        }

        foreach (var id in PortalObjs.Where(pair => pair.Value.QuestId == 0).Select(pair => pair.Key).ToArray())
            PortalObjs.Remove(id);

        foreach (var aetheryte in Aetherytes.Values)
            if (_aetheryteSheet.TryGetRow(aetheryte.Id, out var row))
                aetheryte.RequiredQuest = row.RequiredQuest.RowId;

        NormalizeAethernetArrivalTerritories();
        NormalizeWarpArrivalTerritories();
        AddSharedEventWarpSources();
        ReadEntrances();
        OccultAethernetShards = ReadOccultAethernetShards();
        AddOccultCrescentWarps();
        AddIslandSanctuaryWarp();
        AddScriptedQuestWarps(1000460, 133, 205);
        AddScriptedQuestWarps(1016234, 419, 427);
        AddScriptedQuestWarps(1006585, 153, 204);
        AddScriptedQuestWarps(1000423, 132, 204);
        AddScriptedQuestWarps(1004433, 130, 130);
        AddScriptedQuestWarps(1000106, 132, 132);
        AddScriptedQuestWarps(1002695, 128, 128);
        AddScriptedQuestWarps(1024113, 621, 738);
        AddScriptedQuestWarps(1054936, 1186, 1299, replacedWarpId: 131610);
        ApplyStoryVisibility();
        FirmamentShards = ReadFirmamentShards();

        WalkProvider walkProvider = new();

        MovementProviders =
        [
            new AethernetProvider(this),
            new WksAethernetProvider(this),
            new OccultAethernetProvider(OccultAethernetShards),
            new FirmamentAethernetProvider(FirmamentShards),
            new AetheryteProvider(this),
            new WarpProvider(this),
            new ExitRangeProvider(this),
            new PortalObjProvider(this),
            new MoonTravelProvider(this),
            new EventPathMoveProvider(this),
            new ChocoboPorterProvider(this)
        ];

        var allAnchors = new Dictionary<uint, List<TerritoryNode>>();
        foreach (IMovementProvider provider in MovementProviders)
        {
            foreach (TerritoryNode anchor in provider.GetAnchorNodes())
            {
                if (!allAnchors.TryGetValue(anchor.TerritoryId, out var list))
                    list = allAnchors[anchor.TerritoryId] = new List<TerritoryNode>();

                bool alreadyExists = false;
                foreach (TerritoryNode existing in list)
                {
                    if (Vector3.Distance(existing.Position, anchor.Position) < walkProvider.AnchorSnapEpsilon
                     && existing.Type == anchor.Type)
                    {
                        alreadyExists = true;
                        break;
                    }
                }

                if (!alreadyExists)
                    list.Add(anchor);
            }
        }

        walkProvider.WorldAnchors = allAnchors;
        MovementProviders.Add(walkProvider);

        _localOverridePath = localOverridePath;
        WalkReachability = WalkReachabilityData.Load(localOverridePath, this);

        Graph = new PathfindGraph();
        Graph.Build(this);
        Graph.LogSummary();

        Console.Error.WriteLine("[MappingNavigator] Initialized.");
    }

}
