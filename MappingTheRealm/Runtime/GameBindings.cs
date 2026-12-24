using Dalamud.Plugin;
using InteropGenerator.Runtime;
using MappingTheRealm.WorldTravel;
using System;
using System.IO;

namespace MappingTheRealm.Navigation;

internal static class GameBindings
{
    internal static string GameVersion { get; private set; } = "";

    internal static void Initialize(IDalamudPluginInterface plugin)
    {
        plugin.ConfigDirectory.Create();
        _ = plugin.Create<Svc>() ?? throw new InvalidOperationException("Dalamud services unavailable.");

        var version = MappingNavigator.ReadGameVersion(Svc.Data.GameData.DataPath.FullName);
        GameVersion = version;
        if (version.Length == 0)
        {
            Svc.Log.Warning("Game version unavailable. Resolving client addresses without reusing the cache.");
            version = Guid.NewGuid().ToString("N");
        }
        var cache = new FileInfo(Path.Combine(plugin.ConfigDirectory.FullName, "cs.json"));
        var resolver = Resolver.GetInstance;
        resolver.Setup(0, version, cache);
        FFXIVClientStructs.Interop.Generated.Addresses.Register();
        resolver.Resolve();
    }
}
