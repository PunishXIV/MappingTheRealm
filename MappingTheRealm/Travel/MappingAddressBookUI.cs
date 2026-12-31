using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.Game;
using JsonProperty = Newtonsoft.Json.JsonPropertyAttribute;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;

namespace MappingTheRealm;

public sealed class MappingAddress
{
    [JsonProperty("Name")]
    public string Name { get; init; } = string.Empty;
    [JsonProperty("TerritoryId")]
    public uint TerritoryId { get; init; }
    [JsonProperty("Position")]
    public Vector3 Position { get; init; }
    [JsonProperty("Ward")]
    public int? Ward { get; init; }
}

internal sealed class MappingAddressBookUI(MappingPluginConfiguration configuration, TravelHost plugin, Action save)
{
    private string name = string.Empty;
    private string? status;
    private static readonly JsonSerializerOptions AddressJson = new() { IncludeFields = true, WriteIndented = true };

    private static bool Button(string label, bool enabled = true)
    {
        using var disabled = Dalamud.Interface.Utility.Raii.ImRaii.Disabled(!enabled);
        return ImGui.Button(label);
    }

    internal void Draw(Action<int> shortcut)
    {
        ImGui.TextDisabled(Navigation.L.T("Save an address"));
        ImGui.SetNextItemWidth(MathF.Min(ImGui.GetContentRegionAvail().X, Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale * 280));
        ImGui.InputTextWithHint("##addressName", Navigation.L.T("Address name"), ref name, 80);
        if (Button(Navigation.L.T("Save current position"),
                enabled: !string.IsNullOrWhiteSpace(name) && Svc.Objects.LocalPlayer is not null))
            SaveCurrentPosition();

        if (Button(Navigation.L.T("Export to clipboard"), enabled: configuration.Addresses.Count > 0))
        {
            ImGui.SetClipboardText(JsonSerializer.Serialize(configuration.Addresses.Values, AddressJson));
            status = Navigation.L.F($"Copied {configuration.Addresses.Count} address(es).");
        }
        ImGui.SameLine();
        if (Button(Navigation.L.T("Import from clipboard")))
            ImportAddresses(ImGui.GetClipboardText());
        if (status is not null) ImGui.TextWrapped(status);

        if (configuration.Addresses.Count == 0) return;
        ImGui.TextWrapped(Navigation.L.T("Use /mtr address <number> to travel to a saved address."));
        int? remove = null;
        ImGui.TextWrapped(Navigation.L.T("Select an action, then press Ctrl, Shift or Alt with a letter or digit. Escape cancels."));
        if (ImGui.BeginTable("##addresses", 5, ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.RowBg))
        {
            ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed, Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale * (42));
            ImGui.TableSetupColumn(Navigation.L.T("Name"));
            ImGui.TableSetupColumn(Navigation.L.T("Area"));
            ImGui.TableSetupColumn(Navigation.L.T("Shortcuts"), ImGuiTableColumnFlags.WidthFixed, ImGui.CalcTextSize("Ctrl+Shift+Alt+W   " + Navigation.L.T("Clear")).X + 30);
            ImGui.TableSetupColumn(Navigation.L.T("Actions"), ImGuiTableColumnFlags.WidthFixed, Dalamud.Interface.Utility.ImGuiHelpers.GlobalScale * (145));
            ImGui.TableHeadersRow();
            foreach (var (id, address) in configuration.Addresses)
            {
                ImGui.PushID(id);
                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(id.ToString());
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(address.Name);
                ImGui.TableNextColumn();
                var area = TravelTerritories.TerritoryName(address.TerritoryId);
                ImGui.TextUnformatted(address.Ward is { } ward ? Navigation.L.F($"{area}, ward {ward}") : area);
                ImGui.TableNextColumn();
                shortcut(id);
                ImGui.TableNextColumn();
                if (Button(Navigation.L.T("Go"), enabled: !plugin.IsPathing)) plugin.TravelToAddress(id);
                ImGui.SameLine();
                if (Button(Navigation.L.T("Remove"))) remove = id;
                ImGui.PopID();
            }
            ImGui.EndTable();
        }
        if (remove is { } removedId && configuration.Addresses.Remove(removedId))
        {
            configuration.Shortcuts.Remove(removedId);
            save();
        }
    }

    private void SaveCurrentPosition()
    {
        var territory = Svc.ClientState.TerritoryType;
        if (territory == 0 || Svc.Objects.LocalPlayer is not { } player)
            return;
        var ward = TravelTerritories.IsHousing(territory) ? GetHousingWard() : null;
        if (TravelTerritories.IsHousing(territory) && ward is not (>= 1 and <= 30))
        {
            status = Navigation.L.T("The current housing ward is unavailable.");
            return;
        }
        var id = configuration.NextAddressId++;
        configuration.Addresses.Add(id, new MappingAddress
        {
            Name = name.Trim(),
            TerritoryId = territory,
            Position = player.Position,
            Ward = ward,
        });
        save();
        name = string.Empty;
        status = null;
    }

    private void ImportAddresses(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            status = Navigation.L.T("Copy an MTR address export before importing.");
            return;
        }

        var addresses = configuration.Addresses;
        var known = addresses.Values.Select(AddressKey).ToHashSet();
        var imported = new List<MappingAddress>();
        try
        {
            using var document = JsonDocument.Parse(json);
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                var address = ReadAddress(entry);
                if (known.Add(AddressKey(address))) imported.Add(address);
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            status = Navigation.L.T("The clipboard does not contain a valid MTR address export.");
            return;
        }

        if (imported.Count == 0)
        {
            status = Navigation.L.T("No new addresses to import.");
            return;
        }

        var nextId = Math.Max(configuration.NextAddressId, addresses.Count == 0 ? 1L : (long)addresses.Keys.Max() + 1);
        if (nextId + imported.Count > int.MaxValue)
        {
            status = Navigation.L.T("No address IDs are available for this import.");
            return;
        }

        foreach (var address in imported)
            addresses.Add((int)nextId++, address);
        configuration.NextAddressId = (int)nextId;
        save();
        status = Navigation.L.F($"Imported {imported.Count} address(es).");
    }

    private static (string Name, uint TerritoryId, Vector3 Position, int? Ward) AddressKey(MappingAddress address) =>
        (address.Name, address.TerritoryId, address.Position, address.Ward);

    private static MappingAddress ReadAddress(JsonElement entry)
    {
        var name = entry.GetProperty("Name").GetString()?.Trim();
        var territory = entry.GetProperty("TerritoryId").GetUInt32();
        var position = entry.GetProperty("Position");
        var coordinates = new Vector3(position.GetProperty("X").GetSingle(),
            position.GetProperty("Y").GetSingle(), position.GetProperty("Z").GetSingle());
        int? ward = entry.TryGetProperty("Ward", out var value) && value.ValueKind != JsonValueKind.Null
            ? value.GetInt32() : null;
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl) ||
            territory == 0 || !Svc.Data.GetExcelSheet<TerritoryType>().TryGetRow(territory, out _) ||
            !float.IsFinite(coordinates.X) || !float.IsFinite(coordinates.Y) || !float.IsFinite(coordinates.Z) ||
            (TravelTerritories.IsHousing(territory) ? ward is not (>= 1 and <= 30) : ward is not null))
            throw new JsonException("Invalid address.");

        return new MappingAddress { Name = name, TerritoryId = territory, Position = coordinates, Ward = ward };
    }

    internal static unsafe int? GetHousingWard()
    {
        var housing = HousingManager.Instance();
        return housing is null ? null : housing->GetCurrentWard() + 1;
    }
}
