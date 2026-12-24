using System;
using System.IO;

namespace MappingTheRealm.Navigation;

internal static class NavigationSettingsFile
{
    internal static void Save(FileInfo file, NavigationPreferences preferences)
    {
        try
        {
            File.WriteAllText(file.FullName, NavigationSettingsPayload.Serialize(preferences));
        }
        catch (Exception error)
        {
            Svc.Log.Error($"Failed to save config to {file.FullName}: {error}");
        }
    }

    internal static void Load(FileInfo file, NavigationPreferences preferences)
    {
        try
        {
            NavigationSettingsPayload.Apply(File.ReadAllText(file.FullName), preferences);
        }
        catch (Exception error)
        {
            Svc.Log.Error($"Failed to load config from {file.FullName}: {error}");
        }
    }
}
