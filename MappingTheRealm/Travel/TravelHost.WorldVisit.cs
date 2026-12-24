using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Game.Text.Evaluator;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    internal static readonly (uint Aetheryte, uint Territory, string Name)[] WorldVisitHubs =
        [(8, 129, "Limsa Lominsa"), (2, 132, "Gridania"), (9, 130, "Ul'dah")];
    private string? worldVisitStatus;

    internal static (uint Aetheryte, uint Territory, string Name) GetWorldVisitHub(uint id) =>
        WorldVisitHubs.FirstOrDefault(hub => hub.Aetheryte == id, WorldVisitHubs[0]);

    internal static WorldDCGroupType WorldVisitDataCenter(World world, ExcelSheet<WorldDCGroupType> centers) =>
        centers.GetRowOrDefault(world.Unknown0) is { } dc && dc.Region.RowId == world.DataCenter.Value.Region.RowId
            ? dc : world.DataCenter.Value;

    private Task VisitWorldFromIpcAsync(string? caller, uint worldId)
    {
        if (!Svc.Data.GetExcelSheet<World>().TryGetRow(worldId, out var world) || !world.IsPublic)
            throw new InvalidOperationException($"Invalid World Visit destination {worldId}.");
        return VisitWorldAsync(world, caller);
    }

    private async Task VisitWorldAsync(World destination, string? caller)
    {
        var requestedAt = StopGeneration;
        var (currentWorld, character) = await Svc.Framework.RunOnFrameworkThread(() =>
            (Svc.Objects.LocalPlayer?.CurrentWorld.ValueNullable, Svc.PlayerState.ContentId));
        if (currentWorld is not { } current)
            throw new InvalidOperationException("Log in before using World Visit.");

        var worldName = destination.Name.ExtractText();
        if (destination.RowId == current.RowId)
        {
            if (caller == UiOwner)
                await Svc.Framework.RunOnFrameworkThread(() => Svc.Chat.Print($"[MappingTheRealm] You are already on {worldName}."));
            return;
        }

        if (current.DataCenter.Value.Region.RowId != destination.DataCenter.Value.Region.RowId)
            throw new InvalidOperationException($"{worldName} is outside the region reachable through in-game World Visit.");

        if (requestedAt != StopGeneration) throw new OperationCanceledException("World Visit stopped.");
        var hub = GetWorldVisitHub(configuration.WorldVisitAetheryte);
        await RunRouteAsync(caller, "World Visit", $"{worldName} via {hub.Name}", async (nav, token) =>
        {
            await nav.PathToInteractableAsync(hub.Territory, hub.Aetheryte, token);
            nav.RecordRouteActivity($"Opening World Visit for {worldName}");
            Volatile.Write(ref worldVisitStatus, $"Opening World Visit for {worldName}");
            try
            {
                var menuText = Svc.Data.GetExcelSheet<RawRow>(name: "transport/Aetheryte")
                    .GetRow(3).ReadStringColumn(1).ExtractText().NormalizeWhitespaces();
                if (menuText.Length == 0)
                    throw new InvalidOperationException("The World Visit menu text is unavailable.");

                await WaitForWorldVisitAsync(() =>
                {
                    if (Svc.Objects.LocalPlayer?.CurrentWorld.RowId != current.RowId ||
                        Svc.PlayerState.ContentId != character || Svc.ClientState.TerritoryType != hub.Territory)
                        throw new InvalidOperationException("The character left the World Visit aetheryte.");
                    if (!AddonHelper.IsScreenAndPlayerReady()) return false;
                    if (IsVisitAddonReady("SelectString") || IsVisitAddonReady("SelectYesno") ||
                        IsVisitAddonReady("WorldTravelSelect"))
                        throw new InvalidOperationException("Close the open dialog before starting World Visit.");
                    return nav.InteractWithBaseId(hub.Aetheryte);
                }, 10, $"Could not interact with the {hub.Name} aetheryte.", token);

                await WaitForWorldVisitAsync(() => TryOpenWorldVisit(menuText),
                    10, $"The World Visit option is unavailable at the {hub.Name} aetheryte.", token);

                var dcName = WorldVisitDataCenter(destination, Svc.Data.GetExcelSheet<WorldDCGroupType>()).Name.ExtractText();
                var requestedTab = false;
                await WaitForWorldVisitAsync(() => SelectVisitWorld(worldName, dcName, ref requestedTab),
                    10, $"{worldName} is unavailable in the World Visit menu.", token);
                await WaitForWorldVisitAsync(() => ConfirmWorldVisit(destination.RowId, worldName),
                    10, $"The game did not show a confirmation for World Visit to {worldName}.", token);

                Volatile.Write(ref worldVisitStatus, $"Waiting for World Visit to {worldName}");
                nav.RecordRouteActivity($"Waiting for World Visit to {worldName}");
                await WaitForWorldVisitAsync(() => Svc.Objects.LocalPlayer?.CurrentWorld.RowId == destination.RowId &&
                    Svc.PlayerState.ContentId == character && AddonHelper.IsScreenAndPlayerReady(),
                    1800, $"Still waiting for the game to complete the World Visit to {worldName}.", token);
            }
            catch (OperationCanceledException) when (Volatile.Read(ref worldVisitStatus)?.StartsWith("Waiting", StringComparison.Ordinal) == true)
            {
                if (!disposed)
                    await Svc.Framework.RunOnFrameworkThread(() =>
                        Svc.Chat.Print("[MappingTheRealm] The game is still handling the World Visit transfer."));
                throw;
            }
            finally { Volatile.Write(ref worldVisitStatus, null); }
        });
    }

    private static async Task WaitForWorldVisitAsync(Func<bool> advance, int timeoutSeconds, string failure, CancellationToken token)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started).TotalSeconds < timeoutSeconds)
        {
            token.ThrowIfCancellationRequested();
            if (await Svc.Framework.RunOnFrameworkThread(() =>
                {
                    token.ThrowIfCancellationRequested();
                    return advance();
                }))
                return;
            await Task.Delay(200, token);
        }
        throw new InvalidOperationException(failure);
    }

    private static unsafe bool IsVisitAddonReady(string name) =>
        AddonHelper.TryGetAddonByName(name, out AtkUnitBase* addon) && AddonHelper.IsAddonReady(addon);

    private static unsafe bool TryOpenWorldVisit(string menuText) =>
        AddonHelper.TryGetAddonByName("SelectString", out AddonSelectString* addon) &&
        AddonHelper.IsAddonReady(&addon->AtkUnitBase) &&
        RouteExecutor.TrySelectMenuEntry(addon, menuText, StringComparison.OrdinalIgnoreCase);

    private static unsafe bool SelectVisitWorld(string world, string dataCenter, ref bool requestedTab)
    {
        if (!AddonHelper.TryGetAddonByName("WorldTravelSelect", out AtkUnitBase* addon) ||
            !AddonHelper.IsAddonReady(addon) || addon->AtkValuesCount <= 8)
            return false;
        var stage = AtkStage.Instance();
        if (stage is null || addon->AtkValues[8].Type != AtkValueType.UInt) return false;
        var strings = stage->GetStringArrayData(StringArrayType.WorldTranslate);
        var numbers = stage->GetNumberArrayData(NumberArrayType.WorldTranslate);
        var dcCount = (int)addon->AtkValues[8].UInt;
        if (strings is null || numbers is null || dcCount < 1 ||
            dcCount > strings->Size - 2 || dcCount > numbers->Size - 3)
            return false;

        var tab = 0;
        while (tab < dcCount && !strings->Span[tab].ToString().Equals(dataCenter, StringComparison.OrdinalIgnoreCase))
            tab++;
        if (tab == dcCount) return false;
        if (dcCount > 1 && !requestedTab)
        {
            requestedTab = true;
            if (addon->AtkValuesCount > 11 && addon->AtkValues[11].UInt != (uint)tab)
            {
                AddonHelper.Select(addon, 1, tab);
                return false;
            }
        }

        var start = dcCount + 2;
        var worldCount = Math.Min(numbers->Span[0] - 2, Math.Min(strings->Size - start, numbers->Size - start - 1));
        for (var i = 0; i < worldCount; i++)
        {
            if (!strings->Span[start + i].ToString().Equals(world, StringComparison.OrdinalIgnoreCase)) continue;
            var flags = numbers->Span[start + i + 1];
            if ((flags & 1) == 0 || (flags & 4) != 0)
                throw new InvalidOperationException($"{world} is disabled in the World Visit menu.");
            AddonHelper.Select(addon, 0, i + 2);
            return true;
        }
        return false;
    }

    private static unsafe bool ConfirmWorldVisit(uint worldId, string world)
    {
        if (!AddonHelper.TryGetAddonByName("SelectYesno", out AddonSelectYesno* addon) ||
            !AddonHelper.IsAddonReady(&addon->AtkUnitBase) ||
            addon->PromptText is null || addon->YesButton is null || !addon->YesButton->IsEnabled)
            return false;
        var agent = AgentWorldTravel.Instance();
        var prompt = (nint)(byte*)addon->PromptText->OriginalTextPointer;
        if (agent is null || agent->DestinationWorldId != worldId || prompt == 0) return false;
        var text = MemoryHelper.ReadSeStringNullTerminated(prompt).TextValue.NormalizeWhitespaces();
        Span<SeStringParameter> parameters = [world];
        if (!text.Equals(Svc.SeStringEvaluator.EvaluateFromAddon(12519, parameters).ExtractText().NormalizeWhitespaces(), StringComparison.Ordinal) &&
            !text.Equals(Svc.SeStringEvaluator.EvaluateFromAddon(12624, parameters).ExtractText().NormalizeWhitespaces(), StringComparison.Ordinal))
            return false;
        return AddonHelper.Click(&addon->AtkUnitBase, addon->YesButton);
    }
}
