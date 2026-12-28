using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MappingTheRealm.Navigation.Settings;

public static class WorldTravelConfig
{
    public static WorldTravelSettings Settings { get; private set; } = new();
    private static DirectoryInfo? _directory;
    private static ulong _contentId;
    private static bool _unreadable;
    private static WorldTravelSettings _defaults = new();
    private static ReplaySettings sharedReplay = new(Settings, Settings, "NoCharacter");
    internal static volatile ReplaySettings Replay = sharedReplay;

    public static void Initialize(DirectoryInfo directory, WorldTravelSettings? defaults = null)
    {
        _directory = directory;
        _contentId = 0;
        NavigationPreferences.Current.WorldTravel ??= new();
        NavigationPreferences.Current.WorldTravel.ExcludedAetheryteIds ??= [];
        Settings = _defaults = defaults ?? NavigationPreferences.Current.WorldTravel;
        Replay = sharedReplay = new(Settings, Settings, "NoCharacter");
    }

    public static void SwitchCharacter(ulong contentId)
    {
        if (_contentId == contentId)
            return;
        _contentId = contentId;
        _unreadable = false;
        Settings = _defaults;
        if (contentId == 0 || _directory is null)
        {
            Replay = sharedReplay;
            return;
        }

        var file = Path.Combine(_directory.FullName, $"world-travel-{contentId:X16}.json");
        try
        {
            var settings = new WorldTravelSettings();
            settings.CopyMovementFrom(_defaults);
            JObject? saved = null;
            if (File.Exists(file))
            {
                var json = File.ReadAllText(file);
                JsonConvert.PopulateObject(json, settings);
                saved = JObject.Parse(json);
            }
            Settings = settings;
            Replay = new(_defaults, settings, saved == null ? "Missing" : "Loaded",
                saved?.Properties().Select(p => p.Name), sharedReplay);
        }
        catch (Exception e)
        {
            Settings = new WorldTravelSettings();
            Settings.CopyMovementFrom(_defaults);
            Replay = new(_defaults, Settings, "Unreadable", sharedHistory: sharedReplay);
            _unreadable = true;
            Svc.Log.Error($"Failed to load World Travel settings from {file}: {e}");
        }
    }

    public static void NotifyModified() => NotifyModified(false);

    internal static void NotifyModified(bool setup)
    {
        Replay.Modified(setup);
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
