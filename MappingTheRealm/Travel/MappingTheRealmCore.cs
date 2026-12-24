using System;
using MappingTheRealm.WorldTravel;
using MappingTheRealm.WorldTravel.GameInterop;

namespace MappingTheRealm;

internal sealed partial class MappingTheRealmCore : IDisposable
{
    private readonly MappingNavigator navigator;
    internal MappingTheRealm.WorldTravel.MappingNavigator TravelData => navigator;
    private readonly CoreRouteExecution execution = new();

    internal bool ClientStructsResolved { get; }

    internal MappingTheRealmCore(string gameDataPath, MappingConfiguration configuration)
    {
        Configure(configuration);
        navigator = new MappingNavigator(gameDataPath, System.IO.Path.Combine(Svc.PluginInterface.ConfigDirectory.FullName, "Navigation", "walk-reachability.json"),
            clientLanguage: (int)Svc.Data.GameData.Options.DefaultExcelLanguage);
        ClientStructsResolved = ClientStructsRuntime.TryResolve();
    }

    internal int Teleport(uint aetheryteId, byte subIndex) => ClientStructsRuntime.Teleport(aetheryteId, subIndex);
    internal bool Mount(uint mountId, bool useRoulette) => ClientStructsRuntime.Mount(mountId, useRoulette ? 1 : 0) > 0;
    internal bool Dismount() => ClientStructsRuntime.Dismount() > 0;
    internal bool IsLocalPlayerGrounded() => ClientStructsRuntime.IsLocalPlayerGrounded() > 0;
    public void Dispose() => navigator.Dispose();
}
