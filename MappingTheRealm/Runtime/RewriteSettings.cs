using System;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace MappingTheRealm.Navigation;

internal static class RewriteSettings
{
    private const string BackupSuffix = ".pre-rewrite.bak";

    internal static bool HasSetupState(JObject settings) =>
        settings.GetValue("SetupPending", StringComparison.OrdinalIgnoreCase)?.Type == JTokenType.Boolean;

    internal static void BackUp(string path)
    {
        var backup = path + BackupSuffix;
        if (File.Exists(backup)) return;
        var temporary = backup + ".tmp";
        File.Copy(path, temporary, overwrite: true);
        File.Move(temporary, backup);
    }

    internal static bool ArchiveNavigation(DirectoryInfo directory)
    {
        var archived = directory.GetFiles("config.json" + BackupSuffix).Length > 0 ||
            directory.GetFiles("world-travel-*.json" + BackupSuffix).Length > 0;
        var files = directory.GetFiles("world-travel-*.json")
            .Concat(directory.GetFiles("config.json"));
        foreach (var file in files)
        {
            file.MoveTo(file.FullName + BackupSuffix);
            archived = true;
        }
        return archived;
    }
}
