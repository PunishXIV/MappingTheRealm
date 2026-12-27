using System;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Game;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;

namespace MappingTheRealm;

internal sealed partial class TravelHost
{
    private const string TravelCommandUsage = "/mtr flag, /mtr <district> <ward> [plot], /mtr address <number>, or /mtr <world>";

    internal void RunTravelCommand(string args) =>
        _ = RunUserTravelAsync(() => HandleTravelCommand(args));

    private Task HandleTravelCommand(string args)
    {
        var words = args.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (words[0].Equals("inn", StringComparison.OrdinalIgnoreCase))
        {
            if (words.Length != 1) throw new InvalidOperationException("Use /mtr inn.");
            return RunRouteAsync(UiOwner, "Inn", "nearest innkeeper", async (nav, token) =>
            {
                var inns = nav.TravelData.GetInnkeepers();
                var index = await nav.FindClosestDestinationAsync(inns.Select(i => (i.TerritoryId, i.Position)).ToArray(), token);
                if (index < 0) throw new InvalidOperationException("No reachable innkeeper was found.");
                var inn = inns[index];
                await nav.PathToAnyInteractableAsync(inn.TerritoryId, inn.Position, inn.Owners, token);
            });
        }

        if (words[0].Equals("gc", StringComparison.OrdinalIgnoreCase))
        {
            if (words.Length != 1) throw new InvalidOperationException("Use /mtr gc.");
            var (territoryId, officerId) = WorldTravel.MappingNavigator.GetPersonnelOfficer(Svc.PlayerState.GrandCompany.RowId);
            return RunRouteAsync(UiOwner, "GrandCompany", "Grand Company personnel officer",
                (nav, token) => nav.PathToInteractableAsync(territoryId, officerId, token));
        }

        EstateType? residence = args.Trim().ToLowerInvariant() switch
        {
            "fc" => EstateType.FreeCompanyEstate,
            "private" => EstateType.PersonalEstate,
            "apartment" => EstateType.ApartmentRoom,
            _ => null
        };
        if (residence is { } type)
            return RunRouteAsync(UiOwner, "EnterResidence", type.ToString(),
                (nav, token) => nav.EnterOwnedResidenceAsync(type, token));

        if (words[0].Equals("address", StringComparison.OrdinalIgnoreCase))
        {
            if (words.Length != 2 || !int.TryParse(words[1], out var id) || id < 1)
                throw new InvalidOperationException("Use /mtr address <number>.");
            return GoToAddressAsync(id);
        }

        if (words[0].Equals("flag", StringComparison.OrdinalIgnoreCase))
        {
            if (words.Length != 1)
                throw new InvalidOperationException("Use /mtr flag.");
            return GoToFlagAsync(UiOwner);
        }

        var english = Svc.Data.GetExcelSheet<TerritoryType>(ClientLanguage.English);
        foreach (var territory in TravelTerritories.HousingDistricts)
        {
            var count = MatchDistrict(words, english.GetRow(territory).PlaceName.Value.NameNoArticle.ExtractText());
            if (count == 0) count = MatchDistrict(words, TravelTerritories.TerritoryName(territory));
            if (count == 0) continue;

            var values = words.AsSpan(count);
            if (values.Length is < 1 or > 2 || !int.TryParse(values[0], out var ward) || ward is < 1 or > 30)
                throw new InvalidOperationException("Enter a ward from 1 to 30 and an optional plot from 1 to 60.");
            if (values.Length == 1) return TravelFromUiAsync(territory, null, ward);
            if (!int.TryParse(values[1], out var plot) || plot is < 1 or > 60)
                throw new InvalidOperationException("Enter a plot from 1 to 60.");
            return TravelToPlotFromUiAsync(territory, ward, plot);
        }

        if (words.Length == 1)
        {
            var input = words[0];
            var worlds = Svc.Data.GetExcelSheet<World>().Where(row => row.IsPublic)
                .Select(row => (World: row, Name: row.Name.ExtractText()));
            var exact = worlds.FirstOrDefault(row => row.Name.Equals(input, StringComparison.OrdinalIgnoreCase));
            if (exact.World.RowId != 0) return VisitWorldAsync(exact.World, UiOwner);

            if (input.Length >= 4)
            {
                var matches = worlds.Where(row => row.Name.StartsWith(input, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(row => row.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                if (matches.Length == 1) return VisitWorldAsync(matches[0].World, UiOwner);
                if (matches.Length > 1)
                    throw new InvalidOperationException($"'{input}' matches {string.Join(", ", matches.Select(row => row.Name))}. Enter more of the world name.");
            }
        }

        throw new InvalidOperationException("Use " + TravelCommandUsage + ".");
    }

    private static int MatchDistrict(string[] words, string district)
    {
        var name = district.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Take(name.Length).SequenceEqual(name, StringComparer.OrdinalIgnoreCase) ? name.Length : 0;
    }


    internal void TravelToAddress(int id) => _ = RunUserTravelAsync(() => GoToAddressAsync(id));

    private Task GoToAddressAsync(int id, string owner = UiOwner)
    {
        if (!configuration.Addresses.TryGetValue(id, out var address))
            throw new InvalidOperationException($"Address {id} does not exist.");
        return TravelToDestinationAsync(owner, address.TerritoryId, address.Position, address.Ward);
    }

    private Task GoToFlagAsync(string owner)
    {
        if (Navigation.MapUtils.ReadMapFlag() is not { } flag)
            throw new InvalidOperationException("No map flag is set.");
        if (TravelTerritories.IsHousing(flag.Territory) && flag.Territory != Svc.ClientState.TerritoryType)
            throw new InvalidOperationException("Use the Travel tab to choose a ward for this map flag.");
        return TravelToFlagAsync(owner, flag.Territory, flag.Position, null);
    }

    internal async Task RunUserTravelAsync(Func<Task> travel)
    {
        try { await travel(); }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!disposed)
                await Svc.Framework.RunOnFrameworkThread(() => Svc.Chat.PrintError($"[MappingTheRealm] {exception.Message}"));
        }
    }
}
