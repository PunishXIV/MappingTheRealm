using System;
using System.IO;
using Newtonsoft.Json;

namespace MappingTheRealm.Navigation.Settings;

public static class WorldTravelConfig
{
    public static WorldTravelSettings Settings { get; private set; } = new();
    private static DirectoryInfo? _directory;
    private static ulong _contentId;
    private static bool _unreadable;
    private static WorldTravelSettings _defaults = new();

    public static void Initialize(DirectoryInfo directory, WorldTravelSettings? defaults = null)
    {
        _directory = directory;
        _contentId = 0;
        NavigationPreferences.Current.WorldTravel ??= new();
        NavigationPreferences.Current.WorldTravel.ExcludedAetheryteIds ??= [];
        Settings = _defaults = defaults ?? NavigationPreferences.Current.WorldTravel;
    }

    public static void SwitchCharacter(ulong contentId)
    {
        if (_contentId == contentId)
            return;
        _contentId = contentId;
        _unreadable = false;
        Settings = _defaults;
        if (contentId == 0 || _directory is null)
            return;

        var file = Path.Combine(_directory.FullName, $"world-travel-{contentId:X16}.json");
        try
        {
            var settings = new WorldTravelSettings();
            settings.CopyMovementFrom(_defaults);
            if (File.Exists(file))
                JsonConvert.PopulateObject(File.ReadAllText(file), settings);
            Settings = settings;
        }
        catch (Exception e)
        {
            Settings = new WorldTravelSettings();
            Settings.CopyMovementFrom(_defaults);
            _unreadable = true;
            Svc.Log.Error($"Failed to load World Travel settings from {file}: {e}");
        }
    }

    public static void NotifyModified()
    {
        if (_contentId == 0)
        {
            if (_defaults is MappingTheRealm.MappingPluginConfiguration shared)
                Svc.PluginInterface.SavePluginConfig(shared);
            else
                NavigationPreferences.Current.NotifyModified();
        }
        else
            Save();
    }

    private static void Save()
    {
        if (_directory is null || _unreadable)
            return;
        var file = Path.Combine(_directory.FullName, $"world-travel-{_contentId:X16}.json");
        try
        {
            var temporary = file + ".tmp";
            File.WriteAllText(temporary, JsonConvert.SerializeObject(Settings, Formatting.Indented));
            File.Move(temporary, file, true);
        }
        catch (Exception e)
        {
            Svc.Log.Error($"Failed to save World Travel settings to {file}: {e}");
        }
    }

}
