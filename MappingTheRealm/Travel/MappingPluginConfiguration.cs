using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using Dalamud.Configuration;
using Dalamud.Plugin;
using MappingTheRealm.Navigation;
using Newtonsoft.Json.Linq;

namespace MappingTheRealm;

[Serializable]
public sealed class MappingPluginConfiguration : MappingTheRealm.Navigation.Settings.WorldTravelSettings, IPluginConfiguration
{
    [Newtonsoft.Json.JsonProperty("Version")]
    public int Version { get; set; } = 1;
    public List<Navigation.AvoidanceArea> Avoidance { get; set; } = [];
    [Newtonsoft.Json.JsonProperty(DefaultValueHandling = Newtonsoft.Json.DefaultValueHandling.Include)]
    public bool SetupPending { get; set; }
    public int SetupStep { get; set; }
    [Newtonsoft.Json.JsonProperty(NullValueHandling = Newtonsoft.Json.NullValueHandling.Ignore)]
    public List<uint>? SetupPrebuild { get; set; }
    public string MeshFolder { get; set; } = "";
    public string Language { get; set; } = "";
    public Dictionary<int, int> Shortcuts { get; set; } = [];
    public bool MapTravel { get; set; }
    public bool MapPreview { get; set; }
    public bool MapSave { get; set; }
    public bool MapInspector { get; set; }
    public bool MenuTravel { get; set; }
    public bool? ChatTwoTravel { get; set; }
    public bool ShowWorldAndHousingUI { get; init; }
    public Navigation.UiLayout Layout { get; set; } = new();
    public bool ShouldSerializeLayout() => Layout.Version != 0;
    public string ActiveProfile { get; set; } = "Current settings";
    public Dictionary<string,Ipc.MovementOptions> Profiles { get; set; } = [];
    [Newtonsoft.Json.JsonProperty("Addresses")]
    public SortedDictionary<int, MappingAddress> Addresses { get; set; } = [];
    [Newtonsoft.Json.JsonProperty("NextAddressId")]
    public int NextAddressId { get; set; } = 1;
    [Newtonsoft.Json.JsonProperty("WorldVisitAetheryte")]
    public uint WorldVisitAetheryte { get; set; } = 8;
    [Newtonsoft.Json.JsonProperty("CharacterSettings")]
    public Dictionary<ulong, MappingPluginConfiguration> CharacterSettings { get; set; } = [];

    internal static MappingPluginConfiguration Load(IDalamudPluginInterface pluginInterface, DirectoryInfo navigationDirectory)
    {
        var current = pluginInterface.ConfigFile.FullName;
        using var migrationLock = new MeshFileLock(current, CancellationToken.None);
        var parent = pluginInterface.ConfigDirectory.Parent?.FullName ?? "";
        var previous = Path.Combine(parent, "MappingTheRealm_Native.json");
        var source = File.Exists(current) ? current : File.Exists(previous) ? previous : null;
        if (source != null)
        {
            var json = JObject.Parse(File.ReadAllText(source));
            if (RewriteSettings.HasSetupState(json))
            {
                if (source == current)
                    return pluginInterface.GetPluginConfig() as MappingPluginConfiguration
                        ?? throw new InvalidDataException("Cannot load MappingTheRealm settings. The existing file was left intact.");

                var imported = json.ToObject<MappingPluginConfiguration>()
                    ?? throw new InvalidDataException("Invalid legacy MappingTheRealm configuration.");
                pluginInterface.SavePluginConfig(imported);
                return imported;
            }

            RewriteSettings.BackUp(source);
        }

        var reset = RewriteSettings.ArchiveNavigation(navigationDirectory);
        var configuration = new MappingPluginConfiguration();
        var legacy = Path.Combine(parent, "Knightshopper.json");
        if (source == null && !reset && File.Exists(legacy))
        {
            try { configuration = FromLegacyJson(File.ReadAllText(legacy)); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                Svc.Log.Warning(exception, "Could not import legacy Knightshopper movement settings.");
            }
        }

        configuration.SetupPending = true;
        pluginInterface.SavePluginConfig(configuration);
        return configuration;
    }

    private static MappingPluginConfiguration FromLegacyJson(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Legacy Knightshopper configuration is not an object.");
        var configuration = new MappingPluginConfiguration();
        if (root.TryGetProperty(nameof(UseMount), out var useMount) &&
            useMount.ValueKind is JsonValueKind.True or JsonValueKind.False)
            configuration.UseMount = useMount.GetBoolean();
        if (root.TryGetProperty(nameof(MountId), out var mountId) &&
            mountId.ValueKind == JsonValueKind.Number &&
            mountId.TryGetUInt32(out var id))
            configuration.MountId = id;
        if (root.TryGetProperty(nameof(UseMountRoulette), out var roulette) &&
            roulette.ValueKind is JsonValueKind.True or JsonValueKind.False)
            configuration.UseMountRoulette = roulette.GetBoolean();
        return configuration;
    }

}
