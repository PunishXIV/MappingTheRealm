using MappingTheRealm.Navigation.TravelUI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using Lumina.Excel.Sheets;
using PlayerState = FFXIVClientStructs.FFXIV.Client.Game.UI.PlayerState;

namespace MappingTheRealm.Navigation;

internal sealed partial class DiscoveryPage
{
    private sealed record Vista(DiscoveryZone Zone, DiscoveryDestination Entry, string Location, string Time,
        string Weather, string Search)
    {
        internal SightseeingWindow Window;
        internal string CurrentWeather = "";
        internal bool? Complete;
    }

    private Vista[]? vistas;
    private readonly List<Vista> visible = [];
    private readonly Dictionary<uint, byte[]> forecasts = [];
    private readonly Dictionary<uint, string> weatherNames = [];
    private long lastPeriod = -1;
    private long lastMinute = -1;
    private bool wasLoggedIn;
    private string vistaSearch = "";
    private bool openOnly, restrictedOnly, soonestFirst;
    private volatile string? batchStatus;

    private string WeatherName(uint id)
    {
        if (id == 0) return L.T("Unknown");
        if (!weatherNames.TryGetValue(id, out var name))
            weatherNames[id] = name = Svc.Data.GetExcelSheet<Weather>().GetRowOrDefault(id)?.Name.ExtractText() ?? L.F($"Weather {id}");
        return name;
    }

    private Vista MakeVista(DiscoveryZone zone, DiscoveryDestination entry)
    {
        var time = SightseeingWindow.Timed(entry) ? $"{FormatTime(entry.StartTime)}–{FormatTime(entry.EndTime)}" : L.T("All day");
        var weather = entry.WeatherId switch
        {
            0 => L.T("Any"),
            1 or 2 => $"{WeatherName(1)} / {WeatherName(2)}",
            _ => WeatherName(entry.WeatherId)
        };
        var location = MapLocation(entry);
        return new(zone, entry, location, time, weather,
            $"#{entry.LogNumber:000} {entry.Name} {zone.Name} {zone.ExpansionName} {entry.Emote} {weather} {location}");
    }

    private unsafe void RefreshWindows(long minute, bool loggedIn)
    {
        if (minute == lastMinute && loggedIn == wasLoggedIn) return;
        var manager = loggedIn ? WeatherManager.Instance() : null;
        long period = minute / SightseeingWindow.WeatherPeriod;
        if (period != lastPeriod || loggedIn != wasLoggedIn || manager == null) forecasts.Clear();
        wasLoggedIn = loggedIn;
        foreach (var row in vistas!)
        {
            var entry = row.Entry;
            if (!forecasts.TryGetValue(entry.Territory, out var forecast))
            {
                forecast = new byte[SightseeingWindow.ForecastPeriods];
                if (manager != null)
                {
                    var count = row.Zone.Destinations.Any(v => v.WeatherId != 0) ? forecast.Length : 1;
                    for (int i = 0; i < count; i++)
                        forecast[i] = manager->GetWeatherForDaytime((ushort)entry.Territory, i);
                }
                forecasts.Add(entry.Territory, forecast);
            }
            row.CurrentWeather = WeatherName(forecast[0]);
            row.Window = SightseeingWindow.Evaluate(entry, (int)(minute % 1440), forecast);
        }
        lastPeriod = period;
        lastMinute = minute;
    }

    internal static unsafe bool ExtendedArrLogUnlocked()
    {
        var state = PlayerState.Instance();
        return Svc.Objects.LocalPlayer != null && state != null && (int)state->SightseeingLogUnlockState > 1;
    }

    private unsafe void DrawSightseeing(DiscoveryZone[] zones, uint territory, Func<DiscoveryDestination, bool?> completed,
        bool busy, bool loggedIn)
    {
        vistas ??= zones.SelectMany(zone => zone.Destinations.Select(entry => MakeVista(zone, entry)))
            .OrderBy(row => row.Entry.Id).ToArray();
        long seconds = loggedIn ? Framework.GetServerTime() : DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var minute = SightseeingWindow.EorzeaMinutes(seconds);
        RefreshWindows(minute, loggedIn);

        var unit = ImGui.GetFontSize();
        DestinationTable.ExpansionFilter(zones.Select(z => (z.Expansion, z.ExpansionName)), ref expansionFilter);
        ImGui.SameLine();
        ImGui.SetNextItemWidth(MathF.Max(unit * 8, ImGui.GetContentRegionAvail().X - unit * 10));
        ImGui.InputTextWithHint("##vistaSearch", L.T("Vista, zone, weather or emote"), ref vistaSearch, 128);
        ImGui.SameLine();
        UiWidgets.SwitchLabel(L.T("Soonest first"), ref soonestFirst);

        visible.Clear();
        var extendedArr = ExtendedArrLogUnlocked();
        int visited = 0, open = 0, total = 0;
        foreach (var row in vistas)
        {
            if (!extendedArr && row.Entry.RequiresExtendedArrLog) continue;
            total++;
            row.Complete = completed(row.Entry);
            if (row.Complete == true) visited++;
            if (incompleteOnly && row.Complete == true || currentZoneOnly && row.Zone.Territory != territory ||
                expansionFilter != null && row.Zone.Expansion != expansionFilter || openOnly && !row.Window.Open ||
                restrictedOnly && row.Entry.WeatherId == 0 && !SightseeingWindow.Timed(row.Entry) ||
                !row.Search.Contains(vistaSearch, StringComparison.CurrentCultureIgnoreCase)) continue;
            if (row.Window.Open) open++;
            visible.Add(row);
        }
        if (ImGui.IsItemHovered()) ImGui.SetTooltip(L.T("Open vistas first, ordered by closing time, then upcoming windows."));
        var unlock = false;
        using (ImRaii.Disabled(busy || !visible.Exists(row => row.Complete == false)))
            unlock = ImGui.Button(L.T("Unlock all shown"));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(L.T("Visit unfinished vistas in these results, waiting for time and weather as needed.\nChanging filters later won't change the list. Use Stop to cancel."));
        ImGui.SameLine();
        ImGui.TextUnformatted(L.F($"ET {minute / 60 % 24:00}:{minute % 60:00}     {visible.Count} shown     {open} open now     {visited}/{total} visited overall"));
        if (visible.Count == 0)
        {
            ImGui.TextDisabled(L.T("No vistas match these filters."));
            return;
        }
        using var table = ImRaii.Table("##sightseeingLog", 7,
            DestinationTable.Flags | ImGuiTableFlags.Sortable | ImGuiTableFlags.SortTristate, new Vector2(0, -1));
        if (!table) return;
        ImGui.TableSetupScrollFreeze(0, 1);
        const ImGuiTableColumnFlags fixedWidth = ImGuiTableColumnFlags.WidthFixed | ImGuiTableColumnFlags.NoSort;
        const ImGuiTableColumnFlags stretch = ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.NoSort;
        ImGui.TableSetupColumn(L.T("No."), ImGuiTableColumnFlags.WidthFixed, unit * 3.2f);
        ImGui.TableSetupColumn(L.T("Vista / Zone"), stretch, 1.65f);
        ImGui.TableSetupColumn(L.T("Time (ET)"), fixedWidth, unit * 7.6f);
        ImGui.TableSetupColumn(L.T("Weather"), stretch, 1.25f);
        ImGui.TableSetupColumn(L.T("Emote / Location"), fixedWidth, unit * 8);
        ImGui.TableSetupColumn(L.T("Log"), stretch, 1.05f);
        ImGui.TableSetupColumn(L.T("Actions"), fixedWidth, unit * 4);
        ImGui.TableHeadersRow();
        var sort = ImGui.TableGetSortSpecs();
        var direction = sort.SpecsCount == 0 ? ImGuiSortDirection.None : sort.Specs.SortDirection;
        if (sort.SpecsDirty && direction != ImGuiSortDirection.None) soonestFirst = false;
        sort.SpecsDirty = false;
        if (soonestFirst) visible.Sort(static (a, b) =>
        {
            static int Order(Vista v) => v.Window.Open ? v.Window.ChangeIn ?? 1440 : 1441 + (v.Window.ChangeIn ?? 10000);
            var order = Order(a).CompareTo(Order(b));
            return order != 0 ? order : a.Entry.Id.CompareTo(b.Entry.Id);
        });
        else if (direction != ImGuiSortDirection.None)
            visible.Sort((a, b) =>
            {
                var order = a.Entry.LogNumber.CompareTo(b.Entry.LogNumber);
                if (order == 0) return a.Zone.Expansion.CompareTo(b.Zone.Expansion);
                return direction == ImGuiSortDirection.Descending ? -order : order;
            });
        if (unlock)
        {
            var targets = visible.Where(row => row.Complete == false).Select(row => row.Entry).ToArray();
            visiting = null;
            batchStatus = L.F($"Starting {targets.Length} vistas…");
            trip = travel.UnlockVistasAsync(targets, status => batchStatus = status);
            busy = true;
        }
        foreach (var row in visible)
        {
            using var id = ImRaii.PushId((int)row.Entry.Id);
            ImGui.TableNextRow();
            if (ImGui.TableNextColumn()) ImGui.TextUnformatted($"{row.Entry.LogNumber:000}");
            if (ImGui.TableNextColumn())
            {
                ImGui.TextWrapped(row.Entry.Name);
                ImGui.TextDisabled(row.Zone.Name);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(row.Zone.Name);
            }
            if (ImGui.TableNextColumn())
            {
                ImGui.TextUnformatted(row.Time);
                DrawAvailability(row, minute, seconds);
            }
            if (ImGui.TableNextColumn())
            {
                ImGui.TextWrapped(row.Weather);
                ImGui.TextDisabled(L.F($"Now  {row.CurrentWeather}"));
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(row.CurrentWeather);
            }
            if (ImGui.TableNextColumn())
            {
                ImGui.TextWrapped(row.Entry.Emote ?? "—");
                ImGui.TextDisabled(row.Location);
            }
            if (ImGui.TableNextColumn())
            {
                DestinationTable.StatusIcon(row.Complete, L.T("Visited"), L.T("Unfinished"));
                ImGui.TextDisabled(row.Zone.ExpansionName);
                if (ImGui.IsItemHovered()) ImGui.SetTooltip(row.Zone.ExpansionName);
            }
            if (ImGui.TableNextColumn()) DrawActions(row.Entry, busy, loggedIn, inline: false);
        }
    }

    private static void DrawAvailability(Vista row, long minute, long seconds)
    {
        var window = row.Window;
        DestinationTable.StatusIcon(window.Open, L.T("Time and weather requirements met"),
            window.ChangeIn == null ? L.T("No match in the current forecast") : L.T("Waiting for time or weather"), inline: true);
        if (window.ChangeIn is not int offset) return;
        long left = ((minute + offset) * 35 + 11) / 12 - seconds;
        ImGui.SameLine();
        ImGui.TextColored(DestinationTable.StatusColor(window.Open), window.Open ? L.F($"Ends {left / 60}:{left % 60:00}") : L.F($"In {left / 60}:{left % 60:00}"));
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(L.T("Real time remaining (minutes and seconds)"));
    }
}
