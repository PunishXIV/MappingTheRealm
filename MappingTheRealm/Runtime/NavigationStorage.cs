using Dalamud.Plugin;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using MappingTheRealm.Navigation.Settings;
using MappingTheRealm.Scene;
using System;
using System.IO;

namespace MappingTheRealm.Navigation;

internal sealed class NavigationStorage : IDisposable
{
    private readonly FileInfo settings;
    internal MappingPluginConfiguration Shared { get; }
    internal DirectoryInfo MeshCache { get; set; }
    private readonly string defaultMeshCache;
    internal bool MeshFolderIsActive => string.Equals(Path.TrimEndingDirectorySeparator(MeshCache.FullName),
        Path.TrimEndingDirectorySeparator(string.IsNullOrWhiteSpace(Shared.MeshFolder) ? defaultMeshCache : Shared.MeshFolder),
        StringComparison.OrdinalIgnoreCase);

    internal NavigationStorage(IDalamudPluginInterface dalamud)
    {
        var directory = dalamud.ConfigDirectory.CreateSubdirectory("Navigation");
        defaultMeshCache = Path.Combine(directory.FullName, "meshcache");
        settings = new FileInfo(Path.Combine(directory.FullName, "config.json"));
        try
        {
            Shared = MappingPluginConfiguration.Load(dalamud, directory);
            if (File.Exists(settings.FullName)) NavigationSettingsFile.Load(settings, NavigationPreferences.Current);
            GroundLimits.Disabled = NavigationPreferences.Current.Ground.DisableLimits;
            if (!dalamud.IsDev) NavigationPreferences.Current.Ground.ReleaseMemoryAfterBuild = false;
            NavigationPreferences.Current.Modified += Save;
            WorldTravelConfig.Initialize(directory, Shared);
            UpdateCharacterSettings();

            L.Select(Shared.Language);
            if (!string.IsNullOrWhiteSpace(Shared.MeshFolder))
            {
                try
                {
                    MeshCache = OpenMeshFolder(Shared.MeshFolder);
                    return;
                }
                catch (Exception ex)
                {
                    Svc.Log.Warning(ex, "Cannot use selected mesh folder, using local cache");
                }
            }
            MeshCache = directory.CreateSubdirectory("meshcache");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal DirectoryInfo OpenMeshFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder)) return Directory.CreateDirectory(defaultMeshCache);
        if (!Path.IsPathFullyQualified(folder) || folder.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("Choose a local mesh directory.");
        return Directory.CreateDirectory(folder);
    }

    private void Save() => NavigationSettingsFile.Save(settings, NavigationPreferences.Current);
    public void Dispose() => NavigationPreferences.Current.Modified -= Save;

    internal static unsafe void UpdateCharacterSettings()
    {
        var state = Svc.ClientState.IsLoggedIn ? PlayerState.Instance() : null;
        WorldTravelConfig.SwitchCharacter(state is null ? 0 : state->ContentId);
    }
}
